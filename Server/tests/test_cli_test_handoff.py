"""Exercise final CLI setup using a displaced clock, including the nested source writes."""

import json
from dataclasses import replace
from types import SimpleNamespace

import httpx
import pytest
from click.testing import CliRunner

from cli.main import cli
from cli.utils import connection, source_freshness
from cli.utils.config import CLIConfig
from tests.test_source_freshness_contracts import current


def _install_inventory(monkeypatch):
    # Keep discovery on the real client path. Inject command setup failures
    # and encoding costs only at the intended native POST, never at its GET.
    state = SimpleNamespace(active=False, reads=0)
    discover = connection.list_unity_instances

    async def track(*args, **kwargs):
        state.active = True
        try:
            return await discover(*args, **kwargs)
        finally:
            state.active = False

    def respond(request):
        assert request.method == "GET" and request.url.path == "/api/instances"
        state.reads += 1
        return httpx.Response(
            200, json={"success": True, "instances": [{"project": "Owned", "hash": "a" * 16}]}
        )

    state.respond = respond
    monkeypatch.setattr(connection, "list_unity_instances", track)
    return state


@pytest.mark.parametrize("protected", [True, False])
@pytest.mark.parametrize("command", ["run_tests", "refresh_unity"])
def test_httpx_encoding_failure_precedes_dispatch(monkeypatch, protected, command):
    from tests.test_cli_execution_receipts import PROJECT, ReceiptPeer, execute_args

    peer = ReceiptPeer()
    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(peer.respond)),
    )
    # Click and JSON admit an escaped lone surrogate. HTTPX cannot encode it
    # as a UTF-8 request body and must not suggest looking up an unsent job.
    params = (
        {
            "source_token": "a" * 64,
            "mode": {"name": "EditMode", "job_session": "owned", "job_id": "e" * 32},
            "test_names": ["\ud800"],
        }
        if command == "run_tests"
        else {"compile": "Request", "compile_id": "e" * 32, "scope": "\ud800"}
    )
    payload = json.dumps(params)
    args = (
        execute_args(command=command, params=payload)
        if protected
        else [
            "--no-project-context",
            "--format",
            "json",
            "--instance",
            PROJECT,
            "raw",
            command,
            payload,
        ]
    )
    result = CliRunner().invoke(cli, args)
    assert [p["type"] for _, p in peer.requests] == (["get_execution_receipt"] if protected else [])
    assert result.exit_code == 1
    data = json.loads(result.stdout)["data"]
    assert data["dispatch"] == "not_dispatched"
    assert not {"lookup", "job_id", "next_read", "follow_up", "compilation"} & data.keys()


@pytest.mark.parametrize("guarded", [False, True])
@pytest.mark.parametrize("stage", ["import", "compile", "start"])
@pytest.mark.parametrize(
    "failure,unsent",
    [
        (None, True),  # Local setup failed before the transport acquired the request.
        (httpx.ConnectError, True),
        (httpx.ConnectTimeout, True),
        (httpx.PoolTimeout, True),
        (httpx.WriteTimeout, False),
        (httpx.ReadTimeout, False),
    ],
)
def test_cli_reports_only_possible_dispatches(monkeypatch, guarded, stage, failure, unsent):
    inventory = _install_inventory(monkeypatch)
    preceding = ["get_compile_job"]
    if stage == "compile":
        preceding.extend(["refresh_unity", "get_compile_job"])
    attempts = []
    delivered = []

    def respond(request):
        if inventory.active:
            return inventory.respond(request)
        body = json.loads(request.content)
        attempts.append((request.url.path, body))
        command = body["type"]
        if len(attempts) > len(preceding):
            if not unsent:
                delivered.append(command)
            raise failure("synthetic failure", request=request)
        delivered.append(command)
        reply = {"success": True}
        if command == "get_compile_job":
            proof = dict(current(), test_job_identity=True)
            if stage != "start":
                proof["status"] = "changed"
            reply["source_freshness"] = proof
        return httpx.Response(200, json=reply)

    def authenticate(_):
        if not inventory.active and failure is None and delivered == preceding:
            raise connection.UnityConnectionError("synthetic setup failure")
        return {}

    monkeypatch.setattr(
        "cli.utils.project_context.resolve_project_context",
        lambda cfg, *args, **kwargs: replace(
            cfg, expected_project_root="/Owned" if guarded else None
        ),
    )
    monkeypatch.setattr(connection, "_auth_headers", authenticate)
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    result = CliRunner().invoke(
        cli,
        ["--format", "json", "--verbose", "--instance", "a" * 16, "editor", "tests", "--wait", "1"],
    )
    assert result.exit_code == 1, result.output
    response = json.loads(result.stdout)
    timing = json.loads(result.stderr.split("test_start_timing ")[1])
    assert "synthetic" not in result.output
    assert inventory.reads == int(not guarded and stage != "start")
    assert len(attempts) == len(preceding) + (failure is not None)
    endpoint = "/api/context-command" if guarded else "/api/command"
    assert all(path == endpoint for path, _ in attempts)
    target = "run_tests" if stage == "start" else "refresh_unity"
    assert delivered == (preceding if unsent else [*preceding, target])
    assert timing["outcome"] == ("unknown" if stage == "start" and not unsent else "not_dispatched")
    data = response["data"]
    if stage != "start":
        proof = data["source_freshness"]
        assert proof["reason"] == (
            "refresh_not_dispatched" if unsent else "refresh_outcome_unknown"
        )
        expected = (
            attempts[-1][1]["params"]["compile_id"] if stage == "compile" and not unsent else None
        )
        assert proof.get("compile_id") == expected
    elif unsent:
        assert connection.not_dispatched(response)
        assert data["test_job_created"] is False
        assert "next_read" not in data and "job_id" not in data
    else:
        assert response["error"] == "test_start_not_confirmed"
        assert data["next_read"]["job_id"] == attempts[-1][1]["params"]["mode"]["job_id"]


@pytest.mark.parametrize("failure", ["outer", "inner", "status_only", None])
def test_protected_legacy_reply_must_not_erase_handler_errors(monkeypatch, failure):
    from tests.test_cli_execution_receipts import PROJECT, RECEIPT, STORE, execute_args

    commands = []

    def respond(request):
        name = json.loads(request.content)["type"]
        commands.append(name)
        if name == "get_execution_receipt":
            description = {"version": 1, "available": True, "store_id": STORE}
            return httpx.Response(
                200, json={"content": [], "isError": False, "structuredContent": description}
            )
        result = {"message": "ok", "data": {"changed": False}}
        reply = {
            "status": "success",
            "result": result,
            "execution_receipt": {
                "version": 1,
                "store_id": STORE,
                "project_hash": PROJECT,
                "receipt_id": RECEIPT,
                "status": "completed",
            },
        }
        if failure == "outer":
            reply["error"] = "private native failure"
        elif failure == "inner":
            result.update(status="error", error="private native failure")
        elif failure == "status_only":
            result.update(status="error")
        return httpx.Response(200, json=reply)

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    result = CliRunner().invoke(cli, execute_args())
    assert commands == ["get_execution_receipt", "manage_scene"]
    assert result.exit_code == int(failure is not None), result.output
    assert json.loads(result.stdout)["success"] == (failure is None)
    assert "private native failure" not in result.output


@pytest.fixture
def peer(monkeypatch):
    inventory = _install_inventory(monkeypatch)
    state = SimpleNamespace(
        elapsed=0, requests=[], step="auth", delay=0, after=1, legacy=False, fail=False, dirty=0
    )
    offset = int(source_freshness.monotonic()) + 1
    monkeypatch.setattr(source_freshness, "monotonic", lambda: offset + state.elapsed)

    def advance(step):
        if not inventory.active and len(state.requests) == state.after and step == state.step:
            state.elapsed += state.delay

    def handle(request):
        if inventory.active:
            assert len(state.requests) == 1 and state.requests[0][1]["type"] == "get_compile_job"
            if state.step == "inventory":
                state.elapsed += state.delay
            return inventory.respond(request)
        body = json.loads(request.content)
        assert int(request.headers["Content-Length"]) == len(request.content)
        state.admission.append(request.headers.get("X-Unity-MCP-Admission-Timeout"))
        assert request.headers["Content-Type"] == "application/json"
        assert "Transfer-Encoding" not in request.headers
        assert set(request.extensions["timeout"].values()) == {
            request.extensions["timeout"]["read"]
        }
        state.requests.append((request.url.path, body, request.extensions["timeout"]["read"]))
        if body["type"] == "get_compile_job":
            if state.legacy:
                return httpx.Response(200, json={"success": True, "data": {}})
            proof = current()
            if state.dirty:
                proof.update(status="changed")
                state.dirty -= 1
            return httpx.Response(200, json={"success": True, "source_freshness": proof})
        if body["type"] == "refresh_unity":
            return httpx.Response(200, json={"success": True})
        if state.fail == "no_editor":
            from models.connection_diagnosis import no_unity_instances_response

            return httpx.Response(503, json=no_unity_instances_response())
        if state.fail == "conflict":
            return httpx.Response(
                409, json={"success": False, "data": {"dispatch": "not_dispatched"}}
            )
        if state.fail:
            raise httpx.ReadTimeout("private body", request=request)
        if body["type"] == "get_test_job":
            state.elapsed += 2
        return httpx.Response(
            200, json={"success": True, "data": {"job_id": "private-id", "status": "succeeded"}}
        )

    def make_client(_):
        advance("client")
        return httpx.AsyncClient(transport=httpx.MockTransport(handle))

    state.admission = []
    build = httpx.AsyncClient.build_request

    def build_request(self, *args, **kwargs):
        request = build(self, *args, **kwargs)
        if inventory.active:
            return request
        if len(state.requests) == state.after:
            state.builds = getattr(state, "builds", 0) + 1
        if not state.elapsed:
            advance("encode")
        advance("each_encode")
        return request

    monkeypatch.setattr(httpx.AsyncClient, "build_request", build_request)

    def headers(_):
        advance("auth")
        return {"Authorization": "private-auth"}

    echo = connection.click.echo

    def verbose(message, **kwargs):
        if str(message).startswith("> POST"):
            advance("verbose")
        return echo(message, **kwargs)

    monkeypatch.setattr(connection.click, "echo", verbose)
    monkeypatch.setattr(connection, "_http_client", make_client)
    monkeypatch.setattr(connection, "_auth_headers", headers)
    return state


@pytest.mark.asyncio
@pytest.mark.parametrize("guarded", [False, True])
@pytest.mark.parametrize("token,legacy", [(False, False), (True, False), (True, True)])
@pytest.mark.parametrize("step", ["verbose", "client", "auth", "encode"])
@pytest.mark.parametrize("delay", [599.875, 600, 601, 21, 300])
async def test_budget_at_final_post(peer, guarded, token, legacy, step, delay):
    peer.step, peer.delay, peer.legacy = step, delay, legacy
    cfg = CLIConfig(
        timeout=600,
        verbose=True,
        unity_instance="a" * 16,
        expected_project_root="/Owned" if guarded else None,
    )
    params = {"mode": "EditMode"}
    if token:
        params["source_token"] = current()["source_token"]
    if delay >= 600:
        with pytest.raises(connection.UnityCommandError) as exc:
            await connection.send_command("run_tests", params, cfg)
        data = exc.value.response["data"]
        assert data["dispatch"] == "not_dispatched" and data["test_job_created"] is False
        assert len(peer.requests) == 1
    else:
        result = await connection.send_command("run_tests", params, cfg)
        assert result["success"] and len(peer.requests) == 2
        path, body, timeout = peer.requests[-1]
        assert path == ("/api/context-command" if guarded else "/api/command")
        assert timeout == pytest.approx(600 - delay)
        assert body["params"].get("timeout_seconds") == (timeout if delay < 300 else None)
    assert "timeout_seconds" not in params


@pytest.mark.asyncio
@pytest.mark.parametrize("guarded", [False, True])
async def test_updated_native_allowance_cannot_overrun_the_deadline(peer, guarded):
    peer.step, peer.delay = "each_encode", 300
    cfg = CLIConfig(
        timeout=600, unity_instance="a" * 16, expected_project_root="/Owned" if guarded else None
    )
    with pytest.raises(connection.UnityCommandError) as exc:
        await connection.send_command("run_tests", {}, cfg)
    assert exc.value.response["data"]["dispatch"] == "not_dispatched"
    assert [body["type"] for _, body, _ in peer.requests] == ["get_compile_job"]


@pytest.mark.asyncio
@pytest.mark.parametrize("guarded", [False, True])
@pytest.mark.parametrize("after", [0, 1, 3, 5])
@pytest.mark.parametrize("delay", [100, 149.9375, 150, 200, 299.9375])
async def test_both_encoding_passes_spend_the_native_and_http_allowance(
    peer, guarded, after, delay
):
    peer.dirty, peer.after, peer.delay, peer.step = 2, after, delay, "each_encode"
    cfg = CLIConfig(
        timeout=600, unity_instance="a" * 16, expected_project_root="/Owned" if guarded else None
    )
    params = {"test_names": ['A.한글("timeout_seconds":32)}}']}
    assert (await connection.send_command("run_tests", params, cfg))["success"]
    assert len(peer.requests) == 6 and peer.builds == 2
    path, body, timeout = peer.requests[after]
    assert path == ("/api/context-command" if guarded else "/api/command")
    assert timeout == 600 - 2 * delay
    native = timeout if timeout > 300 or body["type"] == "refresh_unity" else None
    assert body["params"].get("timeout_seconds") == native
    # The server must still stop a late write when the legacy field is omitted.
    for header, (_, payload, seconds) in zip(peer.admission, peer.requests, strict=True):
        if payload["type"] == "refresh_unity":
            assert header is None
        else:
            assert header is not None and float(header) == seconds
    assert peer.requests[-1][1]["params"]["test_names"] == params["test_names"]
    assert "timeout_seconds" not in params


@pytest.mark.asyncio
@pytest.mark.parametrize("guarded", [False, True])
@pytest.mark.parametrize("after", [1, 3])
async def test_short_refresh_rebuild_does_not_restore_spent_time(peer, guarded, after):
    peer.dirty, peer.after, peer.delay, peer.step = 2, after, 2.4375, "each_encode"
    cfg = CLIConfig(
        timeout=5, unity_instance="a" * 16, expected_project_root="/Owned" if guarded else None
    )
    assert (await connection.send_command("run_tests", {}, cfg))["success"]
    _, body, timeout = peer.requests[after]
    assert peer.builds == 2
    assert timeout == body["params"]["timeout_seconds"] == 0.125


@pytest.mark.asyncio
@pytest.mark.parametrize("alias", ["timeout_seconds", "timeoutSeconds"])
async def test_explicit_native_allowance_is_not_rewritten_at_handoff(peer, alias):
    peer.delay, peer.step = 150, "each_encode"
    cfg = CLIConfig(timeout=600, unity_instance="a" * 16)
    assert (await connection.send_command("run_tests", {alias: 7}, cfg))["success"]
    _, body, timeout = peer.requests[-1]
    assert timeout == 450 and peer.builds == 1
    assert float(peer.admission[-1]) == timeout
    assert {key: value for key, value in body["params"].items() if key.startswith("timeout")} == {
        alias: 7
    }


@pytest.mark.asyncio
@pytest.mark.parametrize("guarded", [False, True])
@pytest.mark.parametrize("after", [0, 1, 3, 5])
@pytest.mark.parametrize("delay", [4.875, 5, 6])
async def test_request_encoding_spends_the_same_budget(peer, guarded, after, delay):
    peer.dirty, peer.after, peer.delay, peer.step = 2, after, delay, "encode"
    cfg = CLIConfig(
        timeout=5, unity_instance="a" * 16, expected_project_root="/Owned" if guarded else None
    )
    if delay >= 5:
        with pytest.raises(connection.UnityCommandError) as exc:
            await connection.send_command("run_tests", {}, cfg)
        data = exc.value.response["data"]
        assert len(peer.requests) == after
        if after == 5:
            assert data["dispatch"] == "not_dispatched" and data["test_job_created"] is False
        else:
            reason = data["source_freshness"]["reason"]
            assert reason == ("refresh_not_dispatched" if after else "observation_deadline")
    else:
        result = await connection.send_command("run_tests", {}, cfg)
        assert result["success"]
        path, _, timeout = peer.requests[after]
        assert path == ("/api/context-command" if guarded else "/api/command")
        assert timeout == pytest.approx(5 - delay)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "after,step",
    [(0, "auth"), (1, "auth"), (3, "auth"), (1, "inventory")],
    ids=["0", "1", "3", "inventory"],
)
@pytest.mark.parametrize("delay", [4.875, 5, 6])
async def test_budget_at_source_post(peer, after, step, delay):
    peer.dirty, peer.after, peer.step, peer.delay = 2, after, step, delay
    cfg = CLIConfig(timeout=5, unity_instance="a" * 16)
    if delay >= 5:
        with pytest.raises(connection.UnityCommandError) as exc:
            await connection.send_command("run_tests", {}, cfg)
        proof = exc.value.response["data"]["source_freshness"]
        assert len(peer.requests) == after
        assert proof["reason"] == ("refresh_not_dispatched" if after else "observation_deadline")
        assert proof.get("requested_compile_id") is None and proof.get("compile_id") is None
    else:
        result = await connection.send_command("run_tests", {}, cfg)
        assert result["success"]
        _, body, timeout = peer.requests[after]
        assert timeout == pytest.approx(5 - delay)
        if after:
            assert body["params"]["timeout_seconds"] == timeout


@pytest.mark.parametrize("bound", [True, False])
def test_cli_test_start_does_not_import_the_mcp_transport(bound):
    from tests.test_cli_lazy_loading import run_probe

    probe = run_probe(
        f"bound = {bound}\nproof = {current()!r}\n"
        + """
import httpx
from cli.utils import connection
from cli.utils.config import CLIConfig

commands = []

def respond(request):
    command = json.loads(request.content)["type"]
    commands.append(command)
    if command == "get_compile_job":
        return httpx.Response(200, json={"success": True, "source_freshness": proof})
    return httpx.Response(200, json={"success": True, "data": {"job_id": "x" * 32}})

connection._auth_headers = lambda cfg: {}
connection._http_client = lambda cfg: httpx.AsyncClient(transport=httpx.MockTransport(respond))
params = {"mode": "EditMode"}
if bound:
    params = {"mode": {"name": "EditMode", "job_id": "x" * 32, "job_session": "owned"}, "source_token": "c" * 64}
result = connection.run_command("run_tests", params, CLIConfig(unity_instance="a" * 16))
assert result["success"]
assert commands == (["run_tests"] if bound else ["get_compile_job", "run_tests"])
assert ("services.source_freshness" not in sys.modules) == bound
assert "transport.unity_transport" not in sys.modules
assert "fastmcp" not in sys.modules
"""
    )
    assert probe.returncode == 0, probe.stderr


@pytest.mark.asyncio
@pytest.mark.parametrize("failure", ["no_editor", "conflict", "stream", "closed"])
async def test_verbose_diagnostics_preserve_acknowledgement_and_refusal(
    peer, capsys, monkeypatch, failure
):
    config = CLIConfig(verbose=True, timeout=5, unity_instance="a" * 16)
    if failure in ("stream", "closed"):
        echo = connection.click.echo

        def broken_status(message, **kwargs):
            if message.startswith("< 200"):
                if failure == "closed":
                    raise ValueError("closed stream")
                raise OSError("unavailable stream")
            echo(message, **kwargs)

        monkeypatch.setattr(connection.click, "echo", broken_status)
        assert (await connection.send_command("run_tests", {}, config))["success"]
    else:
        peer.fail = failure
        with pytest.raises(connection.UnityCommandError) as exc:
            await connection.send_command("run_tests", {}, config)
        assert connection.not_dispatched(exc.value.response)
    assert len(peer.requests) == 2
    report = json.loads(capsys.readouterr().err.split("test_start_timing ")[1])
    assert report["outcome"] == (
        "acknowledged" if failure in ("stream", "closed") else "not_dispatched"
    )


@pytest.mark.parametrize("case", ["expired", "lost", "wait", "quiet"])
def test_cli_start_summary_is_local_and_bounded(peer, case):
    peer.fail = case == "lost"
    peer.delay = 5 if case == "expired" else 1
    result = CliRunner().invoke(
        cli,
        [
            *(["--verbose"] if case != "quiet" else []),
            "--format",
            "json",
            "--instance",
            "a" * 16,
            "--timeout",
            "5",
            "editor",
            "tests",
            "--wait",
            "4",
        ],
    )
    assert result.exit_code == (1 if case in ("expired", "lost") else 0), result.output
    assert json.loads(result.stdout)["success"] == (case in ("wait", "quiet"))
    assert len(peer.requests) == {"expired": 1, "lost": 2, "wait": 3, "quiet": 3}[case]
    if case == "quiet":
        assert not result.stderr
        return
    assert "private" not in result.stderr and current()["source_token"] not in result.stderr
    lines = [line for line in result.stderr.splitlines() if line.startswith("test_start_timing ")]
    assert len(lines) == 1 and len(lines[0]) < 1500
    row = json.loads(lines[0].split(" ", 1)[1])
    assert (
        row["outcome"]
        == {"expired": "not_dispatched", "lost": "unknown", "wait": "acknowledged"}[case]
    )
    assert row["phases"]["import"] is None
    assert row["phases"]["pre_send"]["elapsed_ms"] == peer.delay * 1000
    if case == "wait":
        assert row["phases"]["wait"]["elapsed_ms"] == 2000
    else:
        assert row["phases"]["wait"] is None
        assert row["limiting_phase"] == ("pre_send" if case == "expired" else "handoff")

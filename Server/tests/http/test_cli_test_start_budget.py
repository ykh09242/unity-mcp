"""Exercise the CLI HTTP client, REST admission and Hub with an inert Editor."""

import json
import math
from types import SimpleNamespace

import httpx
import pytest

from cli.utils import connection, source_freshness
from cli.utils.config import CLIConfig
from services import source_freshness as source_observer
from tests.http.test_local_project_context import A_HASH, environment, hub_environment  # noqa: F401
from tests.http.test_rest_refresh_deadline import clock  # noqa: F401
from tests.test_cli_test_handoff import peer as cli_peer  # noqa: F401
from tests.test_source_freshness_contracts import current
from transport.command_budget import http_request_budget
from transport.command_dispatch import CommandDispatch

ADMISSION = "X-Unity-MCP-Admission-Timeout"


@pytest.mark.asyncio
@pytest.mark.parametrize("guarded", [False, True])
@pytest.mark.parametrize("delay", [0.0625, 0.125, 0.25])
async def test_cli_short_admission_reaches_final_write(
    environment, cli_peer, clock, monkeypatch, guarded, delay
):
    _, _, editor, other, server = environment
    cli_peer.step, cli_peer.delay = "each_encode", 299.9375
    write = CommandDispatch.dispatch_write

    def delay_write(command):
        clock.now += delay
        write(command)

    async def wire(request):
        body = json.loads(request.content)
        cli_peer.requests.append(body["type"])
        if body["type"] == "get_compile_job":
            return httpx.Response(
                200,
                json={"success": True, "source_freshness": dict(current(), test_job_identity=True)},
            )
        assert request.extensions["timeout"]["read"] == 0.125
        assert "timeout_seconds" not in body["params"]
        editor.reply = {"success": True, "data": {"job_id": body["params"]["mode"]["job_id"]}}
        assert float(request.headers[ADMISSION]) == 0.125
        headers = {ADMISSION: request.headers[ADMISSION]}
        return await server.post(request.url.path, json=body, headers=headers)

    monkeypatch.setattr(CommandDispatch, "dispatch_write", delay_write)
    monkeypatch.setattr(
        connection, "_http_client", lambda _: httpx.AsyncClient(transport=httpx.MockTransport(wire))
    )
    config = CLIConfig(
        timeout=600, unity_instance=A_HASH, expected_project_root=editor.root if guarded else None
    )
    try:
        reply = await connection.send_command("run_tests", {}, config)
    except connection.UnityCommandError as error:
        reply = error.response
    assert cli_peer.requests == ["get_compile_job", "run_tests"]
    assert not other.executes and len(editor.executes) == int(delay < 0.125)
    if delay < 0.125:
        assert reply["success"] and editor.executes[0]["timeout"] == 300
    else:
        assert not reply["success"] and reply["data"]["dispatch"] == "not_dispatched"
        assert reply["data"]["test_job_created"] is False


@pytest.mark.asyncio
@pytest.mark.parametrize("guarded", [False, True])
@pytest.mark.parametrize("stage", ["observation", "capability", "start"])
async def test_admission_covers_observation_and_unbound_start(
    environment, clock, monkeypatch, guarded, stage
):
    _, _, editor, other, server = environment
    body = {
        "type": "get_compile_job" if stage == "observation" else "run_tests",
        "unity_instance": A_HASH,
    }
    if guarded:
        body["expected_project"] = {"root": editor.root}
    path = "/api/context-command" if guarded else "/api/command"
    write = CommandDispatch.dispatch_write

    def delay_write(command):
        if stage != "start" or command.payload["name"] == "run_tests":
            clock.now += 0.25
        write(command)

    editor.reply = {"success": True, "source_freshness": dict(current(), test_job_identity=True)}
    monkeypatch.setattr(CommandDispatch, "dispatch_write", delay_write)
    response = await server.post(path, json=body, headers={ADMISSION: "0.125"})
    reply = response.json()
    assert [frame["name"] for frame in editor.executes] == (
        ["get_compile_job"] if stage == "start" else []
    )
    assert not other.executes and not reply["success"]
    assert reply["data"]["dispatch"] == "not_dispatched"
    if stage != "observation":
        assert reply["data"]["test_job_created"] is False


@pytest.mark.asyncio
async def test_invalid_or_duplicate_admission_cannot_start_work(environment):
    _, _, editor, other, server = environment
    body = {"type": "get_compile_job", "unity_instance": A_HASH}
    for values in (["0"], ["-1"], ["NaN"], ["inf"], ["invalid"], ["1", "2"]):
        result = await server.post(
            "/api/command", json=body, headers=[(ADMISSION, value) for value in values]
        )
        assert result.status_code == 400 and result.json()["data"]["dispatch"] == "not_dispatched"
    assert not editor.executes and not other.executes


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "params,elapsed",
    [
        ({"timeoutSeconds": 7}, 7),
        ({"timeout_seconds": 7}, 7),
        ({}, 300),
        ({"timeout_seconds": 600}, 600),
    ],
)
async def test_header_cannot_extend_the_native_allowance(
    environment, clock, monkeypatch, params, elapsed
):
    _, _, editor, other, server = environment
    body = {"type": "get_compile_job", "params": params, "unity_instance": A_HASH}
    write = CommandDispatch.dispatch_write

    def delayed_write(command):
        clock.now += elapsed
        write(command)

    monkeypatch.setattr(CommandDispatch, "dispatch_write", delayed_write)
    result = await server.post("/api/command", json=body, headers={ADMISSION: "900"})
    assert not editor.executes and not other.executes
    assert result.json()["data"]["dispatch"] == "not_dispatched"


@pytest.mark.asyncio
@pytest.mark.parametrize("guarded", [False, True])
@pytest.mark.parametrize(
    "timeout,elapsed,legacy,explicit_token",
    [
        (600, 60, False, False),
        (600, 60, True, True),
        (600, 60, False, True),
        (600, 350, False, False),
        (300, 0, False, False),
        (5, 0, False, False),
    ],
)
async def test_test_start_forwards_only_the_remaining_long_wait_to_unity(
    environment, clock, monkeypatch, guarded, timeout, elapsed, legacy, explicit_token
):
    _, _, peer, other, server = environment
    requests = []
    deadlines = []
    # Use whole seconds on both CLI deadline readers so the handoff is exact.
    clock.now = float(math.ceil(clock.now))
    cli_clock = SimpleNamespace(monotonic=lambda: clock.now)
    monkeypatch.setattr(source_freshness, "monotonic", cli_clock.monotonic)
    monkeypatch.setattr(source_observer, "time", cli_clock)

    async def respond():
        request = http_request_budget.get()
        # Subtracting the start from a rounded deadline can move an exact 300 s by one ULP.
        deadlines.append((request.started_at, request.budget.expires_at, request.scope.when()))
        frame = peer.executes[-1]
        if frame["name"] == "get_compile_job":
            peer.reply = (
                {"success": True, "data": {}}
                if legacy
                else {"success": True, "source_freshness": {**current(), "test_job_identity": True}}
            )
        else:
            job_id = "legacy-job" if legacy else frame["params"]["mode"]["job_id"]
            peer.reply = {"success": True, "data": {"job_id": job_id}}

    async def forward(request):
        body = json.loads(request.content)
        requests.append((request.url.path, body, request.extensions["timeout"]["read"]))
        assert float(request.headers[ADMISSION]) == request.extensions["timeout"]["read"]
        response = await server.post(
            request.url.path, json=body, headers={ADMISSION: request.headers[ADMISSION]}
        )
        if body["type"] == "get_compile_job":
            clock.now += elapsed
        return response

    peer.before_reply = respond
    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(forward)),
    )
    config = CLIConfig(
        timeout=timeout, unity_instance=A_HASH, expected_project_root=peer.root if guarded else None
    )
    params = {"mode": "EditMode"}
    if explicit_token:
        params["source_token"] = current()["source_token"]
    result = await connection.send_command("run_tests", params, config)
    assert result["success"] and not other.executes
    assert [body["type"] for _, body, _ in requests] == ["get_compile_job", "run_tests"]
    assert [frame["name"] for frame in peer.executes] == (
        ["get_compile_job"] * (2 if legacy else 1) + ["run_tests"]
    )
    for (path, body, seconds), index in zip(requests, (0, -1)):
        assert path == ("/api/context-command" if guarded else "/api/command")
        assert seconds == (timeout if index == 0 else timeout - elapsed)
        started_at, expires_at, scope_deadline = deadlines[index]
        if seconds > 300:
            assert body["params"]["timeout_seconds"] == seconds
            assert expires_at == scope_deadline == started_at + (seconds + 5)
            assert peer.executes[index]["timeout"] == seconds
        else:
            assert "timeout_seconds" not in body["params"]
            assert expires_at == scope_deadline == started_at + 300
            assert peer.executes[index]["timeout"] == 300
    if legacy:
        assert 500 < peer.executes[1]["timeout"] <= requests[1][2]
    assert "timeout_seconds" not in params


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "command,timeout,explicit,forward_timeout",
    [
        ("get_compile_job", None, {}, False),
        ("get_compile_job", 0.25, {}, False),
        ("get_compile_job", math.nextafter(300, 0), {}, False),
        ("get_compile_job", 300, {}, False),
        ("get_compile_job", math.nextafter(300, math.inf), {}, True),
        ("get_compile_job", 600, {"timeoutSeconds": 7}, False),
        ("get_compile_job", 600, {"timeout_seconds": 7}, False),
        ("read_console", 600, {}, False),
    ],
)
async def test_only_long_compile_waits_without_explicit_native_timeouts_are_forwarded(
    monkeypatch, command, timeout, explicit, forward_timeout
):
    sent = []

    def forward(request):
        sent.append((json.loads(request.content)["params"], request.extensions["timeout"]["read"]))
        return httpx.Response(200, json={"success": True, "data": {}})

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(forward)),
    )
    config = CLIConfig(timeout=600, unity_instance=A_HASH)
    await connection.send_command(command, dict(explicit), config, timeout=timeout)
    expected = {"timeout_seconds": timeout} if forward_timeout else explicit
    assert sent == [(expected, timeout or 600)]

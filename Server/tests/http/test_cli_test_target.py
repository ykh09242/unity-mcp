"""Follow the accepted test job through REST, Click reprojection and a new selection."""

import asyncio
import json

import anyio
import httpx
import pytest
from click.testing import CliRunner

from cli.main import cli
from cli.utils import connection
from cli.utils.config import CLIConfig
from services.execution_receipt_identity import ReceiptOptions
from services.test_selectors import project_test_start
from tests.http.test_local_project_context import (
    A_HASH,
    B_HASH,
    Peer,
    environment,  # noqa: F401
    hub_environment,  # noqa: F401
    payload,
)
from tests.test_batch_settlement import failed_start_batch, start
from tests.test_start_identity import assert_recovery

HEADER = "X-Unity-MCP-Accepting-Instance"
JOB = "d" * 32
COMMANDS = ["run_tests", "batch_execute", "batch_apply_preview"]


def request_and_reply(command, failure):
    test = start(JOB)
    if command == "run_tests":
        return {**test["params"], "source_token": "c" * 64}, failure
    if command == "batch_apply_preview":
        test["params"]["mode___"] = test["params"].pop("mode")
    commands = [test, {"tool": "read_console", "params": {}}]
    reply = failed_start_batch(commands, "projected")
    reply["data"]["results"][0]["result"] = failure
    params = {"commands": commands}
    if command == "batch_apply_preview":
        params["preview"] = {"token": "fixture"}
    return params, reply


def start_result(command, reply):
    if command == "run_tests":
        return reply
    data = reply["data"]
    assert (data["callSuccessCount"], data["callFailureCount"]) == (1, 1)
    return data["results"][0]["result"]


@pytest.mark.asyncio
@pytest.mark.parametrize("selector", [None, "Same"])
@pytest.mark.parametrize("command", COMMANDS)
async def test_click_recovery_survives_reassignment_and_reconnect(
    environment, monkeypatch, selector, command
):
    hub, _, a, b, server = environment
    await b.endpoint.on_disconnect(b.websocket, 1000)
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", A_HASH)
    monkeypatch.delenv("UNITY_MCP_INSTANCE", raising=False)
    params, a.reply = request_and_reply(
        command, {"success": False, "error": "Failed to start test job: lost"}
    )
    messages = []

    async def forward(request):
        body = json.loads(request.content)
        response = await server.post(request.url.path, json=body)
        messages.append((body, response))
        return response

    def wire(request):
        return anyio.from_thread.run(forward, request)

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection, "_http_client", lambda _: httpx.AsyncClient(transport=httpx.MockTransport(wire))
    )
    runner = CliRunner()

    async def invoke(instance, operation, arguments):
        args = ["--no-project-context", "--format", "json"]
        if instance:
            args.extend(["--instance", instance])
        args.extend(["raw", operation, json.dumps(arguments)])
        return await anyio.to_thread.run_sync(runner.invoke, cli, args)

    result = await invoke(selector, command, params)
    assert result.exit_code == 1, result.output
    assert len(messages) == 1 and messages[0][0].get("unity_instance") == selector
    assert [frame["name"] for frame in a.executes] == [command] and not b.executes
    rest = start_result(command, messages[0][1].json())
    assert rest["data"]["unity_instance"] == A_HASH
    failed = start_result(command, json.loads(result.stdout))
    assert_recovery(failed, JOB)
    data = failed["data"]
    assert data["unity_instance"] == A_HASH
    assert messages[0][1].headers[HEADER] == A_HASH

    # Replay only the advertised read after both weak selectors now identify B.
    await a.endpoint.on_disconnect(a.websocket, 1000)
    original = await Peer(hub, a.root, A_HASH).register(project_name="Renamed")
    neighbor = await Peer(hub, b.root, B_HASH).register(project_name="Same")
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", B_HASH)
    original.reply = {"success": True, "data": {"job_id": JOB, "status": "running"}}
    read = dict(data["next_read"])
    status = await invoke(data["unity_instance"], read.pop("tool"), read)
    assert status.exit_code == 0, status.output
    assert [frame["name"] for frame in original.executes] == ["get_test_job"]
    assert original.executes[0]["params"]["job_id"] == JOB
    assert len(messages) == 2 and not neighbor.executes


@pytest.mark.asyncio
@pytest.mark.parametrize("command", COMMANDS)
@pytest.mark.parametrize(
    "selector,header,expected",
    [
        (None, None, None),
        ("Same", None, "Same"),
        ("Same", "Same@" + A_HASH, "Same"),
        (None, A_HASH[:8], None),
        (None, A_HASH + ", " + B_HASH, None),
        (A_HASH, B_HASH, A_HASH),
        ("Same@" + A_HASH, B_HASH, "Same@" + A_HASH),
        ("Same", A_HASH, A_HASH),
        (None, A_HASH, A_HASH),
    ],
)
async def test_only_independent_acceptance_can_strengthen_a_target(
    monkeypatch, command, selector, header, expected
):
    foreign = project_test_start(None, "f" * 32, B_HASH)
    params, reply = request_and_reply(command, foreign)

    def respond(request):
        assert json.loads(request.content)["params"] == params
        return httpx.Response(200, json=reply, headers={HEADER: header} if header else {})

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    cfg = CLIConfig(unity_instance=selector)
    response = await connection.send_command(command, params, cfg)
    failed = start_result(command, response)
    assert_recovery(failed, JOB)
    assert failed["data"].get("unity_instance") == expected
    assert cfg.unity_instance == selector


@pytest.mark.asyncio
@pytest.mark.parametrize("command", COMMANDS)
async def test_accepting_header_does_not_override_protection_or_refusal(monkeypatch, command):
    refusal = {"success": False, "error": "tests_running", "data": {"test_job_created": False}}
    params, reply = request_and_reply(command, refusal)
    requests = []

    def respond(request):
        requests.append(json.loads(request.content))
        return httpx.Response(200, json=reply, headers={HEADER: B_HASH})

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    options = ReceiptOptions("a" * 32, A_HASH)
    with pytest.raises(connection.CLIInputError):
        await connection.send_command(
            command, params, CLIConfig(unity_instance="Same"), execution=options
        )
    assert not requests
    cfg = CLIConfig(unity_instance=A_HASH)
    result = await connection.send_command(command, params, cfg, execution=options)
    assert start_result(command, result) == refusal
    assert len(requests) == 1
    assert requests[0]["params"] == params and requests[0]["execution"]["project_hash"] == A_HASH


@pytest.mark.asyncio
@pytest.mark.parametrize("status", [500, 502, 503, 504])
@pytest.mark.parametrize("selector", [None, "Same", B_HASH])
async def test_acceptance_survives_an_uncertain_http_status(monkeypatch, status, selector):
    def respond(request):
        return httpx.Response(status, json={"success": False}, headers={HEADER: A_HASH})

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    params, _ = request_and_reply("run_tests", {})
    with pytest.raises(connection.UnityCommandError) as exc:
        await connection.send_command("run_tests", params, CLIConfig(unity_instance=selector))
    assert_recovery(exc.value.response, JOB)
    assert exc.value.response["data"]["unity_instance"] == (
        B_HASH if selector == B_HASH else A_HASH
    )


@pytest.mark.asyncio
async def test_acceptance_survives_invalid_json_but_does_not_supply_a_job(monkeypatch):
    def respond(request):
        return httpx.Response(200, content=b"{", headers={HEADER: A_HASH})

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    params, _ = request_and_reply("run_tests", {})
    del params["mode"]["job_id"]
    with pytest.raises(connection.UnityCommandError) as exc:
        await connection.send_command("run_tests", params, CLIConfig())
    data = exc.value.response["data"]
    assert data["unity_instance"] == A_HASH and data["ownership"] == "unavailable"
    assert not {"next_read", "job_id"} & data.keys()


@pytest.mark.asyncio
@pytest.mark.parametrize("guarded", [False, True])
async def test_dispatched_timeout_retains_selection_outside_the_body(
    environment, monkeypatch, guarded
):
    from transport.command_budget import http_request_budget
    from transport.plugin_hub import PluginHub

    _, _, a, _, server = environment
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", A_HASH)
    params, _ = request_and_reply("run_tests", {})
    body = payload(a.root, command="run_tests", params=params)
    if not guarded:
        body.pop("expected_project")
        body.pop("unity_instance")

    async def stalled(_session, command, params, *, _budget):
        assert command == "run_tests" and params["mode"]["job_id"] == JOB
        _budget.dispatched = True
        http_request_budget.get().scope.reschedule(asyncio.get_running_loop().time())
        await asyncio.Event().wait()

    monkeypatch.setattr(PluginHub, "send_command", stalled)
    response = await server.post("/api/context-command" if guarded else "/api/command", json=body)
    assert response.json()["data"]["unity_instance"] == A_HASH
    assert response.headers[HEADER] == A_HASH

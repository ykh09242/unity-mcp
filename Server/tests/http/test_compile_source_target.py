"""Source and capability probes may authorize work only on the originally selected Editor."""

import json
import time
from unittest.mock import AsyncMock

import httpx
import pytest

from cli.utils import connection
from cli.utils.config import CLIConfig
from services import source_freshness
from services.tools import run_tests
from tests.http.test_local_project_context import environment, hub_environment, payload  # noqa: F401
from tests.test_compile_target_transport import FAILED_OBSERVATIONS
from tests.test_source_freshness_contracts import current
from tests.timing import watchdog_timeout


INSTANCE = "Fixture@" + "a" * 16


def probe(case, placement, instance=INSTANCE):
    target = {
        "instance": instance if placement == "matching" else "Other@" + "b" * 16,
        "generation": "3" * 32,
    }
    proof = dict(current(), test_job_identity=True)
    if case == "changed":
        proof["status"] = "changed"
    reply = {"success": True, "source_freshness": proof}
    if case == "legacy":
        reply = {"success": True, "data": {}}
    if placement == "outer":
        return {"status": "success", "editor_target": target, "result": reply}
    return {**reply, "editor_target": target}


@pytest.mark.asyncio
@pytest.mark.parametrize("guarded", [False, True])
@pytest.mark.parametrize("case", ["current", "changed", "token", "legacy"])
@pytest.mark.parametrize("placement", ["handler", "outer", "matching"])
async def test_cli_foreign_probe_cannot_authorize_tests_or_import(
    monkeypatch, guarded, case, placement
):
    calls = []

    def respond(request):
        body = json.loads(request.content)
        command = body["type"]
        calls.append(command)
        if command == "get_compile_job":
            reply = probe(case if len(calls) == 1 else "current", placement)
        elif command == "refresh_unity":
            reply = {"success": True}
        else:
            mode = body["params"]["mode"]
            job = mode["job_id"] if isinstance(mode, dict) else "native"
            reply = {"success": True, "data": {"job_id": job, "status": "running"}}
        return httpx.Response(200, json=reply)

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    cfg = CLIConfig(unity_instance=INSTANCE, expected_project_root="/Owned" if guarded else None)
    params = {"mode": "EditMode"}
    if case in {"token", "legacy"}:
        params["source_token"] = current()["source_token"]
    if placement == "matching":
        result = await connection.send_command("run_tests", params, cfg)
        assert result["success"]
        assert calls == ["get_compile_job"] + ["refresh_unity", "get_compile_job"] * (
            case == "changed"
        ) + ["run_tests"]
    else:
        with pytest.raises(connection.UnityCommandError):
            await connection.send_command("run_tests", params, cfg)
        assert calls == ["get_compile_job"]


@pytest.mark.asyncio
@pytest.mark.parametrize("case", ["current", "changed", "legacy"])
@pytest.mark.parametrize("placement", ["handler", "outer"])
async def test_mcp_foreign_probe_cannot_authorize_tests_or_import(monkeypatch, case, placement):
    send = AsyncMock(return_value=probe(case, placement))
    monkeypatch.setattr("transport.unity_transport.send_with_unity_instance", send)
    monkeypatch.setattr(source_freshness, "remote_operation_allowed", AsyncMock(return_value=True))
    monkeypatch.setattr(
        run_tests, "get_unity_instance_from_context", AsyncMock(return_value=INSTANCE)
    )
    monkeypatch.setattr(run_tests, "preflight", AsyncMock(return_value=None))
    result = await run_tests.run_tests(object(), require_source_freshness=False)
    assert [call.args[2] for call in send.await_args_list] == ["get_compile_job"]
    assert not result.success and result.data["test_job_created"] is False


@pytest.mark.asyncio
@pytest.mark.parametrize("wrapped", [False, True])
@pytest.mark.parametrize("changed_at", ["import", "read", "none"])
async def test_preflight_pins_generation_before_settling_children(wrapped, changed_at):
    first = probe("changed", "matching")
    if wrapped:
        first = {"status": "success", "result": first}
    imported = {
        "success": True,
        "data": {"editor_target": probe("current", "matching")["editor_target"]},
    }
    final = probe("current", "matching")
    if changed_at == "import":
        imported["data"]["editor_target"]["generation"] = "c" * 32
    if changed_at == "read":
        final["editor_target"]["generation"] = "c" * 32
    send = AsyncMock(side_effect=[first, imported, final])
    observed = []
    result = await source_freshness.observe_source_freshness(
        send,
        AsyncMock(return_value=True),
        instance=INSTANCE,
        deadline=time.monotonic() + watchdog_timeout(),
        refresh_policy="if_needed",
        after_response=lambda command, *_: observed.append(command),
    )
    assert (result.status == "observed_current") is (changed_at == "none")
    assert len(observed) == {"import": 1, "read": 2, "none": 3}[changed_at]
    assert send.await_count == (2 if changed_at == "import" else 3)


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("case", FAILED_OBSERVATIONS)
async def test_rest_failed_probe_cannot_authorize_unbound_start(environment, route, case):
    _, _, peer, other, client = environment
    body = payload(peer.root, command="run_tests", params={"mode": "EditMode"})
    if route == "/api/command":
        body.pop("expected_project")
    peer.reply = {
        "status": "success",
        "result": probe("current", "matching", "Fixture@" + peer.project_hash),
        **FAILED_OBSERVATIONS[case],
    }
    result = (await client.post(route, json=body)).json()
    assert [frame["name"] for frame in peer.executes] == ["get_compile_job"]
    assert not other.executes
    assert not result["success"] and result["data"]["test_job_created"] is False


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("case", ["current", "legacy"])
@pytest.mark.parametrize("placement", ["handler", "outer", "matching"])
async def test_rest_foreign_probe_cannot_authorize_unbound_start(
    environment, route, case, placement
):
    _, _, peer, other, client = environment
    body = payload(peer.root, command="run_tests", params={"mode": "EditMode"})
    if route == "/api/command":
        body.pop("expected_project")
    peer.reply = probe(case, placement, "Fixture@" + peer.project_hash)
    response = await client.post(route, json=body)
    result = response.json()
    calls = [frame["name"] for frame in peer.executes]
    assert not other.executes
    if placement == "matching":
        assert calls == ["get_compile_job", "run_tests"]
    else:
        assert calls == ["get_compile_job"]
        assert not result["success"] and result["data"]["test_job_created"] is False

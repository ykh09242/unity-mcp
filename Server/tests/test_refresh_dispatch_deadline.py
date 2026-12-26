"""Response grace never admits a new refresh after its caller's deadline."""

import ast
import asyncio
from pathlib import Path
import re
import time
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from core.config import config
from services.tools import find_gameobjects, preflight, refresh_unity as refresh, run_tests
from tests.http.test_local_project_context import A_HASH, Peer, hub_environment  # noqa: F401
from tests.test_preflight_scan_admission import admission  # noqa: F401
from transport import native_arbitration
from transport.command_budget import _CommandBudget, _HttpRequestBudget, http_request_budget
from transport.command_dispatch import CommandDispatch


def test_direct_hub_sends_have_classified_admission_owners():
    # These bypass the service forwards checked below. Only the REST writer
    # can start a refresh. Classify new direct callers before adding them.
    src = Path(__file__).resolve().parents[1] / "src"
    owners = []
    for path in src.rglob("*.py"):
        source = path.read_text(encoding="utf-8-sig")
        if "PluginHub" not in source or "send_command" not in source:
            continue
        tree = ast.parse(source)
        parents = {child: node for node in ast.walk(tree) for child in ast.iter_child_nodes(node)}
        for call in ast.walk(tree):
            if not isinstance(call, ast.Call) or ast.unparse(call.func) != "PluginHub.send_command":
                continue
            owner = parents[call]
            while not isinstance(owner, (ast.FunctionDef, ast.AsyncFunctionDef)):
                owner = parents[owner]
            owners.append((path.relative_to(src).as_posix(), owner.name))
    assert sorted(owners) == [
        ("services/resources/gameobject.py", "_send_gameobject"),
        ("services/tools/wait_for_operation.py", "fetch_observation"),
        ("transport/http_routes.py", "_execute_cli_command"),
        ("transport/http_routes.py", "read_capability"),
    ]


def test_service_deadlines_guard_the_same_command_at_dispatch():
    # _deadline alone only constrains stdio. HTTP needs the matching write guard.
    services = Path(__file__).resolve().parents[1] / "src" / "services"
    for path in services.rglob("*.py"):
        source = path.read_text(encoding="utf-8-sig")
        if not re.search(r"\b_deadline\s*=", source):
            continue
        calls = [node for node in ast.walk(ast.parse(source)) if isinstance(node, ast.Call)]
        guards = {
            call.args[0]: {key.arg: key.value for key in call.keywords}
            for call in calls
            if call.args and ast.unparse(call.func).split(".")[-1] == "wait_for_dispatch"
        }
        for send in calls:
            for key in send.keywords:
                if key.arg == "_deadline":
                    location = f"{path.name}:{send.lineno}"
                    assert send in guards, location
                    assert ast.dump(guards[send]["deadline"]) == ast.dump(key.value), location
                    assert ast.dump(guards[send]["command"]) == ast.dump(send.args[2]), location


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["none", "request", "find_gameobjects", "run_tests"])
@pytest.mark.parametrize("offset", [-0.125, 0.0, 0.125])
async def test_http_refresh_rechecks_admission_at_write(
    monkeypatch, hub_environment, tmp_path, admission, route, offset
):
    admission.now = 100.0
    admission.states = [
        lambda: {
            "external_changes_scan_complete": True,
            "external_changes_dirty": admission.observations == 1,
        }
    ]
    for module in (run_tests, refresh, native_arbitration):
        monkeypatch.setattr(module, "time", preflight.time)
    for module in (run_tests, refresh, find_gameobjects):
        monkeypatch.setattr(
            module, "get_unity_instance_from_context", AsyncMock(return_value=A_HASH)
        )
    monkeypatch.setattr(preflight, "remote_operation_allowed", AsyncMock(return_value=True))
    monkeypatch.setattr(config, "transport_mode", "http")
    hub, registry = hub_environment
    hub.configure(registry)
    peer = await Peer(hub, tmp_path).register()
    dispatch = CommandDispatch.dispatch_write
    duration = 2 if route in ("none", "request") else 300
    deadline = admission.now + duration
    attempts = []

    def delayed_write(command):
        if command.payload["name"] == "refresh_unity":
            attempts.append(command.payload["params"]["timeout_seconds"])
            admission.now = deadline + offset
        dispatch(command)

    monkeypatch.setattr(CommandDispatch, "dispatch_write", delayed_write)
    try:
        if route == "run_tests":
            started = asyncio.get_running_loop().time()
            budget = _CommandBudget(started + duration)
            async with asyncio.timeout_at(budget.expires_at) as scope:
                token = http_request_budget.set(_HttpRequestBudget(started, budget, scope))
                try:
                    result = (await run_tests.run_tests(object())).model_dump()
                finally:
                    http_request_budget.reset(token)
            assert budget.execution_evidence().dispatched is (offset < 0)
        elif route == "find_gameobjects":
            result = await find_gameobjects.find_gameobjects(object(), search_term="Cube")
        else:
            result = (
                await refresh.refresh_unity(
                    object(), compile=route, wait_for_ready=False, timeout_seconds=duration
                )
            ).model_dump()
        assert attempts == [duration]
        assert native_arbitration.pending_dispatch.get() is None
        assert refresh.refresh_request_deadline.get() is None
        if offset < 0:
            expected = ["refresh_unity"]
            if route == "find_gameobjects":
                expected.append("find_gameobjects")
            assert [frame["name"] for frame in peer.executes] == expected
            if route == "run_tests":
                # The import fit, but there is too little time to stabilize and start tests.
                assert result["data"]["reason"] == "editor_stabilizing"
            else:
                assert result["success"]
        else:
            assert not peer.executes
            assert not result["success"]
            assert result["error"] == "command_deadline_exceeded"
            assert result["data"]["dispatch"] == "not_dispatched"
            if route == "request":
                assert result["data"]["compilation"]["reason"] == "not_dispatched"
    finally:
        await hub.shutdown()


@pytest.mark.asyncio
@pytest.mark.parametrize("compile_mode", ["none", "request"])
async def test_http_refresh_lost_reply_keeps_one_uncertain_write(
    monkeypatch, hub_environment, tmp_path, compile_mode
):
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(refresh, "get_unity_instance_from_context", AsyncMock(return_value=A_HASH))
    hub, registry = hub_environment
    hub.configure(registry)
    peer = await Peer(hub, tmp_path).register()

    async def lose_reply():
        raise TimeoutError

    peer.before_reply = lose_reply
    try:
        reply = await refresh.refresh_unity(object(), compile=compile_mode, wait_for_ready=False)
        assert [frame["name"] for frame in peer.executes] == ["refresh_unity"]
        assert not reply.success and reply.data["reason"] == "outcome_unknown"
        assert reply.hint == "inspect_state_before_retry"
        if compile_mode == "request":
            assert reply.data["compilation"]["reason"] == "observation_unavailable"
            assert (
                reply.data["compilation"]["compile_id"] == peer.executes[0]["params"]["compile_id"]
            )
    finally:
        await hub.shutdown()


@pytest.mark.asyncio
@pytest.mark.parametrize("offset", [-0.125, 0.0, 0.125])
async def test_stdio_refresh_rechecks_after_framing(monkeypatch, offset):
    from tests.integration.test_command_resume_stdio import configure, resume_peer
    from transport.legacy import unity_connection

    # Leave the socket clock running. Simulate elapsed time only at the body write.
    clock = SimpleNamespace(now=time.monotonic())
    clock.monotonic = lambda: clock.now
    deadline = clock.now + 300
    monkeypatch.setattr(refresh, "time", clock)
    monkeypatch.setattr(native_arbitration, "time", clock)

    def claim(command):
        clock.now = deadline + offset
        return native_arbitration.claim_dispatch(command)

    monkeypatch.setattr(unity_connection, "claim_dispatch", claim)
    with resume_peer("preflight", reloads=0) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        monkeypatch.setattr(
            refresh,
            "get_unity_instance_from_context",
            AsyncMock(return_value=connection.instance_id),
        )
        try:
            reply = await refresh.refresh_unity(object(), wait_for_ready=False)
        finally:
            connection.disconnect()
    assert [command["type"] for command in commands] == (["refresh_unity"] if offset < 0 else [])
    assert reply.success is (offset < 0)
    if offset >= 0:
        assert reply.data["dispatch"] == "not_dispatched"

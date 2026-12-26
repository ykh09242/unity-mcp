"""REST response grace is available only after an admitted refresh write."""

import asyncio
from types import SimpleNamespace

import pytest
import pytest_asyncio

from tests.http.test_local_project_context import environment, hub_environment, payload  # noqa: F401
from tests.test_execution_receipt_integration import options
from transport.command_dispatch import CommandDispatch
from transport.execution_receipts import ExecutionReceipts

pytestmark = [
    pytest.mark.asyncio,
    pytest.mark.parametrize("route", ["/api/command", "/api/context-command"]),
]


def refresh_body(peer, route, **params):
    body = payload(
        peer.root,
        command="refresh_unity",
        params={
            "mode": "force",
            "scope": "all",
            "compile": "none",
            "wait_for_ready": False,
            **params,
        },
    )
    if route == "/api/command":
        body.pop("expected_project")
    return body


@pytest_asyncio.fixture
async def clock(monkeypatch):
    loop = asyncio.get_running_loop()
    clock = SimpleNamespace(now=loop.time())
    monkeypatch.setattr(loop, "time", lambda: clock.now)
    return clock


@pytest.mark.parametrize("key", ["timeout_seconds", "timeoutSeconds"])
@pytest.mark.parametrize("elapsed", [299.875, 300, 300.125, 305.125])
async def test_refresh_admission_at_final_write(
    environment, route, monkeypatch, clock, key, elapsed
):
    _, _, a, b, client = environment
    body = refresh_body(a, route, **{key: 300})
    write = CommandDispatch.dispatch_write

    def delay(command):
        clock.now += elapsed
        write(command)

    async def late_reply():
        clock.now += 0.25
        await asyncio.sleep(0)

    monkeypatch.setattr(CommandDispatch, "dispatch_write", delay)
    a.before_reply = late_reply
    result = (await client.post(route, json=body)).json()
    assert not b.executes
    assert len(a.executes) == int(elapsed < 300)
    if elapsed < 300:
        assert result["success"] and a.executes[0]["name"] == "refresh_unity"
    else:
        assert not result["success"] and result["data"]["dispatch"] == "not_dispatched"
        assert result["data"]["reason"] == "command_deadline_exceeded"


@pytest.mark.parametrize("compile_mode", ["none", "request"])
async def test_refresh_lost_reply_after_admission(environment, route, clock, compile_mode):
    _, _, a, b, client = environment
    body = refresh_body(a, route, timeoutSeconds=1, compile=compile_mode)

    async def lose_reply():
        clock.now += 1.125
        raise TimeoutError

    a.before_reply = lose_reply
    result = (await client.post(route, json=body)).json()
    assert [frame["name"] for frame in a.executes] == ["refresh_unity"] and not b.executes
    assert not result["success"] and result["data"]["reason"] == "outcome_unknown"
    assert result["hint"] == "inspect_state_before_retry"


@pytest.mark.parametrize(
    "params,elapsed",
    [
        ({"timeout_seconds": 1, "timeoutSeconds": 300}, 0.125),
        ({"timeoutSeconds": 1, "timeout_seconds": 300}, 0.125),
        ({"timeout_seconds": None, "timeoutSeconds": 1}, 1.125),
        ({"timeout_seconds": 1}, 1.125),
        ({}, 300.125),
    ],
)
async def test_refresh_selection_spends_native_budget(
    environment, route, clock, monkeypatch, params, elapsed
):
    hub, _, a, b, client = environment
    body = refresh_body(a, route, **params)
    selection = "get_sessions" if route == "/api/command" else "capture_local_project_context"
    select = getattr(hub, selection)

    async def delayed_selection(*args, **kwargs):
        result = await select(*args, **kwargs)
        clock.now += elapsed
        return result

    monkeypatch.setattr(hub, selection, delayed_selection)
    result = (await client.post(route, json=body)).json()
    assert not b.executes
    if elapsed < 1:
        assert result["success"] and len(a.executes) == 1
        assert a.executes[0]["timeout"] == pytest.approx(params["timeout_seconds"] - elapsed)
    else:
        assert not a.executes and not result["success"]
        assert result["data"]["dispatch"] == "not_dispatched"


async def test_receipt_preparation_spends_refresh_admission(
    environment, route, clock, tmp_path, monkeypatch
):
    import main

    _, _, a, b, client = environment
    runtime = ExecutionReceipts(tmp_path / "refresh-ledger", private_root=True)
    await runtime.start()
    execute = main.execute_receipted_rest
    prepare = runtime.prepare

    async def owned_runtime(_, *args, **kwargs):
        return await execute(runtime, *args, **kwargs)

    async def slow_preparation(**kwargs):
        prepared = await prepare(**kwargs)
        clock.now += 1.125
        return prepared

    monkeypatch.setattr(main, "execute_receipted_rest", owned_runtime)
    monkeypatch.setattr(runtime, "prepare", slow_preparation)
    try:
        body = refresh_body(a, route, timeout_seconds=1)
        body["execution"] = options(runtime, project=a.project_hash)
        first = (await client.post(route, json=body)).json()
        second = (await client.post(route, json=body)).json()
        assert not a.executes and not b.executes
        assert second["execution_receipt"]["replayed"] is True
        assert second["data"] == first["data"]
        assert first["data"]["dispatch"] == "not_dispatched"
        assert first["data"]["reason"] == "command_deadline_exceeded"
    finally:
        runtime.close()

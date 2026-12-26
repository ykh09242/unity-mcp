"""The guarded and unguarded routes must preserve the caller's test job identity."""

import pytest

from tests.http.test_local_project_context import environment, hub_environment, payload  # noqa: F401
from tests.test_batch_settlement import batch, start
from tests.test_execution_receipt_integration import options
from tests.test_start_identity import REFUSALS, acknowledgement, assert_recovery
from transport.execution_receipts import ExecutionReceipts


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("marker", REFUSALS)
@pytest.mark.parametrize("actual", ["matching", "foreign", "missing"])
async def test_rest_rejects_contradictory_start(environment, route, marker, actual):
    _, _, a, b, client = environment
    requested = "a" * 32
    params = {"mode": {"name": "EditMode", "job_id": requested, "job_session": "session"}}
    body = payload(a.root, command="run_tests", params=params)
    if route == "/api/command":
        body.pop("expected_project")
    a.reply = acknowledgement(requested, actual, marker)
    response = await client.post(route, json=body)
    assert [frame["name"] for frame in a.executes] == ["run_tests"] and not b.executes
    assert_recovery(response.json(), requested)


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
async def test_replay_preserves_settlement_without_reexecuting_omitted_toggle(
    environment, tmp_path, monkeypatch, route, operation
):
    import main

    _, _, a, b, client = environment
    runtime = ExecutionReceipts(tmp_path / "batch-ledger", private_root=True)
    await runtime.start()
    forward = main.execute_receipted_rest

    async def owned_runtime(_, *args, **kwargs):
        return await forward(runtime, *args, **kwargs)

    monkeypatch.setattr(main, "execute_receipted_rest", owned_runtime)
    try:
        commands = [
            start("A"),
            {"tool": "manage_editor", "params": {"action": "pause"}},
            start("C"),
        ]
        params = {"commands": commands}
        if operation == "batch_apply_preview":
            params["preview"] = {"token": "fixture"}
        request = payload(a.root, a.project_hash, operation, params)
        if route == "/api/command":
            request.pop("expected_project")
        request["execution"] = options(runtime, project=a.project_hash)
        a.reply = batch(commands, {"job_id": "A"}, None, omitted=True)
        first = (await client.post(route, json=request)).json()
        second = (await client.post(route, json=request)).json()
        assert [frame["name"] for frame in a.executes] == [operation] and not b.executes
        assert second["execution_receipt"]["replayed"] is True
        assert second["data"] == first["data"] == a.reply["data"]
        assert second["code"] == "batch_result_limit"
        assert (second["data"]["callSuccessCount"], second["data"]["callFailureCount"]) == (2, 0)
        assert "result" not in second["data"]["results"][1]
    finally:
        runtime.close()

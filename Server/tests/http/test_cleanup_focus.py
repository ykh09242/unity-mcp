"""Local REST cleanup retires delayed active reads on the selected Editor."""

import pytest

from tests.http.test_local_project_context import environment, hub_environment, payload  # noqa: F401
from tests.test_test_job_focus_policy import cleanup_command, delayed_first_read, policy  # noqa: F401


@pytest.mark.asyncio
@pytest.mark.parametrize("pressure", [None, "expired", "full"])
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("operation", ["run_tests", "batch_execute", "batch_apply_preview"])
async def test_cleanup_blocks_old_focus_after_rest_dispatch(
    policy, environment, monkeypatch, route, operation, pressure
):
    _, _, a, b, client = environment
    params, a.reply = cleanup_command(operation, " TrUe ")
    request = payload(a.root, a.project_hash, operation, params)
    if route == "/api/command":
        request.pop("expected_project")
    async with delayed_first_read(monkeypatch, f"Same@{a.project_hash}", pressure=pressure):
        response = (await client.post(route, json=request)).json()
        assert response["success"] is True, response
    assert [frame["name"] for frame in a.executes] == [operation] and not b.executes
    policy.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("operation", ["run_tests", "batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize(
    "marker", [{"dispatch": "unknown"}, {"_mcp_status": "pending"}, {"isError": True}, {}]
)
async def test_cleanup_dispatch_agrees_with_focus_retirement(
    policy, environment, monkeypatch, route, operation, marker
):
    _, _, a, _, client = environment
    params, a.reply = cleanup_command(operation, True)
    if operation == "run_tests":
        a.reply = {"status": "success", "result": a.reply, **marker}
    else:
        a.reply["data"]["results"][0].update(marker)
    request = payload(a.root, a.project_hash, operation, params)
    if route == "/api/command":
        request.pop("expected_project")
    async with delayed_first_read(monkeypatch, f"Same@{a.project_hash}", pressure="expired"):
        response = (await client.post(route, json=request)).json()
        assert response.get("result", response)["success"] is (not marker), response
    assert policy.await_count == int(bool(marker))


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize(
    "change",
    ["tool", "state", "missing", "truncated", "index", "omitted", "false_marker", "refusal"],
)
async def test_unconfirmed_cleanup_does_not_retire_delayed_read(
    policy, environment, monkeypatch, route, operation, change
):
    _, _, a, b, client = environment
    params, a.reply = cleanup_command(operation, True)
    data = a.reply["data"]
    outcome = data["outcomes"][0]
    if change == "tool":
        outcome["tool"] = "get_test_job"
    elif change == "state":
        del outcome["state"]
    elif change == "truncated":
        outcome["toolTruncated"] = True
    elif change == "index":
        outcome["index"] = False
    elif change in ("omitted", "false_marker"):
        data["results"][0]["resultOmitted"] = change == "omitted"
    elif change == "refusal":
        a.reply.update(success=False, execution_receipt={"status": "not_dispatched"})
    else:
        data["results"].clear()
    request = payload(a.root, a.project_hash, operation, params)
    if route == "/api/command":
        request.pop("expected_project")
    async with delayed_first_read(monkeypatch, f"Same@{a.project_hash}", pressure="expired"):
        response = (await client.post(route, json=request)).json()
    assert (response.get("result", response)["success"], policy.await_count) == (False, 1)
    assert len(a.executes) == 1 and not b.executes


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("operation", [None, "batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("tool", ["get_test_job", "cancel_test_job"])
@pytest.mark.parametrize("change", ["none", "id", "owner", "ambiguous", "not_started", "delivery"])
async def test_mixed_job_observation_on_first_read_and_reopened_receipt(
    policy, environment, monkeypatch, tmp_path, route, operation, tool, change
):
    import main
    from tests.test_batch_settlement import batch
    from tests.test_execution_receipt_integration import options
    from transport.command_resume import completed_delivery_error
    from transport.execution_receipts import ExecutionReceipts

    _, _, a, b, client = environment
    params = {"job_id": "job"}
    conflict = change != "none"
    a.reply = {
        "status": "success",
        "data": {"job_id": "other" if change == "id" else "job"},
        "result": {"success": True, "data": {"job_id": "job", "status": "cancelled"}},
    }
    inner = a.reply["result"]["data"]
    inner["native_control"] = {
        "job_id": "other" if change == "owner" else "job",
        "released": True,
        "ambiguous": change == "ambiguous",
    }
    if change == "not_started":
        a.reply["data"]["execution"] = "not_started"
    elif change == "delivery":
        inner.update(completed_delivery_error(tool, "result_payload_limit")["data"])
    if operation:
        commands = [{"tool": tool, "params": params}]
        params = {"commands": commands}
        if operation == "batch_apply_preview":
            params["preview"] = {"token": "fixture"}
        raw = batch(commands, None)
        raw["data"]["results"][0]["result"] = a.reply
        a.reply = raw
    request = payload(a.root, a.project_hash, operation or tool, params)
    if route == "/api/command":
        request.pop("expected_project")
    forward = main.execute_receipted_rest

    async def owned_runtime(_, *args, **kwargs):
        return await forward(runtime, *args, **kwargs)

    monkeypatch.setattr(main, "execute_receipted_rest", owned_runtime)
    async with delayed_first_read(monkeypatch, f"Same@{a.project_hash}", pressure="expired"):
        for replay in (False, True):
            runtime = ExecutionReceipts(tmp_path / "observation-ledger", private_root=True)
            await runtime.start()
            try:
                if not replay:
                    request["execution"] = options(runtime, project=a.project_hash)
                value = (await client.post(route, json=request)).json()
                assert value["execution_receipt"]["replayed"] is replay
                if operation:
                    assert value["success"] is not conflict
                    detail = value["data"]
                    assert (detail["callSuccessCount"], detail["callFailureCount"]) == (
                        int(not conflict),
                        int(conflict),
                    )
                    value = detail["results"][0]["result"]
                verdict = value.get("result", value)
                assert verdict["success"] is not conflict
                if conflict:
                    assert "other" not in str(verdict)
                else:
                    assert verdict["data"]["job_id"] == "job"
            finally:
                runtime.close()
    assert [frame["name"] for frame in a.executes] == [operation or tool] and not b.executes
    assert policy.await_count == int(conflict)

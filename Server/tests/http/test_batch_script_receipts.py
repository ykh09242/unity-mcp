"""A protected REST replay binds script receipts without repeating native work."""

import pytest

from services import batch_member_checks
from tests.http.test_local_project_context import environment, hub_environment, payload  # noqa: F401
from tests.test_batch_final_verification import SHA, ordered_commit, saved, script
from tests.test_batch_settlement import batch
from tests.test_execution_receipt_integration import options
from transport.execution_receipts import ExecutionReceipts, execute_receipted_rest


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("case", ["historical", "pending", "saved"])
@pytest.mark.parametrize("ordered", [False, True])
async def test_checked_script_receipt_survives_store_reopen(
    environment, tmp_path, monkeypatch, route, operation, case, ordered
):
    import main

    _, _, a, b, client = environment
    root = tmp_path / "script-receipts"
    runtime = ExecutionReceipts(root, private_root=True)
    await runtime.start()

    async def execute(_, *args, **kwargs):
        return await execute_receipted_rest(runtime, *args, **kwargs)

    monkeypatch.setattr(main, "execute_receipted_rest", execute)
    try:
        if ordered:
            command, body = ordered_commit(True)
        else:
            command, body = (
                script("create"),
                saved(refresh_status="failed", refresh_confirmation="unknown"),
            )
        commands = [command]
        confirmed = case == "saved"
        if case == "historical" and ordered:
            body["bytes_sha256"] = SHA
        elif not confirmed:
            body["_mcp_status"] = "pending"
        a.reply = batch(commands, body)
        params = {"commands": commands}
        if operation == "batch_apply_preview":
            params["preview"] = {"token": "fixture"}
        request = payload(a.root, a.project_hash, operation, params)
        if route == "/api/command":
            request.pop("expected_project")
        request["execution"] = options(runtime, project=a.project_hash)
        with monkeypatch.context() as issued:
            if case == "historical":
                issued.setattr(
                    batch_member_checks,
                    "check_raw_batch",
                    lambda reply, *_, original_envelope: reply,
                )
            first = (await client.post(route, json=request)).json()
        receipt = first["execution_receipt"]["receipt_id"]
        original = runtime.store._files.read_result(receipt)
        runtime.close()
        runtime = ExecutionReceipts(root, private_root=True)
        await runtime.start()
        second = (await client.post(route, json=request)).json()
        assert second["execution_receipt"]["replayed"] is True
        assert [frame["name"] for frame in a.executes] == [operation] and not b.executes
        assert first["success"] is (confirmed or case == "historical")
        assert second["success"] is confirmed
        data = second["data"]
        row = data["results"][0]
        assert row["callSucceeded"] is row["result"]["success"] is confirmed
        assert data["outcomes"][0]["state"] == ("succeeded" if confirmed else "failed")
        assert (data["callSuccessCount"], data["callFailureCount"]) == (
            int(confirmed),
            int(not confirmed),
        )
        if confirmed:
            assert row["result"]["data"] == body
        else:
            assert "source_saved" not in row["result"].get("data", {})
        if case != "historical":
            assert first["data"] == data
        assert runtime.store._files.read_result(receipt) == original
    finally:
        runtime.close()

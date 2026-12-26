"""Observe a dropped CLI response through the real REST routes and a reopened store."""

import json

import httpx
import pytest

from cli.utils import connection, execution_receipts
from cli.utils.config import CLIConfig
from tests.http.test_local_project_context import environment, hub_environment  # noqa: F401
from tests.test_compile_job_contracts import native_job
from transport import http_routes
from transport.execution_receipts import ExecutionReceipts


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
async def test_lost_compile_reply_keeps_original_addresses_and_retained_evidence(
    environment, tmp_path, monkeypatch, route
):
    import main

    _, _, editor, other, client = environment
    config = CLIConfig(
        unity_instance=editor.project_hash,
        expected_project_root=editor.root if route == "/api/context-command" else None,
    )
    params = {"compile": "ReQuEsT", "compile_id": "1" * 32}
    original = {"compilation": native_job("2" * 32, "success"), "compilation_goal_satisfied": True}
    editor.reply = {"success": True, "data": original}
    execute = main.execute_receipted_rest
    control = http_routes.rest_receipt_control

    async def owned_execute(_, *args, **kwargs):
        return await execute(runtime, *args, **kwargs)

    async def owned_control(_, *args, **kwargs):
        return await control(runtime, *args, **kwargs)

    requests = []

    async def forward(request):
        assert request.url.path == route
        body = json.loads(request.content)
        requests.append(body["type"])
        response = await client.post(route, json=body)
        if response.status_code != 200 or (
            body["type"] == "get_execution_receipt"
            and not execution_receipts.valid_control_response(response.json(), body["params"])
        ):
            pytest.fail(response.text)
        if len(requests) == 2:
            assert response.json()["execution_receipt"]["status"] == "completed"
            raise httpx.ReadError("Drop only the first acknowledgement", request=request)
        return response

    monkeypatch.setattr(main, "execute_receipted_rest", owned_execute)
    monkeypatch.setattr(http_routes, "rest_receipt_control", owned_control)
    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(forward)),
    )
    root = tmp_path / "compile-ledger"
    runtime = ExecutionReceipts(root, private_root=True)
    await runtime.start()
    try:
        options = execution_receipts.execution_options(
            config, runtime.store.store_id, "cli-compile-fixture", True
        )
        with pytest.raises(connection.UnityCommandError) as lost:
            await execution_receipts._execute("refresh_unity", params, config, options)
        recovery = lost.value.response["data"]
        assert "follow_up" in recovery, (requests, lost.value.response)
        assert recovery["follow_up"]["next_call"]["arguments"] == {
            "compile_id": params["compile_id"],
            "unity_instance": editor.project_hash,
        }
        assert requests == ["get_execution_receipt", "refresh_unity"]
    finally:
        runtime.close()

    runtime = ExecutionReceipts(root, private_root=True)
    await runtime.start()
    try:
        lookup = {"action": "get", "include_result": True, **recovery["lookup"]}
        for replayed in (False, True):
            if replayed:
                # Only an explicit user repeat asks for replay. The original key
                # must return the stored response without another native send.
                projected = await execution_receipts._execute(
                    "refresh_unity", params, config, options
                )
                assert projected["execution_receipt"]["replayed"] is True
                assert projected["data"]["compilation"]["compile_id"] == params["compile_id"]
                assert projected["data"]["compilation_goal_satisfied"] is False
            record = await connection.send_command("get_execution_receipt", lookup, config)
            assert execution_receipts.valid_control_response(record, lookup)
            stored = record["structuredContent"]["result"]["structuredContent"]
            assert stored["body"]["data"] == original
        assert [frame["name"] for frame in editor.executes] == ["refresh_unity"]
        assert editor.executes[0]["params"] == params and not other.executes
    finally:
        runtime.close()

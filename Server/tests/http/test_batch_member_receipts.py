"""A checked batch must survive a fresh REST receipt reader without a second dispatch."""

import json

import pytest

from tests.http.test_local_project_context import Peer, environment, hub_environment, payload  # noqa: F401
from tests.test_batch_member_evidence import PUBLIC_CASES, assert_member_decision, member_case
from tests.test_execution_receipt_integration import options
from transport import http_routes
from transport.execution_receipts import (
    ExecutionReceipts,
    execute_receipted_rest,
    rest_receipt_control,
)


@pytest.fixture(autouse=True)
def receipt_peer_heartbeats(monkeypatch):
    """The grouped disk writes can outlive the inert peer's normal heartbeat timeout."""
    send = Peer.send

    async def reply(peer, message):
        if message["type"] == "websocket.send" and json.loads(message["text"])["type"] == "ping":
            return await peer.endpoint.on_receive(
                peer.websocket,
                {"type": "pong", "session_id": peer.websocket.state.plugin_session_id},
            )
        return await send(peer, message)

    monkeypatch.setattr(Peer, "send", reply)


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
async def test_batch_member_reopened_receipt(environment, tmp_path, monkeypatch, route, operation):
    import main

    _, _, first_editor, other_editor, client = environment
    project = first_editor.project_hash
    root = tmp_path / "members"
    runtime = ExecutionReceipts(root, private_root=True)

    async def execute(_, *args, **kwargs):
        return await execute_receipted_rest(runtime, *args, **kwargs)

    async def lookup(_, *args, **kwargs):
        return await rest_receipt_control(runtime, *args, **kwargs)

    monkeypatch.setattr(main, "execute_receipted_rest", execute)
    monkeypatch.setattr(http_routes, "rest_receipt_control", lookup)
    try:
        await runtime.start()
        issued = []
        for kind, case in PUBLIC_CASES:
            commands, first_editor.reply = member_case(kind, case, project)
            params = {"commands": commands}
            if operation == "batch_apply_preview":
                params["preview"] = {"token": "fixture"}
            request = payload(first_editor.root, project, operation, params)
            if route == "/api/command":
                request.pop("expected_project")
            request["execution"] = options(runtime, project=project, key=f"checked-{kind}-{case}")
            first = (await client.post(route, json=request)).json()
            assert_member_decision(first, commands, case, target=project)
            receipt_id = first["execution_receipt"]["receipt_id"]
            issued.append((request, first, runtime.store._files.read_result(receipt_id)))

        # Replay all distinct keys against the reopened store in reverse order.
        runtime.close()
        runtime = ExecutionReceipts(root, private_root=True)
        await runtime.start()
        for request, first, retained in reversed(issued):
            duplicate = (await client.post(route, json=request)).json()
            assert duplicate["execution_receipt"]["replayed"] is True
            receipt = first["execution_receipt"]
            read = {
                "type": "get_execution_receipt",
                "params": {
                    "action": "get",
                    "store_id": receipt["store_id"],
                    "project_hash": project,
                    "receipt_id": receipt["receipt_id"],
                    "include_result": True,
                },
            }
            stored = (await client.post("/api/command", json=read)).json()["structuredContent"]
            lookup_body = stored["result"]["structuredContent"]["body"]
            assert first["data"] == duplicate["data"] == lookup_body["data"]
            assert first["success"] is duplicate["success"] is lookup_body["success"]
            assert runtime.store._files.read_result(receipt["receipt_id"]) == retained
        assert [frame["name"] for frame in first_editor.executes] == [operation] * len(issued)
        assert not other_editor.executes
    finally:
        runtime.close()

"""Delivery must be checked before either transport drops the outer frame."""

import json

import pytest

from models.unity_response import checked_job_receipt, normalize_unity_response
from tests.test_batch_member_evidence import JOB_ACTIONS
from tests.test_stdio_json_codec import reply_connection  # noqa: F401


@pytest.mark.parametrize("name", [*JOB_ACTIONS, "get_tool_states"])
@pytest.mark.parametrize("peer", ["http", "stdio"])
@pytest.mark.parametrize(
    "change", ["valid", "dispatch", "pending", "lost", "refusal", "receipt", "handler"]
)
def test_outer_frame_is_checked_before_unwrapping(reply_connection, name, peer, change):
    if name == "get_tool_states":
        params, data = {}, {"tools": []}
    else:
        action, key = JOB_ACTIONS[name]
        params, data = {"action": action, key: "A"}, {key: "A"}
    handler = {"success": True, "data": data}
    raw = {"status": "success", "result": handler}
    if change == "dispatch":
        raw["dispatch"] = "not_dispatched"
    elif change == "pending":
        raw["_mcp_status"] = "pending"
    elif change == "lost":
        raw["data"] = {"execution": "completed", "native_resume_state": "completed"}
    elif change == "refusal":
        handler.update(success=False, error="refused")
    elif change == "receipt":
        raw["execution_receipt"] = {"status": "not_dispatched"}
    elif change == "handler":
        data["dispatch"] = "unknown"

    if peer == "http":
        result = normalize_unity_response(raw, command=(name, params))
    else:
        conn, sock = reply_connection(json.dumps(raw).encode())
        result = conn.send_command(name, params)
        assert len(sock.sent) == 2
    assert result["success"] is (change == "valid")
    if change == "valid":
        assert result["data"] == data
    elif change == "refusal":
        assert result["error"] == "refused"


@pytest.mark.parametrize("name", JOB_ACTIONS)
@pytest.mark.parametrize("supplied", [True, False])
def test_standalone_receipt_keeps_wrapped_failure_without_granting_credit(name, supplied):
    action, key = JOB_ACTIONS[name]
    params = {"action": action}
    if supplied:
        params[key] = "A"
    elif name == "manage_editor":
        params = {"action": "play", "wait_until": "ready"}
    failure = {"success": False, "error": "refused"}
    raw = {"status": "success", "result": failure}
    assert checked_job_receipt(name, params, raw) == failure
    raw["result"] = {"success": True, "data": {key: "A"}}
    assert checked_job_receipt(name, params, raw) == raw
    raw["dispatch"] = "unknown"
    assert checked_job_receipt(name, params, raw)["success"] is False


@pytest.mark.parametrize("name", ["manage_build", "manage_packages"])
@pytest.mark.parametrize("wrapped", [True, False])
@pytest.mark.parametrize("change", ["none", "refused", "different_id", "transport_pending"])
def test_pending_job_is_an_acknowledgment_only_on_a_confirmed_transport(name, wrapped, change):
    from services.batch_member_checks import check_raw_batch
    from tests.test_batch_settlement import batch

    params = {"action": "status", "job_id": "A"}
    command = {"tool": name, "params": params}
    data = {"job_id": "B" if change == "different_id" else "A"}
    pending = {"success": True, "_mcp_status": "pending", "data": data}
    if change == "refused":
        data["dispatch"] = "not_dispatched"
    raw = {"status": "success", "result": pending} if wrapped else pending
    if change == "transport_pending":
        raw = {"status": "success", "_mcp_status": "pending", "result": pending}
    expected = change == "none"
    result = normalize_unity_response(raw, command=(name, params))
    assert checked_job_receipt(name, params, result)["success"] is expected
    if expected:
        assert result["_mcp_status"] == "pending"
    parent = batch([command], data)
    parent["data"]["results"][0]["result"] = raw
    checked = check_raw_batch(parent, {"commands": [command]})
    assert checked["success"] is expected
    assert checked["data"]["callSuccessCount"] == int(expected)


@pytest.mark.parametrize(
    "handler",
    [pytest.param(..., id="missing"), {}, None, {"success": True, "data": {"job_id": "owned"}}],
)
def test_editor_assigned_build_needs_a_handler_on_every_read(handler):
    from services.batch_member_checks import check_raw_batch
    from tests.test_batch_settlement import batch
    from transport.execution_receipts import _checked_rest_replay

    command = {"tool": "manage_build", "params": {"action": "build"}}
    params = {"commands": [command]}
    parent = batch([command], {})
    reply = {"status": "success"}
    if handler is not ...:
        reply["result"] = handler
    expected = handler is not ... and bool(handler)
    parent["data"]["results"][0]["result"] = reply
    first = check_raw_batch(parent, params)
    replay = _checked_rest_replay("batch_execute", params, "Editor", json.loads(json.dumps(first)))
    for checked in (first, replay):
        assert checked["success"] is expected
        assert checked["data"]["callSuccessCount"] == int(expected)
    direct = normalize_unity_response(reply, command=("manage_build", command["params"]))
    assert direct["success"] is expected

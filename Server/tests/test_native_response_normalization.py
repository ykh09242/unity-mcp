"""Native dispatcher envelopes retain business values and response controls."""

import ast
from collections import Counter
import json
from pathlib import Path

import pytest

from models.unity_response import (
    extract_unity_result,
    normalize_unity_response,
    result_delivery_uncertain,
)
from models.response_limits import MAX_RESPONSE_DEPTH, response_limit_error


@pytest.mark.parametrize(
    "payload",
    [
        [1, {"enabled": False}, None],
        [],
        "owned-result",
        "",
        42,
        0,
        1.5,
        True,
        False,
        None,
        {},
        {"data": [1, 2], "label": "owned"},
        {"message": "business", "code": 7, "label": "owned", "data": None},
        {"status": "business", "code": 7},
        {"_mcp_status": ["business"], "data": [], "label": "owned"},
    ],
)
def test_native_success_envelope_preserves_arbitrary_business_data(payload):
    response = normalize_unity_response({"status": "success", "result": payload})

    assert response["success"] is True
    assert response["data"] == payload
    assert type(response["data"]) is type(payload)
    assert normalize_unity_response(response) == response


@pytest.mark.parametrize(
    "payload",
    [
        {"success": True, "message": "Done", "data": False},
        {"success": False, "error": "Rejected", "code": 0, "hint": "retry", "data": []},
        {"_mcp_status": "pending", "_mcp_poll_interval": 0.1, "data": {"job_id": "owned"}},
        {"_mcp_status": "complete", "data": [1, 2]},
        {"_mcp_status": "error", "success": True, "error": "Rejected", "data": {}},
    ],
)
def test_native_envelope_retains_response_and_polling_controls(payload):
    assert normalize_unity_response({"status": "success", "result": payload}) == payload


def test_native_dispatch_failure_retains_metadata_and_diagnostics():
    response = normalize_unity_response(
        {"status": "error", "error": "Dispatch rejected", "code": "not_dispatched"}
    )

    assert response == {
        "success": False,
        "message": None,
        "error": "Dispatch rejected",
        "code": "not_dispatched",
        "data": None,
    }


@pytest.mark.parametrize("payload", [False, 0, "", [], {}, None])
def test_legacy_response_data_values_are_not_reinterpreted(payload):
    response = normalize_unity_response(
        {"status": "success", "result": {"message": "Done", "data": payload}}
    )

    assert response["message"] == "Done"
    assert response["data"] == payload
    assert type(response["data"]) is type(payload)


@pytest.mark.parametrize(
    "payload",
    [
        {"message": "business"},
        {"data": {"x": 1}},
        {"error": "business"},
        {"status": "business"},
        {"_mcp_status": "pending", "data": {"job_id": "owned"}},
        False,
        None,
        [],
    ],
)
def test_native_extraction_leaves_adaptation_to_custom_caller(payload):
    assert extract_unity_result({"status": "success", "result": payload}) == payload


def test_native_extraction_retains_dispatch_failures():
    response = extract_unity_result({"status": "error", "error": "Dispatch rejected", "code": 0})

    assert response["success"] is False
    assert response["error"] == "Dispatch rejected"
    assert response["code"] == 0


@pytest.mark.parametrize("adapt", [normalize_unity_response, extract_unity_result])
def test_native_envelope_bounds_apply_before_result_extraction(adapt):
    payload = []
    for _ in range(MAX_RESPONSE_DEPTH + 1):
        payload = [payload]

    assert adapt({"status": "success", "result": payload}) == response_limit_error()


def oversized_reply():
    payload = []
    for _ in range(MAX_RESPONSE_DEPTH + 1):
        payload = [payload]
    return {"status": "success", "result": {"success": True, "data": payload}}


def assert_uncertain_limit(reply):
    assert reply["success"] is False
    assert reply["hint"] == "inspect_state_before_retry"
    assert result_delivery_uncertain(reply["data"])
    assert reply["data"] == {
        "reason": "response_payload_limit",
        "execution": "unknown",
        "outcome": "unknown",
        "retry_safe": False,
    }


@pytest.mark.asyncio
@pytest.mark.parametrize("http", [False, True])
@pytest.mark.parametrize("command", ["get_test_job", "cancel_test_job"])
async def test_job_reply_limit_keeps_read_and_cancel_distinct(monkeypatch, http, command):
    from transport import unity_transport as transport

    async def send(*args, **kwargs):
        return oversized_reply()

    monkeypatch.setattr(transport.config, "http_remote_hosted", False)
    monkeypatch.setattr(transport, "_is_http_transport", lambda: http)
    monkeypatch.setattr(transport.PluginHub, "send_command_for_instance", send)
    reply = await transport.send_with_unity_instance(send, None, command, {"job_id": "a" * 32})
    if command == "get_test_job":
        assert reply == response_limit_error()
    else:
        assert_uncertain_limit(reply)


@pytest.mark.asyncio
@pytest.mark.parametrize("custom", [False, True])
async def test_remote_adaptation_and_rest_limit_after_mutation(monkeypatch, custom):
    from transport import http_routes, unity_transport as transport

    async def send(*args, **kwargs):
        return oversized_reply()

    monkeypatch.setattr(transport.config, "http_remote_hosted", False)
    monkeypatch.setattr(transport, "_is_http_transport", lambda: True)
    monkeypatch.setattr(transport.PluginHub, "send_command_for_instance", send)
    name = "custom_mutation" if custom else "manage_gameobject"
    params = {"action": "create"}
    reply = await transport.send_with_unity_instance(
        send, None, name, params, _response_adapter=extract_unity_result if custom else None
    )
    assert_uncertain_limit(reply)
    rest = await http_routes._command_response(oversized_reply(), command=(name, params))
    assert_uncertain_limit(json.loads(rest.body))


def test_batch_cancellation_is_distinct_from_read_and_unexecuted_member():
    from services.batch_member_checks import check_raw_batch

    commands = [
        {"tool": name, "params": {"job_id": "a" * 32}}
        for name in ("cancel_test_job", "get_test_job", "cancel_test_job")
    ]
    rows = [
        {"tool": command["tool"], "callSucceeded": True, "result": oversized_reply()}
        for command in commands[:2]
    ]
    refusal = {"success": False, "data": {"dispatch": "not_dispatched"}}
    rows.append(
        {"tool": "cancel_test_job", "callSucceeded": False, "notExecuted": True, "result": refusal}
    )
    reply = check_raw_batch({"success": True, "data": {"results": rows}}, {"commands": commands})
    assert reply["success"] is False
    assert_uncertain_limit(rows[0]["result"])
    assert rows[1]["result"] == response_limit_error()
    assert rows[2]["result"] is refusal


def test_existing_refusal_does_not_become_execution_evidence():
    value = response_limit_error()
    value["data"]["dispatch"] = "not_dispatched"
    assert normalize_unity_response(value, command=("execute_code", {})) is value
    assert value["data"] == {"reason": "response_payload_limit", "dispatch": "not_dispatched"}
    assert not result_delivery_uncertain(value["data"])


@pytest.mark.asyncio
@pytest.mark.parametrize("command", ["manage_gameobject", "cancel_test_job", "get_test_job"])
async def test_cli_normalizes_oversized_peer_reply_once(monkeypatch, command):
    import httpx
    from cli.utils import connection

    calls = []

    def peer(request):
        calls.append(json.loads(request.content)["type"])
        return httpx.Response(200, json=oversized_reply())

    monkeypatch.setattr(connection, "_auth_headers", lambda config: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda config: httpx.AsyncClient(transport=httpx.MockTransport(peer)),
    )
    params = (
        {"action": "create", "name": "Fixture"}
        if command == "manage_gameobject"
        else {"job_id": "a" * 32}
    )
    reply = await connection.send_command(command, params, connection.CLIConfig())
    if command == "get_test_job":
        assert reply == response_limit_error()
    else:
        assert_uncertain_limit(reply)
    assert calls == [command]


def test_unnamed_response_bounds_are_observations_or_transport_diagnostics():
    # A new command adapter must pass its command at the first bound. Otherwise
    # the reason alone cannot distinguish it from a pre-dispatch rejection.
    src = Path(__file__).resolve().parents[1] / "src"
    helpers = {
        "bound_response",
        "normalize_unity_response",
        "extract_unity_result",
        "normalize_requested_job",
    }
    unclassified = Counter()
    for path in src.rglob("*.py"):
        source = path.read_text(encoding="utf-8")
        if not any(helper in source for helper in helpers):
            continue
        for call in ast.walk(ast.parse(source)):
            if not isinstance(call, ast.Call):
                continue
            name = getattr(call.func, "id", None) or getattr(call.func, "attr", None)
            if name in helpers and not any(k.arg == "command" for k in call.keywords):
                unclassified[path.relative_to(src).as_posix(), name] += 1

    assert unclassified == {
        ("models/unity_response.py", "bound_response"): 1,  # resource parsing
        ("models/unity_response.py", "normalize_unity_response"): 1,  # already bounded
        ("services/job_completion.py", "normalize_unity_response"): 1,  # Editor state
        ("services/resources/gameobject.py", "normalize_unity_response"): 1,
        ("services/tools/run_tests.py", "normalize_requested_job"): 1,  # passive observer
        ("services/tools/set_active_instance.py", "normalize_unity_response"): 1,
        ("services/tools/wait_for_operation.py", "normalize_unity_response"): 1,
        ("transport/http_routes.py", "bound_response"): 6,  # timeout, context and refusal details
    }

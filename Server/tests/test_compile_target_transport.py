"""Preserve original Editor ownership through transport normalization."""

import ast
from collections import Counter
import json
from pathlib import Path
from unittest.mock import AsyncMock

import httpx
import pytest

from services.tools import refresh_unity as refresh
from tests.test_cli_receipt_projections import COMPILE_ID, INSTANCE, invoke  # noqa: F401
from tests.test_cli_refresh_readiness import TARGET, ready_state, refresh_cli  # noqa: F401
from tests.test_compile_job_contracts import native_job
from tests.test_stdio_json_codec import reply_connection  # noqa: F401
from transport import unity_transport
from transport.legacy import unity_connection


FAILED_OBSERVATIONS = {
    "status": {"status": "error"},
    "error": {"error": "failed read"},
    "is_error": {"isError": True},
    "pending": {"_mcp_status": "pending"},
    "refused": {"data": {"dispatch": "not_dispatched"}},
    "unknown": {"data": {"reason": "outcome_unknown"}},
    "unknown_dispatch": {"dispatch": "unknown"},
}


def test_compile_read_callers_are_classified():
    """Classify each dispatch or permission check before accepting a new reader."""
    root = Path(__file__).resolve().parents[1] / "src"
    calls = Counter()
    for path in root.rglob("*.py"):
        source = path.read_text(encoding="utf-8-sig")
        if "get_compile_job" not in source:
            continue
        for call in ast.walk(ast.parse(source)):
            if not isinstance(call, ast.Call):
                continue
            values = [*call.args, *(keyword.value for keyword in call.keywords)]
            if any(
                isinstance(arg, ast.Constant) and arg.value == "get_compile_job" for arg in values
            ):
                name = getattr(call.func, "id", None) or getattr(call.func, "attr", None)
                calls[path.relative_to(root).as_posix(), name] += 1
    assert calls == {
        ("cli/commands/editor.py", "run_command"): 1,
        ("services/script_quality/service.py", "_send"): 1,
        ("services/source_freshness.py", "permitted"): 1,
        ("services/source_freshness.py", "dispatch"): 1,
        ("services/test_selectors.py", "dispatch"): 1,
        ("services/tools/get_compile_job.py", "send_job_observation"): 1,
        ("services/verification/service.py", "native"): 1,
    }


@pytest.mark.parametrize("case", FAILED_OBSERVATIONS)
def test_raw_compile_read_does_not_expose_an_unconfirmed_cycle(invoke, case):
    peer, run = invoke
    peer.wrapped = True
    peer.execution_envelope.update(FAILED_OBSERVATIONS[case])
    peer.result_updates["data"] = native_job(COMPILE_ID, "success")
    result = run(
        [
            "--no-project-context",
            "--format",
            "json",
            "--instance",
            INSTANCE,
            "raw",
            "get_compile_job",
            json.dumps({"compile_id": COMPILE_ID}),
        ],
        1,
    )
    assert len(peer.requests) == 1
    response = json.loads(result.stdout)
    assert response["success"] is False and "result" not in response
    assert not response.get("data")


@pytest.mark.asyncio
@pytest.mark.parametrize("case", [*FAILED_OBSERVATIONS, "clean"])
@pytest.mark.parametrize("placement", ["outer", "handler"])
@pytest.mark.parametrize("transport", ["http", "stdio"])
async def test_public_compile_read_requires_complete_delivery(
    monkeypatch, reply_connection, transport, placement, case
):
    from services.tools import get_compile_job as status
    from tests.test_source_freshness_contracts import current

    handler = {
        "success": True,
        "data": native_job(COMPILE_ID, "success"),
        "source_freshness": current(),
    }
    raw = {"status": "success", "result": handler}
    layer = raw if placement == "outer" else handler
    if case != "clean":
        for key, value in FAILED_OBSERVATIONS[case].items():
            if key == "data":
                layer.setdefault("data", {}).update(value)
            else:
                layer[key] = value
    monkeypatch.setattr(status, "get_unity_instance_from_context", AsyncMock(return_value=INSTANCE))
    monkeypatch.setattr(unity_transport, "_is_http_transport", lambda: transport == "http")
    if transport == "http":
        send = AsyncMock(return_value=raw)
        monkeypatch.setattr(unity_transport.PluginHub, "send_command_for_instance", send)
    else:
        conn, sock = reply_connection(json.dumps(raw).encode())
        conn.instance_id = INSTANCE
        monkeypatch.setattr(unity_connection, "_unity_connection_pool", None)
        monkeypatch.setattr(unity_connection, "_select_connection", AsyncMock(return_value=conn))
    response = await status.get_compile_job(None, COMPILE_ID, observe_source=True)
    if transport == "http":
        send.assert_awaited_once()
    else:
        assert len(sock.sent) == 2
    assert response.data["compile_id"] == COMPILE_ID
    assert response.data["outcome"] == ("success" if case == "clean" else "unknown")
    assert (response.source_freshness is not None) is (case == "clean")


@pytest.mark.parametrize("matches", [True, False])
def test_cli_compile_read_checks_transport_owner(invoke, matches):
    peer, run = invoke
    peer.wrapped = True
    peer.execution_envelope["unity_instance"] = INSTANCE if matches else "Other@" + "d" * 16
    peer.result_updates["data"] = native_job(COMPILE_ID, "success")
    result = run(
        [
            "--no-project-context",
            "--format",
            "json",
            "--instance",
            INSTANCE,
            "raw",
            "get_compile_job",
            json.dumps({"compile_id": COMPILE_ID}),
        ],
        int(not matches),
    )
    assert len(peer.requests) == 1
    document = json.loads(result.stdout)
    if matches:
        assert document["data"]["outcome"] == "success"
    else:
        assert document["error"] == "compile_editor_identity_unverified"
        assert '"outcome": "success"' not in result.stdout


@pytest.mark.asyncio
@pytest.mark.parametrize("transport", ["http", "stdio"])
@pytest.mark.parametrize("command", ["refresh_unity", "get_compile_job"])
@pytest.mark.parametrize("matches", [True, False])
async def test_transport_unwrap_keeps_compile_target_conflicts(
    monkeypatch, reply_connection, transport, command, matches
):
    from services.compile_projection import compile_targets_agree

    params = {"compile_id": COMPILE_ID}
    job = native_job(COMPILE_ID, "success")
    data = job
    if command == "refresh_unity":
        params["compile"] = "request"
        data = {"compilation": job}
    envelope = {
        "status": "success",
        "unity_instance": INSTANCE if matches else "Other@" + "d" * 16,
        "result": {"success": True, "data": data},
    }
    if transport == "stdio":
        conn, sock = reply_connection(json.dumps(envelope).encode())
        conn.instance_id = INSTANCE
        reply, _ = unity_connection._send_command_with_retry(
            command, params, max_retries=0, retry_on_reload=False
        )
        assert len(sock.sent) == 2
    else:
        monkeypatch.setattr(unity_transport, "_is_http_transport", lambda: True)
        send = AsyncMock(return_value=envelope)
        monkeypatch.setattr(unity_transport.PluginHub, "send_command_for_instance", send)
        reply = await unity_transport.send_with_unity_instance(None, INSTANCE, command, params)
        send.assert_awaited_once()
    assert compile_targets_agree(INSTANCE, reply) is matches


def compile_reply(command, params, placement, matches):
    compile_id = params["compile_id"]
    if command == "refresh_unity":
        job = native_job(compile_id, "unknown")
        job.update(state="running", finished_at_unix_ms=None, collection_complete=False)
        if placement in FAILED_OBSERVATIONS:
            job.update(
                state="requested",
                attribution="unconfirmed",
                generation=None,
                candidate_generations=[],
                started_at_unix_ms=None,
            )
        if placement == "initial":
            return {
                "status": "success",
                "editor_target": TARGET,
                "result": {"success": True, "data": {"compilation": job}},
            }
        return {
            "status": "success",
            "result": {"success": True, "data": {"editor_target": TARGET, "compilation": job}},
        }
    assert command == "get_compile_job"
    target = TARGET if matches else {**TARGET, "generation": "c" * 32}
    result = {"success": True, "data": native_job(compile_id, "success")}
    if placement in FAILED_OBSERVATIONS:
        return {"status": "success", "result": result, **FAILED_OBSERVATIONS[placement]}
    if placement in {"handler", "initial"}:
        result["editor_target"] = target
        return {"status": "success", "result": result}
    outer = {"editor_target": target}
    return {
        "status": "success",
        "result": result,
        **({"data": outer} if placement == "outer_data" else outer),
    }


READ_CASES = [
    (placement, matches)
    for placement in ("handler", "outer", "outer_data", "initial")
    for matches in (False, True)
] + [(case, True) for case in FAILED_OBSERVATIONS]


@pytest.mark.parametrize("placement,matches", READ_CASES)
def test_cli_refresh_checks_the_generation_of_the_final_poll(refresh_cli, placement, matches):
    invoke_editor, requests, _ = refresh_cli

    def send(payload):
        if payload["type"] == "get_editor_state":
            return httpx.Response(200, json=ready_state())
        reply = compile_reply(payload["type"], payload["params"], placement, matches)
        return httpx.Response(200, json=reply)

    result = invoke_editor(send, ["--compile"])
    assert result.exit_code == 0, result.output
    assert [request["type"] for request, _ in requests] == [
        "refresh_unity",
        "get_editor_state",
        "get_compile_job",
    ]
    data = json.loads(result.stdout)["data"]
    if placement in FAILED_OBSERVATIONS:
        assert data["compilation_observation_error"] == "observation_unavailable"
        assert data["compilation"]["state"] == "requested"
        assert data["compilation_goal_satisfied"] is False
        assert data["follow_up"]["action"] == "poll_same_job"
        assert data["compilation"]["compile_id"] == requests[0][0]["params"]["compile_id"]
        return
    assert data["compilation"]["outcome"] == ("success" if matches else "unknown")
    assert data.get("compilation_observation_error") == (None if matches else "unverified_job")
    assert data["compilation"]["compile_id"] == requests[0][0]["params"]["compile_id"]


@pytest.mark.asyncio
@pytest.mark.parametrize("transport", ["http", "stdio"])
@pytest.mark.parametrize("placement,matches", READ_CASES)
async def test_mcp_refresh_checks_the_generation_of_the_final_poll(
    monkeypatch, reply_connection, transport, placement, matches
):
    calls = []
    instance = TARGET["instance"]
    monkeypatch.setattr(
        refresh, "get_unity_instance_from_context", AsyncMock(return_value=instance)
    )
    monkeypatch.setattr(unity_transport, "_is_http_transport", lambda: transport == "http")

    async def send_http(selected, command, params, **kwargs):
        assert selected == instance
        calls.append((command, params["compile_id"]))
        return compile_reply(command, params, placement, matches)

    async def send_stdio(command, params, **kwargs):
        assert kwargs["instance_id"] == instance
        calls.append((command, params["compile_id"]))
        reply = compile_reply(command, params, placement, matches)
        conn, sock = reply_connection(json.dumps(reply).encode())
        conn.instance_id = instance
        result, _ = unity_connection._send_command_with_retry(
            command, params, max_retries=0, retry_on_reload=False
        )
        assert len(sock.sent) == 2
        return result

    monkeypatch.setattr(unity_transport.PluginHub, "send_command_for_instance", send_http)
    monkeypatch.setattr(unity_connection, "async_send_command_with_retry", send_stdio)
    monkeypatch.setattr("services.tools.get_compile_job.async_send_command_with_retry", send_stdio)
    result = await refresh.refresh_unity(None, compile="request")
    data = result.data
    assert result.success
    assert calls == [("refresh_unity", calls[0][1]), ("get_compile_job", calls[0][1])]
    if placement in FAILED_OBSERVATIONS:
        assert data["compilation_observation_error"] in (
            "observation_unavailable",
            "observation_rejected",
        )
        assert data["compilation"]["state"] == "requested"
        assert data["compilation_goal_satisfied"] is False
        assert data["follow_up"]["action"] == "poll_same_job"
        assert data["compilation"]["compile_id"] == calls[0][1]
        return
    assert data["compilation"]["outcome"] == ("success" if matches else "unknown")
    assert data.get("compilation_observation_error") == (
        None if matches else "observation_unavailable"
    )
    assert data["compilation"]["compile_id"] == calls[0][1]

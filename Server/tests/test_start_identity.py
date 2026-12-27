"""A success that denies starting tests is never a usable job acknowledgement."""

import ast
from collections import Counter
import json
from pathlib import Path
from unittest.mock import AsyncMock

import httpx
import pytest
from click.testing import CliRunner

from cli.main import cli
from cli.utils import connection
from models.models import MCPResponse
from models.source_freshness import parse_freshness
from services import job_completion, source_freshness
from services.test_selectors import project_test_start
from services.tools import run_tests as starts
from tests.test_source_freshness_contracts import current
from tests.test_stdio_json_codec import reply_connection  # noqa: F401
from transport.command_resume import completed_delivery_error

REFUSALS = [
    {"test_job_created": False},
    {"dispatch": "not_dispatched"},
    {"reason": "command_not_dispatched"},
]
FOREIGN = "f" * 32
TRANSPORT_CONFLICTS = [
    {"status": "error"},
    {"error": "rejected"},
    {"success": False},
    {"_mcp_status": "pending"},
    {"isError": True},
    {"dispatch": "unknown"},
    {"data": {"dispatch": "unknown"}},
    {"retry_safe": False},
    {"execution_receipt": {"status": "not_dispatched"}},
    {"data": {"execution_receipt": {"status": "not_dispatched"}}},
    {"data": {"execution": "unknown"}},
    {"data": completed_delivery_error("run_tests", "result_payload_limit")["data"]},
]
ENVELOPE_CONFLICTS = [
    *TRANSPORT_CONFLICTS,
    {"data": {"started": False}},
    {"data": {"native_control": {"job_id": FOREIGN, "released": True}}},
    {"execution": "not_started"},
    *({"data": marker} for marker in REFUSALS),
]
START_CASES = [
    *((actual, marker) for actual in ("matching", "foreign", "missing") for marker in REFUSALS),
    *(("outer", marker) for marker in ENVELOPE_CONFLICTS),
    *(("inner", marker) for marker in ENVELOPE_CONFLICTS),
    ("flat", {"dispatch": "unknown"}),
    ("matching", {"dispatch": "unknown"}),
    *(("recovery", key) for key in ("job_id", "next_read", "unity_instance", "all")),
]


def acknowledgement(requested, actual, marker):
    if actual == "recovery":
        data = {
            "job_id": requested,
            "next_read": {"tool": "get_test_job", "job_id": requested},
            "ownership": "requested",
        }
        for key in ("job_id", "next_read", "unity_instance"):
            if marker in (key, "all"):
                data[key] = (
                    {"tool": "get_test_job", "job_id": FOREIGN} if key == "next_read" else FOREIGN
                )
        return {"success": False, "error": "test_start_not_confirmed", "data": data}
    if actual in ("outer", "inner", "flat"):
        nested = {"success": True, "data": {"job_id": requested, "status": "running"}}
        if actual == "outer":
            return {"status": "success", "result": nested, **marker}
        if "data" in marker:
            nested["data"].update(marker["data"])
        else:
            nested.update(marker)
        if actual == "flat":
            return nested
        return {"status": "success", "success": True, "result": nested}
    data = {"status": "running", **marker}
    if actual != "missing":
        data["job_id"] = requested if actual == "matching" else FOREIGN
    return {"success": True, "data": data}


def assert_recovery(reply, requested):
    assert reply["success"] is False
    assert reply["error"] == "test_start_not_confirmed"
    data = reply["data"]
    assert data["job_id"] == data["next_read"]["job_id"] == requested
    assert FOREIGN not in str(reply)
    assert not {"dispatch", "reason", "test_job_created"}.intersection(data)


@pytest.mark.parametrize("marker", REFUSALS)
def test_refusal_preserved_only_on_failure(marker):
    refusal = {"success": False, "error": "busy", "data": marker}
    assert project_test_start(refusal, "A") is refusal
    legacy = project_test_start(acknowledgement(None, "foreign", marker), None)
    assert legacy["success"] is False and legacy["data"] == {"ownership": "unavailable"}


@pytest.mark.parametrize("wrapped", [False, True])
@pytest.mark.parametrize("in_data", [False, True])
@pytest.mark.parametrize(
    "marker",
    [{"test_job_created": True}, {"outcome": "unknown"}, {"job_id": "A"}, {"job_id": FOREIGN}],
)
def test_contradictory_legacy_refusal_keeps_only_the_submitted_address(wrapped, in_data, marker):
    handler = {"success": False, "error": "unsupported_native_test_control"}
    handler.update({"data": marker} if in_data else marker)
    reply = {"status": "success", "result": handler} if wrapped else handler
    for _ in range(2):
        reply = project_test_start(reply, "A", "Editor")
        assert_recovery(reply, "A")
        assert reply["data"]["unity_instance"] == "Editor"


@pytest.mark.parametrize("outer", [{}, *TRANSPORT_CONFLICTS, {"success": True}])
def test_stdio_busy_requires_clean_dispatch_before_retry(reply_connection, outer):
    busy = {"success": False, "error": "tests_running", "data": {"test_job_created": False}}
    reply = {"status": "success", "result": busy, **outer}
    conn, sock = reply_connection(json.dumps(reply).encode())
    result = conn.send_command("run_tests", {"mode": {"job_id": "A"}}, max_attempts=0)
    assert len(sock.sent) == 2
    for _ in range(2):
        result = project_test_start(result, "A", "Editor")
        if outer:
            assert_recovery(result, "A")
            assert result["data"]["unity_instance"] == "Editor"
        else:
            assert result == busy


@pytest.mark.asyncio
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("route", ["http", "stdio"])
@pytest.mark.parametrize("layer", ["row", "outer", "outer_data", "handler", "handler_data", "flat"])
async def test_unknown_member_dispatch_survives_batch_replay(
    monkeypatch, reply_connection, operation, route, layer
):
    from tests.test_batch_settlement import batch, check_wrapped_decision, send_mcp_batch, start

    commands = [start("A")]
    raw = batch(commands, {"job_id": "A", "status": "running"})
    row = raw["data"]["results"][0]
    handler = row["result"]
    if layer == "row":
        row["dispatch"] = "unknown"
    elif layer == "flat":
        handler["dispatch"] = "unknown"
    else:
        row["result"] = {"status": "success", "result": handler}
        target = row["result"] if layer.startswith("outer") else handler
        if layer.endswith("_data"):
            target = target.setdefault("data", {})
        target["dispatch"] = "unknown"
    reply = {"status": "success", "result": raw}
    result = await send_mcp_batch(
        monkeypatch, reply_connection, operation, route, "Editor", commands, reply
    )
    check_wrapped_decision(result, commands, {"dispatch": "unknown"}, "Editor")


@pytest.mark.asyncio
@pytest.mark.parametrize("actual,marker", START_CASES)
async def test_mcp_never_waits_on_contradictory_start(monkeypatch, marker, actual):
    source = parse_freshness({**current(), "test_job_identity": True})
    monkeypatch.setattr(source_freshness, "ensure_source_freshness", AsyncMock(return_value=source))
    monkeypatch.setattr(starts, "preflight", AsyncMock(return_value=None))
    monkeypatch.setattr(starts, "get_unity_instance_from_context", AsyncMock(return_value="Editor"))
    monkeypatch.setattr(job_completion, "prepare_wait", AsyncMock(return_value=None))
    wait = AsyncMock()
    monkeypatch.setattr(job_completion, "complete_job", wait)
    requested = []

    async def dispatch(_, instance, command, params, **options):
        assert command == "run_tests"
        requested.append(params["mode"]["job_id"])
        return acknowledgement(requested[-1], actual, marker)

    monkeypatch.setattr(starts.unity_transport, "send_with_unity_instance", dispatch)
    reply = await starts.run_tests(object(), wait_timeout=5)
    wait.assert_not_awaited()
    assert len(requested) == 1
    assert_recovery(reply.model_dump(), requested[0])
    assert reply.data["unity_instance"] == "Editor"


@pytest.mark.asyncio
async def test_typed_busy_refusal_never_waits_on_the_occupied_job(monkeypatch):
    source = parse_freshness({**current(), "test_job_identity": True})
    monkeypatch.setattr(source_freshness, "ensure_source_freshness", AsyncMock(return_value=source))
    monkeypatch.setattr(starts, "preflight", AsyncMock(return_value=None))
    monkeypatch.setattr(starts, "get_unity_instance_from_context", AsyncMock(return_value="Editor"))
    monkeypatch.setattr(job_completion, "prepare_wait", AsyncMock(return_value=None))
    wait = AsyncMock()
    monkeypatch.setattr(job_completion, "complete_job", wait)
    refusal = MCPResponse(
        success=False, error="tests_running", data={"job_id": FOREIGN, "test_job_created": False}
    )
    monkeypatch.setattr(
        starts.unity_transport, "send_with_unity_instance", AsyncMock(return_value=refusal)
    )
    reply = await starts.run_tests(object(), wait_timeout=5)
    wait.assert_not_awaited()
    assert reply.model_dump() == refusal.model_dump()


@pytest.mark.parametrize("actual,marker", START_CASES)
def test_cli_never_polls_contradictory_start(monkeypatch, marker, actual):
    commands = []
    requested = []

    def respond(request):
        body = json.loads(request.content)
        commands.append(body["type"])
        if body["type"] == "get_compile_job":
            reply = {"success": True, "source_freshness": {**current(), "test_job_identity": True}}
        elif body["type"] == "run_tests":
            requested.append(body["params"]["mode"]["job_id"])
            reply = acknowledgement(requested[-1], actual, marker)
        else:
            reply = {"success": False, "error": "unexpected poll"}
        return httpx.Response(200, json=reply)

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    args = ["--format", "json", "--no-project-context", "--instance", "a" * 16]
    result = CliRunner().invoke(cli, [*args, "editor", "tests", "--wait", "5"])
    assert commands == ["get_compile_job", "run_tests"], result.output
    assert result.exit_code == 1, result.output
    assert_recovery(json.loads(result.output), requested[0])
    assert json.loads(result.output)["data"]["unity_instance"] == "a" * 16


@pytest.mark.parametrize("marker", ["job_id", "next_read", "unity_instance", "all"])
@pytest.mark.parametrize("wrapped", [True, False])
def test_reprojected_recovery_owns_all_addresses(marker, wrapped):
    bad = acknowledgement("A", "recovery", marker)
    bad["data"].update(
        jobId=FOREIGN,
        next_call={"job_id": FOREIGN},
        follow_up=FOREIGN,
        completion={"job_id": FOREIGN},
    )
    reply = {"status": "success", "result": bad} if wrapped else bad
    first = project_test_start(reply, "A", "Editor")
    assert_recovery(first, "A")
    assert first["data"]["unity_instance"] == "Editor"
    assert project_test_start(first, "A", "Editor") == first


@pytest.mark.parametrize("explicit", [True, False])
@pytest.mark.parametrize("inner_flag", [True, False])
def test_clean_start_keeps_application_fields_and_server_issued_id(explicit, inner_flag):
    data = {"job_id": "server", "status": "running", "isError": True, "error": "application"}
    inner = {"data": data, **({"success": True} if inner_flag else {})}
    reply = {"status": "success", "result": inner, **({"success": True} if explicit else {})}
    assert project_test_start(reply, None) == {"success": True, "data": data}


@pytest.mark.parametrize("marker", ENVELOPE_CONFLICTS)
def test_stdio_checks_full_test_reply_before_unwrap(reply_connection, marker):
    reply = acknowledgement("A", "outer", marker)
    conn, sock = reply_connection(json.dumps(reply).encode())
    result = conn.send_command("run_tests", {"mode": {"job_id": "A"}}, max_attempts=0)
    assert_recovery(project_test_start(result, "A"), "A")
    assert len(sock.sent) == 2  # Frame length and one body.


@pytest.mark.asyncio
@pytest.mark.parametrize("marker", ENVELOPE_CONFLICTS)
async def test_http_transport_checks_both_layers_before_unwrap(monkeypatch, marker):
    from transport import unity_transport as transport

    send = AsyncMock(return_value=acknowledgement("A", "outer", marker))
    monkeypatch.setattr(transport.config, "http_remote_hosted", False)
    monkeypatch.setattr(transport, "_is_http_transport", lambda: True)
    monkeypatch.setattr(transport.PluginHub, "send_command_for_instance", send)
    result = await transport.send_with_unity_instance(
        send, "Editor", "run_tests", {"mode": {"job_id": "A"}}
    )
    assert_recovery(project_test_start(result, "A"), "A")
    send.assert_awaited_once()


@pytest.mark.parametrize("conflict", [None, "next_read", "unity_instance"])
def test_unbound_start_recovery_requires_consistent_server_addresses(conflict):
    data = {
        "job_id": "server",
        "ownership": "requested",
        "next_read": {"tool": "get_test_job", "job_id": "server"},
        "unity_instance": "Editor",
    }
    if conflict == "next_read":
        data["next_read"]["job_id"] = FOREIGN
    elif conflict:
        data[conflict] = FOREIGN
    reply = {"success": False, "error": "test_start_not_confirmed", "data": data}
    checked = project_test_start(reply, None, "Editor")
    if conflict:
        assert checked["data"] == {"ownership": "unavailable", "unity_instance": "Editor"}
    else:
        assert checked == reply


@pytest.mark.parametrize(
    "target,reported,accepted",
    [
        ("b" * 16, "b" * 16, True),
        ("Fixture@" + "b" * 16, "b" * 16, True),
        ("b" * 16, "Fixture@" + "B" * 16, True),
        ("Fixture@" + "b" * 16, "c" * 16, False),
        ("Fixture@" + "b" * 16, "b" * 8, False),
    ],
)
def test_raw_cli_recovery_binds_server_id_to_full_project_hash(
    monkeypatch, target, reported, accepted
):
    from services.test_selectors import test_start_recovery

    commands = []

    def respond(request):
        body = json.loads(request.content)
        commands.append(body["type"])
        if body["type"] == "get_compile_job":
            return httpx.Response(200, json={"success": True, "data": {}})
        assert body["params"]["mode"] == "EditMode"
        return httpx.Response(200, json=test_start_recovery("e" * 32, reported))

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    params = {"source_token": "a" * 64, "mode": "EditMode"}
    args = ["--format", "json", "--no-project-context", "--instance", target]
    result = CliRunner().invoke(cli, [*args, "raw", "run_tests", json.dumps(params)])
    assert result.exit_code == 1, result.output
    assert commands == ["get_compile_job", "run_tests"]
    data = json.loads(result.stdout)["data"]
    assert data == test_start_recovery("e" * 32 if accepted else None, target)["data"]


def test_start_projection_callers_bind_the_target_or_own_a_separate_child_record():
    # Review first-time consumers before letting them publish an actionable address.
    src = Path(__file__).resolve().parents[1] / "src"
    calls = Counter()
    for path in src.rglob("*.py"):
        source = path.read_text(encoding="utf-8")
        if "project_test_start" not in source:
            continue
        for node in ast.walk(ast.parse(source)):
            if not isinstance(node, ast.Call):
                continue
            name = getattr(node.func, "id", None) or getattr(node.func, "attr", None)
            if name == "project_test_start":
                calls[path.relative_to(src).as_posix(), len(node.args)] += 1
    assert calls == {
        ("cli/utils/connection.py", 3): 1,
        ("services/batch_member_checks.py", 3): 4,
        ("services/tools/run_tests.py", 3): 1,
        ("services/verification/runner.py", 2): 1,  # The report owns its captured target.
        ("transport/http_routes.py", 3): 1,
        ("transport/execution_receipts.py", 3): 1,
    }

"""Keep a settled invocation separate from its retained evidence."""

from copy import deepcopy
from importlib import import_module
import json
from unittest.mock import AsyncMock

import httpx
import pytest

from cli.utils import connection
from cli.utils.config import CLIConfig
from models.unity_response import JOB_COMMANDS
from services.batch_member_checks import check_batch_members, check_raw_batch, requested_test_job_id
from tests.test_cli_batch_file_contracts import batch_transport  # noqa: F401
from tests.test_cli_execution_receipts import execute_args, receipt_peer  # noqa: F401
from tests.test_start_identity import REFUSALS, TRANSPORT_CONFLICTS, assert_recovery
from tests.test_stdio_json_codec import reply_connection  # noqa: F401


def start(identity):
    mode = {"name": "EditMode", "job_id": identity, "job_session": "owned"}
    return {"tool": "run_tests", "params": {"mode": mode}}


@pytest.mark.parametrize("reverse", [False, True])
def test_lost_batch_can_recover_only_unambiguous_submitted_test_ids(reverse):
    identity = "d" * 32
    request = start(identity)
    mode = request["params"]["mode"]
    other = {**mode, "job_id": "e" * 32}
    for params, expected in (
        ({"mode___": mode}, identity),
        ({"mode_": mode, "mode": dict(mode)}, identity),
        ({"mode_": other, "mode": mode}, None),
        ({"mode": mode, "clear_stuck": " True "}, None),
        ({"mode": mode, "clear_stuck": False}, identity),
        ({"mode": {**mode, "job_id": "x" * 32}}, None),
        ({"mode": {**mode, "job_id": None}}, None),
        ({"mode": {**mode, "job_session": " "}}, None),
        ({"mode": {"job_id": identity}}, None),
        ({"mode": "EditMode"}, None),
    ):
        if reverse:
            params = dict(reversed(params.items()))
        assert requested_test_job_id({**request, "params": params}) == expected
        assert requested_test_job_id({"tool": "other", "params": params}) is None


def batch(commands, *bodies, omitted=False):
    results = []
    outcomes = []
    for index, command in enumerate(commands):
        tool = command["tool"]
        attempted = index < len(bodies)
        limited = omitted and index >= len(bodies) - 1
        outcomes.append(
            {
                "index": index,
                "tool": tool,
                "state": "succeeded" if attempted else "not_run",
                "reason": "result_limit" if limited else "ok",
            }
        )
        if attempted:
            row = {"tool": tool, "callSucceeded": True}
            if limited:
                row.update(resultOmitted=True, reason="result_limit")
            else:
                row["result"] = {"success": True, "data": bodies[index]}
            results.append(row)
    data = {
        "results": results,
        "outcomes": outcomes,
        "callSuccessCount": len(results),
        "callFailureCount": 0,
        "requestedCount": len(commands),
        "attemptedCount": len(results),
        "notRunCount": len(commands) - len(results),
        "executionStatus": "partial" if len(commands) > len(results) else "completed",
    }
    reply = {"success": not omitted, "data": data}
    if omitted:
        reply.update(code="batch_result_limit", error="batch_result_limit")
    return reply


def unaddressed_batch(case, target):
    """Legacy rows can be absent. Native compilation IDs can be absent from the request."""
    from services.tools.get_compile_job import unknown_compile_job
    from tests.test_compile_job_contracts import native_job

    if case in {"implicit", "implicit_clean"}:
        data = {"callSuccessCount": 2, "callFailureCount": 0, "results": []}
        return [start("A"), start("B")], {
            "status": "success",
            **({"isError": True} if case == "implicit" else {}),
            "result": {"data": data},
        }
    commands = [{"tool": "refresh_unity", "params": {"compile": "request"}}]
    job = native_job("a" * 32, "success")
    if case == "requested":
        job = unknown_compile_job(job["compile_id"], "")
        job.update(state="requested", session_id="b" * 32, requested_at_unix_ms=1)
    detail = {
        "editor_target": {"instance": "Fixture@" + target, "generation": "3" * 32},
        "compile_requested": True,
        "compilation": job,
    }
    return commands, batch(commands, detail)


def assert_batch_addresses(reply, commands, case, target):
    for _ in range(2):
        assert reply["success"] is (not case.startswith("implicit"))
        data = reply["data"]
        if case.startswith("implicit"):
            assert (data["callSuccessCount"], data["callFailureCount"]) == (0, 2)
            assert "attemptedCount" not in data
            for index, requested in enumerate(("A", "B")):
                result = data["results"][index]["result"]
                assert_recovery(result, requested)
                assert result["data"]["unity_instance"] == target
        else:
            detail = data["results"][0]["result"]["data"]
            assert detail["compilation"]["compile_id"] == "a" * 32
            assert detail["compilation_goal_satisfied"] is (case == "success")
            assert detail["source_revision_confirmed"] is False
            arguments = {"compile_id": "a" * 32, "unity_instance": target}
            if case == "success":
                arguments["observe_source"] = True
            assert detail["follow_up"]["next_call"] == {
                "tool": "get_compile_job",
                "arguments": arguments,
            }
        saved = deepcopy(reply)
        reply = check_raw_batch(reply, {"commands": commands}, target)
        assert reply == saved


def rejected_compile_batch(target, marker, location):
    commands, reply = unaddressed_batch("success", target)
    result = reply["data"]["results"][0]["result"]
    (result if location == "handler" else result["data"]).update(marker)
    return commands, reply


def assert_rejected_compile(reply, commands, target):
    data = reply["data"]
    row = data["results"][0]
    assert row["result"]["success"] is False
    assert "follow_up" not in row["result"]["data"]
    assert row["callSucceeded"] is False
    assert data["outcomes"][0]["state"] == "failed"
    assert reply["success"] is False
    assert (data["callSuccessCount"], data["callFailureCount"]) == (0, 1)
    saved = deepcopy(reply)
    assert check_raw_batch(reply, {"commands": commands}, target) == saved


REJECTED_COMPILES = [
    {"started": False},
    {"execution": "not_started"},
    {"dispatch": "unknown"},
    {"dispatch": "not_dispatched"},
]


@pytest.mark.parametrize("bad_index", [0, 1])
@pytest.mark.parametrize("wrapped", [False, True])
def test_compile_failure_changes_only_its_slot_on_partial_replay(bad_index, wrapped):
    target = "a" * 16
    commands, raw = unaddressed_batch("requested", target)
    commands.extend([deepcopy(commands[0]), {"tool": "read_console", "params": {}}])
    detail = raw["data"]["results"][0]["result"]["data"]
    reply = batch(commands, deepcopy(detail), deepcopy(detail))
    reply.update(success=False, error="batch stopped")
    data = reply["data"]
    row = data["results"][bad_index]
    row["result"]["data"]["started"] = False
    if wrapped:
        row["result"] = {"status": "success", "result": row["result"]}
    for _ in range(2):
        reply = check_raw_batch(reply, {"commands": commands}, target)
        assert reply["success"] is False
        assert (data["callSuccessCount"], data["callFailureCount"]) == (1, 1)
        assert data["attemptedCount"] == 2 and data["notRunCount"] == 1
        assert data["outcomes"][2]["state"] == "not_run"
        assert row["callSucceeded"] is row["result"]["success"] is False
        assert data["outcomes"][bad_index]["state"] == "failed"
        other = data["results"][1 - bad_index]
        assert other["callSucceeded"] is True
        read = other["result"]["data"]["follow_up"]["next_call"]
        assert read["arguments"] == {"compile_id": "a" * 32, "unity_instance": target}


def click_compile_batch(receipt_peer, operation, protected, commands, reply):
    from click.testing import CliRunner
    from cli.main import cli
    from tests.test_batch_target_preview import receipt
    from tests.test_cli_execution_receipts import PROJECT

    receipt_peer.missing_receipt = not protected
    receipt_peer.result_updates = reply
    params = {"commands": commands}
    if operation == "batch_apply_preview":
        params["preview"] = receipt(commands)["data"]["preview"]
    options = ["--no-project-context", "--instance", PROJECT, "--format", "json"]
    args = (
        execute_args(command=operation, params=json.dumps(params))
        if protected
        else [*options, "raw", operation, json.dumps(params)]
    )
    result = CliRunner().invoke(cli, args)
    assert [body["type"] for _, body in receipt_peer.requests] == (
        ["get_execution_receipt", operation] if protected else [operation]
    )
    return result


@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("protected", [False, True])
@pytest.mark.parametrize("location", ["handler", "data"])
@pytest.mark.parametrize("marker", REJECTED_COMPILES)
def test_click_batch_counts_final_compile_verdict(
    receipt_peer, operation, protected, location, marker
):
    from tests.test_cli_execution_receipts import PROJECT

    commands, reply = rejected_compile_batch(PROJECT, marker, location)
    result = click_compile_batch(receipt_peer, operation, protected, commands, reply)
    assert_rejected_compile(json.loads(result.stdout), commands, PROJECT)
    assert result.exit_code == 1, result.output


READ_CASES = [
    ("handler", {}),
    ("wrapper", {}),
    ("compiler_failed", {}),
    ("handler", {"isError": True}),
    ("handler", {"dispatch": "unknown"}),
    ("handler", {"_mcp_status": "pending"}),
    ("data", {"reason": "outcome_unknown"}),
    ("row", {"isError": True}),
    ("wrapper", {"status": "error"}),
    ("nested", {"dispatch": "not_dispatched"}),
]


def compile_read_batch(location, marker):
    from tests.test_compile_job_contracts import native_job

    requested = "a" * 32
    commands = [{"tool": "get_compile_job", "params": {"compile_id": requested}}]
    outcome = "failed" if location == "compiler_failed" else "success"
    raw = batch(commands, native_job(requested, outcome))
    row = raw["data"]["results"][0]
    handler = row["result"]
    if location in ("wrapper", "nested"):
        row["result"] = {"status": "success", "result": handler}
    layers = {"row": row, "data": handler["data"], "wrapper": row["result"]}
    layers.get(location, handler).update(marker)
    return commands, raw


def assert_compile_read(reply, original, commands, marker, target):
    if not marker:
        assert reply["data"] == original["data"]
    else:
        data = reply["data"]
        assert (data["callSuccessCount"], data["callFailureCount"]) == (0, 1)
        assert data["outcomes"][0]["state"] == "failed"
        row = data["results"][0]
        assert reply["success"] is row["callSucceeded"] is row["result"]["success"] is False
        assert "data" not in row["result"] and "result" not in row["result"]
    assert check_raw_batch(deepcopy(reply), {"commands": commands}, target) == reply


@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("protected", [False, True])
@pytest.mark.parametrize("location,marker", READ_CASES)
def test_click_batch_checks_compile_read_before_counting(
    receipt_peer, operation, protected, location, marker
):
    from tests.test_cli_execution_receipts import PROJECT

    commands, raw = compile_read_batch(location, marker)
    result = click_compile_batch(receipt_peer, operation, protected, commands, raw)
    assert result.exit_code == int(bool(marker)), result.output
    assert_compile_read(json.loads(result.stdout), raw, commands, marker, PROJECT)


@pytest.mark.asyncio
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("route", ["http", "stdio"])
@pytest.mark.parametrize("location,marker", READ_CASES)
async def test_mcp_batch_checks_compile_read_before_counting(
    monkeypatch, reply_connection, operation, route, location, marker
):
    target = "a" * 16
    commands, raw = compile_read_batch(location, marker)
    reply = await send_mcp_batch(
        monkeypatch,
        reply_connection,
        operation,
        route,
        target,
        commands,
        {"status": "success", "result": deepcopy(raw)},
    )
    assert_compile_read(reply, raw, commands, marker, target)


@pytest.mark.asyncio
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("route", ["http", "stdio"])
@pytest.mark.parametrize("location", ["handler", "data"])
@pytest.mark.parametrize("marker", REJECTED_COMPILES)
async def test_mcp_batch_counts_final_compile_verdict(
    monkeypatch, reply_connection, operation, route, location, marker
):
    target = "a" * 16
    commands, raw = rejected_compile_batch(target, marker, location)
    reply = await send_mcp_batch(
        monkeypatch,
        reply_connection,
        operation,
        route,
        target,
        commands,
        {"status": "success", "result": raw},
    )
    assert_rejected_compile(reply, commands, target)


@pytest.mark.asyncio
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("refused", [False, True])
async def test_mcp_compile_verdict_retained_before_duplicate_admission(
    tmp_path, monkeypatch, operation, refused
):
    from fastmcp.tools.base import ToolResult
    from models.response_limits import ResponseOwner, response_owner
    from services.execution_receipt_identity import ReceiptOptions
    from tests.test_execution_receipt_integration import PROJECT, options, request
    from transport.execution_receipts import ExecutionReceipts, META_KEY

    commands, raw = (
        rejected_compile_batch(PROJECT, {"execution": "not_started"}, "data")
        if refused
        else unaddressed_batch("requested", PROJECT)
    )
    params = {"commands": commands}
    if operation == "batch_apply_preview":
        params["preview"] = {"token": "fixture"}
    runtime = ExecutionReceipts(tmp_path / "receipts", private_root=True)
    await runtime.start()
    owner = ResponseOwner()
    token = response_owner.set(owner)
    preparation = dict(
        options=ReceiptOptions.parse(options(runtime)),
        surface="mcp-tool",
        name="batch_execute",
        arguments=params,
        semantic_context={},
        policy_params=params,
        request=request(),
    )
    calls = []

    async def run():
        calls.append(operation)
        result = await send_mcp_batch(
            monkeypatch,
            None,
            operation,
            "http",
            PROJECT,
            commands,
            {"status": "success", "result": raw},
        )
        return ToolResult(structured_content=result)

    prepared = []
    try:
        # Both selections miss the initial lookup. Only the first can execute.
        for _ in range(2):
            prepared.append(await runtime.prepare(**preparation))
        first = await prepared[0].execute(run)
        receipt = first.meta[META_KEY]["receipt_id"]
        stored = runtime.store._files.read_result(receipt)
        admitted = await prepared[1].execute(run)
        duplicate = await runtime.prepare(**preparation)
        assert calls == [operation]
        for result in (first, admitted, duplicate):
            if result is not first:
                assert result.meta[META_KEY]["replayed"] is True
            reply = result.structured_content
            if refused:
                assert_rejected_compile(reply, commands, PROJECT)
            else:
                assert_batch_addresses(reply, commands, "requested", PROJECT)
        assert runtime.store._files.read_result(receipt) == stored
    finally:
        for item in prepared:
            item.close()
        response_owner.reset(token)
        owner.release()
        runtime.close()


@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("selector", [None, "Fixture", "Fixture@" + "a" * 16])
@pytest.mark.parametrize("case", ["requested", "success"])
@pytest.mark.parametrize("proof", ["header", "legacy", "missing", "conflict"])
def test_batch_compile_follow_up_stays_on_accepting_editor(
    monkeypatch, operation, selector, case, proof
):
    from types import SimpleNamespace
    from click.testing import CliRunner
    from cli.main import cli
    from tests.test_batch_target_preview import receipt
    from transport.local_http_target import addresses_job, select_local_session

    target = "a" * 16
    commands, raw = unaddressed_batch(case, target)
    detail = raw["data"]["results"][0]["result"]["data"]
    if proof == "missing":
        del detail["editor_target"]
    elif proof == "conflict":
        raw["data"]["outcomes"][0]["editor_target"] = {
            **detail["editor_target"],
            "generation": "4" * 32,
        }
    headers = {"X-Unity-MCP-Accepting-Instance": target} if proof == "header" else {}
    sent = []

    def respond(request):
        sent.append(json.loads(request.content))
        return httpx.Response(200, json=raw, headers=headers)

    client_type = httpx.AsyncClient
    monkeypatch.setattr(
        connection.httpx,
        "AsyncClient",
        lambda **_: client_type(transport=httpx.MockTransport(respond)),
    )
    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.delenv("UNITY_MCP_INSTANCE", raising=False)
    params = {"commands": commands}
    if operation == "batch_apply_preview":
        params["preview"] = receipt(commands)["data"]["preview"]
    options = ["--no-project-context", "--format", "json"]
    if selector:
        options += ["--instance", selector]
    result = CliRunner().invoke(cli, [*options, "raw", operation, json.dumps(params)])
    assert result.exit_code == 0 and len(sent) == 1, result.output
    assert sent[0].get("unity_instance") == selector
    data = json.loads(result.stdout)["data"]["results"][0]["result"]["data"]
    if proof == "conflict" or proof == "missing" and selector in (None, "Fixture"):
        assert "next_call" not in data.get("follow_up", {})
        return
    assert data["compilation"]["compile_id"] == "a" * 32
    read = data["follow_up"]["next_call"]
    args = read["arguments"]
    assert args["compile_id"] == "a" * 32
    assert args.get("observe_source", False) is (case == "success")
    for digest in (target, "b" * 16, target):
        sessions = SimpleNamespace(
            sessions={"one": SimpleNamespace(project="Fixture", hash=digest)}
        )
        match, _ = select_local_session(
            sessions, args.get("unity_instance"), job_target=addresses_job(read["tool"], args)
        )
        assert match == ("one" if digest == target else None)


@pytest.mark.parametrize("case", ["implicit", "requested", "success"])
@pytest.mark.parametrize("route", ["inline", "batch_execute", "batch_apply_preview"])
def test_click_batch_addresses_survive_reprojection(batch_transport, route, case):
    from click.testing import CliRunner
    from tests.test_batch_target_preview import receipt

    target = "a" * 16
    cli, sent, response = batch_transport
    commands, raw = unaddressed_batch(case, target)
    response.clear()
    response.update(raw)
    if route == "inline":
        args = ["batch", route, json.dumps(commands)]
    else:
        params = {"commands": commands}
        if route == "batch_apply_preview":
            params["preview"] = receipt(commands)["data"]["preview"]
        args = ["raw", route, json.dumps(params)]
    options = ["--format", "json", "--no-project-context", "--instance", target]
    result = CliRunner().invoke(cli, [*options, *args])
    assert result.exit_code == int(case == "implicit"), result.output
    assert len(sent) == 1 and sent[0]["params"]["commands"] == commands
    assert_batch_addresses(json.loads(result.output), commands, case, target)


@pytest.mark.asyncio
@pytest.mark.parametrize("case", ["implicit", "implicit_clean", "requested", "success"])
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("route", ["http", "stdio"])
async def test_mcp_batch_addresses_survive_reprojection(
    monkeypatch, reply_connection, case, operation, route
):
    target = "a" * 16
    commands, raw = unaddressed_batch(case, target)
    if "status" not in raw:
        raw = {"status": "success", "result": raw}
    reply = await send_mcp_batch(
        monkeypatch, reply_connection, operation, route, target, commands, raw
    )
    assert_batch_addresses(reply, commands, case, target)


@pytest.mark.parametrize("wrapped", [False, True])
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("status", ["completed", "not_dispatched"])
@pytest.mark.parametrize("case", ["requested", "success", "test", "mixed"])
def test_receipt_dispatch_precedes_batch_addresses(receipt_peer, wrapped, operation, status, case):
    from click.testing import CliRunner
    from cli.main import cli

    target = "b" * 16
    commands, reply = unaddressed_batch(case, target)
    if case == "test":
        commands = [start("d" * 32)]
        reply = batch(commands, {"job_id": "d" * 32})
    if case == "mixed":
        commands.append({"tool": "read_console", "params": {}})
        reply = batch(commands, reply["data"]["results"][0]["result"]["data"], {})
        data = reply["data"]
        data["results"][1].update(callSucceeded=False, result={"success": False, "error": "busy"})
        data["outcomes"][1].update(state="failed", reason="handler_failed")
        data.update(callSuccessCount=1, callFailureCount=1)
    refused = status == "not_dispatched"
    if refused or case == "mixed":
        reply.update(success=False, error="failed")
    receipt_peer.wrapped = wrapped
    receipt_peer.result_updates = reply
    receipt_peer.receipt_updates = {"status": status}
    params = {"commands": commands}
    if operation == "batch_apply_preview":
        params["preview"] = {"token": "fixture"}
    result = CliRunner().invoke(cli, execute_args(command=operation, params=json.dumps(params)))
    assert result.exit_code == int(refused or case == "mixed"), result.output
    assert [body["type"] for _, body in receipt_peer.requests] == [
        "get_execution_receipt",
        operation,
    ]
    checked = json.loads(result.stdout)
    for _ in range(2):
        assert checked["execution_receipt"]["status"] == status
        data = checked["data"]
        if refused:
            assert checked["success"] is False and checked["error"] == "failed"
            assert data == {"dispatch": "not_dispatched"}
        elif case == "test":
            assert data["results"][0]["result"]["data"]["job_id"] == "d" * 32
        else:
            assert (data["callSuccessCount"], data["callFailureCount"]) == (1, int(case == "mixed"))
            member = data["results"][0]["result"]["data"]
            assert member["compilation_goal_satisfied"] is (case != "requested")
            assert member["follow_up"]["next_call"]["arguments"]["compile_id"] == "a" * 32
        checked = check_raw_batch(checked, params, target)


def failed_start_batch(commands, case):
    """An attempted start with stale totals and a successful neighbor."""
    reply = batch(commands, {"job_id": "B"}, {})
    reply.update(success=False, error="One or more commands failed.")
    data = reply["data"]
    row = data["results"][0]
    row["callSucceeded"] = False
    data["outcomes"][0].update(state="failed", reason="handler_failed")
    if case in ("exception", "null"):
        row["error"] = "lost"
        data["outcomes"][0]["reason"] = "handler_exception"
    if case == "exception":
        del row["result"]
    elif case == "null":
        row["result"] = None
    elif case == "projected":
        row["result"] = {
            "success": False,
            "error": "test_start_not_confirmed",
            "data": {
                "job_id": "B",
                "next_read": {"tool": "get_test_job", "job_id": "B"},
                "unity_instance": "other",
            },
        }
    else:
        assert case == "foreign"
    return reply


@pytest.mark.parametrize("case", ["exception", "null", "foreign"])
@pytest.mark.parametrize("shape", ["modern", "indexed", "legacy"])
def test_failed_start_recounts_only_the_attempted_prefix(case, shape):
    commands = [start("A"), start("B"), start("C")]
    reply = failed_start_batch(commands, case)
    data = reply["data"]
    data["results"][1]["result"]["data"] = {"job_id": "B"}
    data["outcomes"][2]["reason"] = "fail_fast"
    # A successful first invocation, then a failed one followed by the stopped tail.
    commands[:2] = reversed(commands[:2])
    for key in ("results", "outcomes"):
        data[key][:2] = reversed(data[key][:2])
    for index, outcome in enumerate(data["outcomes"]):
        outcome["index"] = index
    if shape != "modern":
        for key in ("attemptedCount", "notRunCount", "executionStatus"):
            del data[key]
    if shape == "legacy":
        del data["outcomes"]
    for _ in range(2):
        check_batch_members(reply, commands)
        assert_recovery(data["results"][1]["result"], "A")
        assert (data["callSuccessCount"], data["callFailureCount"]) == (1, 1)
        assert len(data["results"]) == 2
        if shape != "legacy":
            reason = "handler_failed" if case == "foreign" else "handler_exception"
            assert data["outcomes"][1]["reason"] == reason
            assert data["outcomes"][2]["state"] == "not_run"


@pytest.mark.parametrize("case", ["opposite", "not_run", "shifted", "tail", "gap", "wrong_tool"])
def test_conflicting_neighbor_cannot_supply_a_split(case):
    commands = [start("A"), {"tool": "read_console"}, {"tool": "read_console"}]
    reply = failed_start_batch(commands, "exception")
    data = reply["data"]
    if case == "shifted":
        data["outcomes"][1]["index"] = 2
    elif case == "wrong_tool":
        data["results"][1]["tool"] = "manage_scene"
    elif case in ("tail", "gap"):
        # A later row cannot stand in for a missing attempted slot.
        data["results"].insert(1, None)
        data["outcomes"][1]["state"] = "not_run"
        if case == "gap":
            del data["attemptedCount"]
            data["outcomes"][2]["state"] = "succeeded"
    else:
        data["outcomes"][1]["state"] = "failed" if case == "opposite" else "not_run"
    for _ in range(2):
        check_batch_members(reply, commands)
        assert_recovery(data["results"][0]["result"], "A")
        assert "callSuccessCount" not in data and "callFailureCount" not in data


@pytest.mark.parametrize("case", ["exception", "projected"])
@pytest.mark.parametrize("index_evidence", ["missing", "not_run"])
def test_attempted_prefix_rejects_an_unconfirmed_failed_start(case, index_evidence):
    commands = [start("A"), {"tool": "read_console"}]
    reply = failed_start_batch(commands, case)
    data = reply["data"]
    if index_evidence == "missing":
        data["outcomes"] = []
    else:
        data["outcomes"][0]["state"] = "not_run"
    for _ in range(2):
        check_batch_members(reply, commands)
        assert_recovery(data["results"][0]["result"], "A")
        # The generic neighbor also needs a matching outcome in indexed replies.
        confirmed_neighbor = index_evidence != "missing"
        assert data["results"][1]["callSucceeded"] is confirmed_neighbor
        assert (data["callSuccessCount"], data["callFailureCount"]) == (
            int(confirmed_neighbor),
            2 - int(confirmed_neighbor),
        )


@pytest.mark.parametrize("legacy", [False, True])
@pytest.mark.parametrize("case", ["cleanup", "validation"])
def test_non_start_exception_has_no_follow_up(legacy, case):
    commands = [start("A")]
    reply = batch(commands, {})
    reply.update(success=False, error="One or more commands failed.")
    data = reply["data"]
    data.update(callSuccessCount=0, callFailureCount=1)
    data["results"][0] = {"tool": "run_tests", "callSucceeded": False, "error": "lost"}
    if case == "cleanup":
        commands[0]["params"] = {"clear_stuck": True}
        data["outcomes"][0].update(state="failed", reason="handler_exception")
    else:
        reply["error"] = "One or more commands failed validation."
        data.update(attemptedCount=0, notRunCount=1, executionStatus="not_started")
        data["outcomes"][0].update(state="not_run", reason="invalid_batch")
    if legacy:
        for key in ("outcomes", "attemptedCount", "notRunCount", "executionStatus"):
            del data[key]
    expected = deepcopy(reply)
    check_batch_members(reply, commands)
    assert reply == expected


@pytest.mark.parametrize(
    "route", ["inline", "run", "apply", "batch_execute", "batch_apply_preview"]
)
def test_click_batch_reports_recovery_once(batch_transport, tmp_path, route):
    from click.testing import CliRunner
    from tests.test_batch_target_preview import receipt

    cli, sent, response = batch_transport
    commands = [start("A"), {"tool": "read_console", "params": {}}]
    response.update(failed_start_batch(commands, "exception"))
    if route in {"run", "apply"}:
        path = tmp_path / "commands.json"
        path.write_text(json.dumps(commands))
        args = ["batch", route, str(path)]
        if route == "apply":
            preview = tmp_path / "preview.json"
            preview.write_text(json.dumps(receipt(commands)))
            args.extend(["--preview", str(preview)])
    elif route == "inline":
        args = ["batch", route, json.dumps(commands)]
    else:
        params = {"commands": commands}
        if route == "batch_apply_preview":
            params["preview"] = receipt(commands)["data"]["preview"]
        args = ["raw", route, json.dumps(params)]
    options = ["--format", "json", "--no-project-context", "--instance", "a" * 16]
    result = CliRunner().invoke(cli, [*options, *args])
    assert len(sent) == 1 and sent[0]["params"]["commands"] == commands, result.output
    assert result.exit_code == 1, result.output
    data = json.loads(result.output)["data"]
    assert_recovery(data["results"][0]["result"], "A")
    assert data["results"][0]["result"]["data"]["unity_instance"] == "a" * 16
    assert (data["callSuccessCount"], data["callFailureCount"]) == (1, 1)


OUTER_CASES = [
    {},
    *TRANSPORT_CONFLICTS,
    {"data": {"dispatch": "not_dispatched"}},
    {"data": {"reason": "command_not_dispatched"}},
    {"data": {"reason": "outcome_unknown"}},
    "row_error",
]


def wrapped_batch(commands, marker):
    result = batch(commands, {"job_id": "A", "status": "running"})
    if marker == "row_error":
        result["data"]["results"][0]["error"] = "rejected"
        marker = {}
    return {"status": "success", "result": result, **marker}


@pytest.mark.parametrize(
    "error", ["Native operation is busy", "tests_running", "preexisting_compile"]
)
@pytest.mark.parametrize("compile_mode", ["Request", "None"])
def test_failed_refresh_retains_native_refusal_without_poll(error, compile_mode):
    params = {"compile": compile_mode}
    if compile_mode == "Request":
        params["compile_id"] = "a" * 32
    commands = [{"tool": "refresh_unity", "params": params}]
    reply = batch(commands, {})
    reply.update(success=False, error="One or more commands failed.")
    data = reply["data"]
    data.update(callSuccessCount=0, callFailureCount=1)
    data["outcomes"][0].update(state="failed", reason="handler_failed")
    refusal = (
        {"dispatch": "not_dispatched", "started": False}
        if error == "Native operation is busy"
        else {"reason": error}
    )
    data["results"][0].update(
        callSucceeded=False, result={"success": False, "error": error, "data": refusal}
    )
    expected = deepcopy(reply)
    for _ in range(2):
        assert check_batch_members(reply, commands, "Editor") == expected


@pytest.mark.parametrize(
    "case", ["matching", "tool", "command", "not_executed", "not_run", "failed", "outcome_target"]
)
@pytest.mark.parametrize("wrapped", [False, True])
def test_batch_compile_requires_aligned_successful_invocation(case, wrapped):
    from tests.test_refresh_compile_observation import EDITOR, INSTANCE, native_job

    requested = "a" * 32
    commands = [
        {"tool": "refresh_unity", "params": {"compile_id": requested, "compile": "request"}}
    ]
    reply = batch(
        commands,
        {
            "compilation": native_job(requested, "success"),
            "compilation_goal_satisfied": True,
            "source_revision_confirmed": True,
            "editor_target": EDITOR,
        },
    )
    row = reply["data"]["results"][0]
    if wrapped:
        row["result"] = {"status": "success", "result": row["result"]}
    if case == "tool":
        row["tool"] = "get_editor_state"
    elif case == "command":
        commands[0] = {"tool": "get_editor_state", "params": {}}
    elif case == "not_executed":
        row["notExecuted"] = True
    elif case == "outcome_target":
        reply["data"]["outcomes"][0]["editor_target"] = {**EDITOR, "generation": "7" * 32}
    elif case in ("not_run", "failed"):
        reply["data"]["outcomes"][0]["state"] = case
    for _ in range(2):
        reply = check_batch_members(reply, commands, INSTANCE)
        if case == "command":
            assert reply["success"] is row["callSucceeded"] is False
            assert row["tool"] == "get_editor_state"
            assert row["result"] == {"success": False, "error": "invalid_batch_member_result"}
            continue
        data = row["result"]["data"]
        assert data["compilation_goal_satisfied"] is (case == "matching")
        assert data["source_revision_confirmed"] is False
        assert "result" not in row["result"]
        if case != "matching":
            assert data.get("compilation", {}).get("outcome") != "success"
        if case not in ("matching", "outcome_target"):
            assert not row["callSucceeded"]
            assert reply["success"] is False


@pytest.mark.parametrize("wrapped", [False, True])
@pytest.mark.parametrize(
    "case",
    [
        "request",
        "alias",
        "adopted",
        "none",
        "missing",
        "invalid",
        "conflict",
        "null_id",
        "invalid_id",
        "invalid_native_id",
        "invalid_evidence",
        "not_requested",
        "skipped",
        "failed",
        "unaligned",
        "foreign",
        "uncertain",
        "not_attempted",
    ],
)
def test_implicit_compile_id_requires_a_confirmed_request(case, wrapped):
    target = "b" * 16
    commands, reply = unaddressed_batch("success", target)
    params = commands[0]["params"]
    row = reply["data"]["results"][0]
    result = row["result"]
    detail = result["data"]
    if case == "alias":
        params.clear()
        params["compile___"] = "Request"
    elif case == "adopted":
        detail.update(compile_requested=False, compilation_trigger="refresh", compile_started=True)
    elif case == "missing":
        params.clear()
    elif case in {"none", "invalid"}:
        params["compile"] = case
    elif case == "conflict":
        params["compile_"] = "none"
    elif case in {"null_id", "invalid_id"}:
        params["compile_id"] = None if case == "null_id" else "bad"
    elif case == "invalid_native_id":
        detail["compilation"]["compile_id"] = "bad"
    elif case == "invalid_evidence":
        detail["compilation"]["schema_version"] = "invalid"
    elif case == "not_requested":
        detail["compile_requested"] = False
    elif case == "skipped":
        row["notExecuted"] = True
    elif case == "failed":
        result.update(success=False, error="rejected")
    elif case == "unaligned":
        reply["data"]["outcomes"][0]["index"] = 1
    elif case == "foreign":
        detail["editor_target"]["instance"] = "Fixture@" + "f" * 16
    elif case == "uncertain":
        detail.update(reason="response_payload_limit", execution="unknown", retry_safe=False)
    elif case == "not_attempted":
        reply["data"]["attemptedCount"] = 0
    if wrapped:
        row["result"] = {"status": "success", "result": result}
    if case in {"request", "alias", "adopted"}:
        assert_batch_addresses(
            check_batch_members(reply, commands, target), commands, "success", target
        )
        return
    for _ in range(2):
        reply = check_batch_members(reply, commands, target)
        checked = row["result"]["data"]
        assert checked["compilation_goal_satisfied"] is False
        assert "compilation" not in checked and "follow_up" not in checked


def check_wrapped_decision(reply, commands, marker, target):
    for _ in range(2):
        assert reply["success"] is (not marker)
        data = reply["data"]
        if isinstance(marker, dict) and "execution_receipt" in marker:
            assert reply["execution_receipt"] == marker["execution_receipt"]
            assert data == {"dispatch": "not_dispatched"}
            saved = deepcopy(reply)
            reply = check_raw_batch(reply, {"commands": commands}, target)
            assert reply == saved
            continue
        row = data["results"][0]
        assert row["callSucceeded"] is (not marker)
        assert (data["callSuccessCount"], data["callFailureCount"]) == (
            (0, 1) if marker else (1, 0)
        )
        if marker:
            assert_recovery(row["result"], "A")
            assert row["result"]["data"]["unity_instance"] == target
            assert data["outcomes"][0]["state"] == "failed"
        else:
            assert row["result"]["data"]["job_id"] == "A"
        saved = deepcopy(reply)
        reply = check_raw_batch(reply, {"commands": commands}, target)
        assert reply == saved


@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("marker", OUTER_CASES)
def test_click_batch_checks_outer_transport(batch_transport, operation, marker):
    from click.testing import CliRunner
    from tests.test_batch_target_preview import receipt

    cli, sent, response = batch_transport
    commands = [start("A")]
    response.clear()
    response.update(wrapped_batch(commands, marker))
    params = {"commands": commands}
    if operation == "batch_apply_preview":
        params["preview"] = receipt(commands)["data"]["preview"]
    target = "a" * 16
    options = ["--format", "json", "--no-project-context", "--instance", target]
    result = CliRunner().invoke(cli, [*options, "raw", operation, json.dumps(params)])
    assert [call["type"] for call in sent] == [operation], result.output
    assert result.exit_code == int(bool(marker)), result.output
    check_wrapped_decision(json.loads(result.output), commands, marker, target)


@pytest.mark.asyncio
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("marker", OUTER_CASES)
@pytest.mark.parametrize("route", ["http", "stdio"])
async def test_mcp_batch_checks_outer_transport(
    monkeypatch, reply_connection, operation, marker, route
):
    commands = [start("A")]
    raw = wrapped_batch(commands, marker)
    result = await send_mcp_batch(
        monkeypatch, reply_connection, operation, route, "Editor", commands, raw
    )
    check_wrapped_decision(result, commands, marker, "Editor")


async def send_mcp_batch(monkeypatch, reply_connection, operation, route, target, commands, raw):
    from transport import unity_transport

    module = import_module("services.tools.batch_execute")
    monkeypatch.setattr(module, "get_unity_instance_from_context", AsyncMock(return_value=target))
    monkeypatch.setattr(module, "_get_max_commands_from_editor_state", AsyncMock(return_value=20))
    monkeypatch.setattr(unity_transport, "_is_http_transport", lambda: route == "http")
    if route == "stdio":
        conn, sock = reply_connection(json.dumps(raw).encode())

        async def dispatch(name, params, **kwargs):
            assert name == operation
            return conn.send_command(name, params, max_attempts=0)

        monkeypatch.setattr(module, "async_send_command_with_retry", dispatch)
    else:
        send = AsyncMock(return_value=raw)
        monkeypatch.setattr(unity_transport.config, "http_remote_hosted", False)
        monkeypatch.setattr(unity_transport.PluginHub, "send_command_for_instance", send)
    options = {"preview": {"token": "fixture"}} if operation == "batch_apply_preview" else {}
    result = await module.batch_execute(None, commands, **options)
    if route == "stdio":
        assert len(sock.sent) == 2
    else:
        assert send.await_count == 1 and send.await_args.args[1] == operation
    return result


@pytest.mark.parametrize("omission", ["settled", "malformed", "none"])
@pytest.mark.parametrize("layers", ["outer", "member", "handler", "all"])
def test_batch_transport_failure_dominates_only_the_affected_scope(omission, layers):
    commands = [start("A"), start("B")]
    if omission != "none":
        commands.append(start("C"))
    inner = batch(commands, {"job_id": "A"}, {"job_id": "B"}, omitted=omission != "none")
    if omission == "malformed":
        inner["data"]["results"][1]["reason"] = "invalid"
    row = inner["data"]["results"][0]
    if layers in ("handler", "all"):
        row["result"]["isError"] = True
    if layers in ("member", "all"):
        row["result"] = {"status": "error", "result": row["result"]}
    raw = {"status": "success", "result": inner}
    failed_transport = layers in ("outer", "all")
    if failed_transport:
        raw["_mcp_status"] = "pending"
    for _ in range(2):
        raw = check_raw_batch(raw, {"commands": commands}, "Editor")
        result = raw.get("result", raw)
        data = result["data"]
        assert result["success"] is False
        assert len(data["results"]) == 2
        if omission != "none":
            assert data["outcomes"][2]["state"] == "not_run"
        assert_recovery(data["results"][0]["result"], "A")
        second_failed = failed_transport or omission == "malformed"
        if second_failed:
            assert_recovery(data["results"][1]["result"], "B")
        assert (data["callSuccessCount"], data["callFailureCount"]) == (
            (0, 2) if second_failed else (1, 1)
        )


@pytest.mark.parametrize(
    "tool", sorted(JOB_COMMANDS | {"run_tests", "get_test_job", "cancel_test_job", "execute_code"})
)
def test_settled_omission_retains_counts_but_supplies_no_job_or_postcondition(tool):
    member = {"tool": tool, "params": {"action": "pause", "job_id": "A"}}
    commands = [{"tool": "execute_code"}, start("A") if tool == "run_tests" else member, start("B")]
    reply = batch(commands, {"text": "large"}, None, omitted=True)
    expected = deepcopy(reply)
    check_batch_members(reply, commands)
    assert reply == expected
    assert "result" not in reply["data"]["results"][1]


@pytest.mark.parametrize(
    "problem",
    [
        "code",
        "success",
        "name",
        "index",
        "boolean",
        "state",
        "reason",
        "tail",
        "extra_body",
        "row_reason",
        "marker",
        "early",
        "count",
        "missing",
        "not_executed",
        "not_started",
        "rollback",
    ],
)
def test_omission_requires_the_native_result_limit_contract(problem):
    commands = [start("A"), {"tool": "manage_editor", "params": {"action": "add_tag"}}, start("B")]
    reply = batch(commands, {"job_id": "A"}, None, omitted=True)
    data = reply["data"]
    item = data["results"][1]
    outcome = data["outcomes"][1]
    if problem == "code":
        reply["code"] = "other"
    elif problem == "success":
        reply["success"] = True
    elif problem == "name":
        outcome["tool"] = "run_tests"
    elif problem == "index":
        outcome["index"] = 0
    elif problem == "boolean":
        outcome["index"] = True
    elif problem == "state":
        outcome["state"] = "not_run"
    elif problem == "reason":
        outcome["reason"] = "ok"
    elif problem == "tail":
        data["outcomes"][2]["state"] = "succeeded"
    elif problem == "extra_body":
        item["result"] = {"success": True, "data": {"job_id": "forged"}}
    elif problem == "row_reason":
        item["reason"] = "other"
    elif problem == "marker":
        item["resultOmitted"] = 1
    elif problem == "early":
        data["results"][0]["resultOmitted"] = True
    elif problem == "count":
        data["callSuccessCount"] = 10
    elif problem == "missing":
        del data["outcomes"]
    elif problem == "not_executed":
        item["notExecuted"] = True
    elif problem == "not_started":
        data["executionStatus"] = "not_started"
    elif problem == "rollback":
        data["rollbackPerformed"] = True
    for _ in range(2):
        check_batch_members(reply, commands)
        assert item["callSucceeded"] is False
        assert "forged" not in str(item)
        if problem == "not_executed":
            assert data["attemptedCount"] == data["callSuccessCount"] + data["callFailureCount"]
            assert (data["callSuccessCount"], data["callFailureCount"]) == (1, 1)
            assert "notExecuted" not in item


@pytest.mark.parametrize("wrapped", [False, True])
@pytest.mark.parametrize("marker", [{}, *REFUSALS])
def test_repeated_start_names_bind_by_index_even_next_to_an_omission(wrapped, marker):
    commands = [start("A"), start("B"), start("C"), start("D")]
    reply = batch(
        commands, {"job_id": "A"}, {"job_id": "B" if marker else "A", **marker}, None, omitted=True
    )
    raw = {"status": "success", "result": reply} if wrapped else reply
    for _ in range(2):  # REST and the CLI both check the returned batch.
        assert check_raw_batch(raw, {"commands": commands}) is raw
        data = reply["data"]
        assert (data["callSuccessCount"], data["callFailureCount"]) == (2, 1)
        assert [row["state"] for row in data["outcomes"]] == [
            "succeeded",
            "failed",
            "succeeded",
            "not_run",
        ]
        assert_recovery(data["results"][1]["result"], "B")
        assert "result" not in data["results"][2]


@pytest.mark.parametrize(
    "problem",
    [
        "missing",
        "absent",
        "wrong_name",
        "wrong_row",
        "wrong_index",
        "null",
        "false_index",
        "wrong_state",
    ],
)
def test_missing_or_malformed_index_cannot_acknowledge_even_a_matching_job(problem):
    commands = [start("A")]
    reply = batch(commands, {"job_id": "A"})
    outcomes = reply["data"]["outcomes"]
    if problem == "missing":
        outcomes.clear()
    elif problem == "absent":
        del reply["data"]["outcomes"]
    elif problem == "wrong_row":
        reply["data"]["results"][0]["tool"] = "read_console"
    elif problem == "null":
        reply["data"]["outcomes"] = None
    elif problem == "wrong_name":
        outcomes[0]["tool"] = "get_test_job"
    elif problem == "wrong_index":
        outcomes[0]["index"] = 1
    elif problem == "wrong_state":
        outcomes[0]["state"] = "not_run"
    else:
        outcomes[0]["index"] = False
    check_batch_members(reply, commands)
    assert reply["success"] is False
    assert_recovery(reply["data"]["results"][0]["result"], "A")


@pytest.mark.parametrize("position", [0, 1, 2])
def test_native_truncated_names_do_not_turn_valid_omissions_into_failures(position):
    commands = [start("A"), {"tool": "manage_editor"}, start("C")]
    commands[position] = {"tool": "t" * 127 + "🚀" + "long"}
    reply = batch(commands, {"job_id": "A"}, None, omitted=True)
    data = reply["data"]
    data["outcomes"][position].update(tool="t" * 127, toolTruncated=True)
    if position == 1:
        data["results"][position].update(tool="t" * 127, toolTruncated=True)
    expected = deepcopy(reply)
    check_batch_members(reply, commands)
    assert reply == expected


def test_omitted_script_cannot_contribute_to_verification():
    import asyncio
    from services.verification.batch import complete_batch

    commands = [{"tool": "manage_script", "params": {"action": "update", "name": "Script"}}]
    reply = batch(commands, None, omitted=True)
    check_batch_members(reply, commands)
    result = asyncio.run(complete_batch(None, "Editor", reply, commands))
    assert result["data"]["callSuccessCount"] == 1
    assert result["data"]["batch_verification_selection"]["selected_commands"] == 0
    assert result["data"]["verification"]["status"] == "incomplete"


@pytest.mark.parametrize("actual", ["A", "B"])
def test_wrapped_start_results_are_bound_to_the_command(actual):
    commands = [start("A")]
    reply = batch(commands, {"job_id": actual})
    row = reply["data"]["results"][0]
    row["result"] = {"status": "success", "result": row["result"]}
    check_batch_members(reply, commands)
    assert row["callSucceeded"] is reply["success"] is (actual == "A")
    if actual != "A":
        assert_recovery(row["result"], "A")


@pytest.mark.parametrize(
    "field,value", [("tool", "execute_code"), ("callSucceeded", False), ("callSucceeded", 1)]
)
def test_conflicting_row_cannot_hide_a_foreign_success(field, value):
    commands = [start("A")]
    reply = batch(commands, {"job_id": "B"})
    data = reply["data"]
    row = data["results"][0]
    row[field] = value
    for _ in range(2):
        check_batch_members(reply, commands)
        assert reply["success"] is row["callSucceeded"] is False
        assert data["outcomes"][0]["state"] == "failed"
        assert (data["callSuccessCount"], data["callFailureCount"]) == (0, 1)
        assert_recovery(row["result"], "A")


@pytest.mark.parametrize("omitted", [False, True])
def test_actual_refusal_before_an_omission_or_blocker_is_not_recounted(omitted):
    commands = [start("A"), start("B"), start("C")]
    reply = batch(commands, {"job_id": "A"}, None, None, omitted=omitted)
    data = reply["data"]
    reply["success"] = False
    data["results"][1].update(
        callSucceeded=False, result={"success": False, "data": {"test_job_created": False}}
    )
    data["outcomes"][1].update(state="failed", reason="handler_failed")
    data.update(callSuccessCount=2, callFailureCount=1)
    if not omitted:
        data["results"][2].update(
            callSucceeded=False, notExecuted=True, result={"success": False, "error": "busy"}
        )
        data["outcomes"][2].update(state="not_run", reason="operation_busy")
        data.update(callSuccessCount=1, attemptedCount=2, notRunCount=1, executionStatus="partial")
    expected = deepcopy(reply)
    check_batch_members(reply, commands)
    assert reply == expected


def test_legacy_starts_and_cleanup_are_distinct_from_owned_starts():
    commands = [
        {"tool": "run_tests", "params": {"mode": "EditMode"}},
        {"tool": "run_tests", "params": {"clear_stuck": "True"}},
        start("A"),
    ]
    reply = batch(commands, {"job_id": "old"}, {"cleared": True}, {"job_id": "B"})
    data = reply["data"] = {"results": reply["data"]["results"]}
    check_batch_members(reply, commands)
    assert [item["callSucceeded"] for item in data["results"]] == [True, True, False]
    assert_recovery(data["results"][2]["result"], "A")


@pytest.mark.parametrize("omitted", [False, True])
@pytest.mark.parametrize("counts", [(0, 1), (20, 11)])
def test_already_failed_envelope_cannot_double_count_a_rejected_start(omitted, counts):
    commands = [start("A")]
    reply = batch(commands, {"job_id": "B"}, omitted=omitted)
    reply["success"] = False
    data = reply["data"]
    data["callSuccessCount"], data["callFailureCount"] = counts
    for _ in range(2):
        check_batch_members(reply, commands)
        assert (data["callSuccessCount"], data["callFailureCount"]) == (0, 1)
        assert data["results"][0]["callSucceeded"] is False


@pytest.mark.parametrize("legacy", [True, False])
def test_failed_start_without_native_refusal_keeps_requested_job(legacy):
    commands = [start("A")]
    reply = batch(commands, {})
    reply.update(success=False, error="One or more commands failed.")
    data = reply["data"]
    row = data["results"][0]
    row.update(
        callSucceeded=False, result={"success": False, "error": "Failed to start test job: lost"}
    )
    data["outcomes"][0].update(state="failed", reason="handler_failed")
    data.update(callSuccessCount=0, callFailureCount=1)
    if legacy:
        for key in (
            "outcomes",
            "executionStatus",
            "attemptedCount",
            "notRunCount",
            "requestedCount",
        ):
            del data[key]
    for _ in range(2):
        check_batch_members(reply, commands)
        assert_recovery(row["result"], "A")
        assert (data["callSuccessCount"], data["callFailureCount"]) == (0, 1)
        if not legacy:
            assert data["outcomes"][0]["reason"] == "handler_failed"


@pytest.mark.parametrize("marker", [{}, *REFUSALS])
@pytest.mark.parametrize("actual", ["A", "B"])
@pytest.mark.parametrize("wrapped", [False, True])
def test_failed_invocation_cannot_expose_an_inner_start_success(marker, actual, wrapped):
    commands = [start("A")]
    reply = batch(commands, {"job_id": actual, **marker})
    reply.update(success=False, error="One or more commands failed.")
    data = reply["data"]
    row = data["results"][0]
    row["callSucceeded"] = False
    if wrapped:
        row["result"] = {"status": "success", "result": row["result"]}
    data["outcomes"][0].update(state="failed", reason="handler_failed")
    data.update(callSuccessCount=0, callFailureCount=1)
    raw = {"status": "success", "result": reply} if wrapped else reply
    for _ in range(2):
        check_raw_batch(raw, {"commands": commands})
        assert_recovery(row["result"], "A")
        assert data["outcomes"][0]["reason"] == "handler_failed"
        assert (data["callSuccessCount"], data["callFailureCount"]) == (0, 1)


@pytest.mark.parametrize("marker", [False, True])
@pytest.mark.parametrize("evidence", ["indexed", "missing", "not_run", "legacy"])
def test_failed_start_with_invalid_omission_recovers_the_request(marker, evidence):
    commands = [start("A")]
    reply = batch(commands, {"job_id": "B"})
    reply["success"] = False
    data = reply["data"]
    data.update(callSuccessCount=0, callFailureCount=1)
    data["outcomes"][0].update(state="failed", reason="handler_failed")
    row = data["results"][0]
    row.update(callSucceeded=False, resultOmitted=marker)
    if evidence == "missing":
        data["outcomes"] = []
    if evidence == "not_run":
        data["outcomes"][0]["state"] = "not_run"
    if evidence == "legacy":
        for key in ("outcomes", "attemptedCount", "notRunCount", "executionStatus"):
            del data[key]
    for _ in range(2):
        check_batch_members(reply, commands)
        assert_recovery(row["result"], "A")
        assert (data["callSuccessCount"], data["callFailureCount"]) == (0, 1)


@pytest.mark.parametrize("attempted", [1, 2])
def test_attempted_prefix_and_fail_fast_tail_share_the_same_not_run_flag(attempted):
    commands = [{"tool": "read_console"}, start("A")]
    reply = batch(commands, {})
    reply["success"] = False
    data = reply["data"]
    data["results"][0].update(callSucceeded=False, result={"success": False})
    data["outcomes"][0].update(state="failed", reason="handler_failed")
    data["outcomes"][1]["reason"] = "fail_fast"
    data.update(
        attemptedCount=attempted,
        notRunCount=2 - attempted,
        executionStatus="completed" if attempted == 2 else "partial",
        callSuccessCount=attempted - 1,
        callFailureCount=1,
    )
    for _ in range(2):
        check_batch_members(reply, commands)
        assert len(data["results"]) == attempted
        assert (data["callSuccessCount"], data["callFailureCount"]) == (0, attempted)
        if attempted == 2:
            assert_recovery(data["results"][1]["result"], "A")
        else:
            assert data["outcomes"][1]["state"] == "not_run"


def test_missing_slot_without_indexed_evidence_cannot_supply_aggregate_counts():
    commands = [{"tool": "read_console"}, start("A")]
    reply = batch(commands, {}, {"job_id": "B"})
    data = reply["data"]
    data["outcomes"][0]["index"] = 1
    data["results"] = None
    for _ in range(2):
        check_batch_members(reply, commands)
        assert_recovery(data["results"][1]["result"], "A")
        assert "callSuccessCount" not in data and "callFailureCount" not in data


@pytest.mark.parametrize("results", [[], [None], None, "malformed"])
@pytest.mark.parametrize("legacy", [True, False])
def test_absent_attempted_start_never_counts_as_confirmed(results, legacy):
    commands = [start("A")]
    reply = batch(commands, {"job_id": "A"})
    data = reply["data"]
    if legacy:
        data = reply["data"] = {"callSuccessCount": 1, "callFailureCount": 0}
    data["results"] = deepcopy(results)
    for _ in range(2):
        check_raw_batch(reply, {"commands": commands})
        assert reply["success"] is False
        assert (data["callSuccessCount"], data["callFailureCount"]) == (0, 1)
        assert_recovery(data["results"][0]["result"], "A")
        if not legacy:
            assert data["outcomes"][0]["state"] == "failed"


@pytest.mark.parametrize("attempted", [True, False])
def test_only_the_attempted_prefix_can_lose_a_start_row(attempted):
    commands = [start("A"), start("B"), start("C")]
    reply = batch(commands, {"job_id": "A"}, {"job_id": "B"})
    data = reply["data"]
    reply.update(success=False, error="One or more commands failed.")
    data["results"].pop()
    data["results"][0].update(callSucceeded=False, result={"success": False, "error": "busy"})
    data["outcomes"][0].update(state="failed", reason="handler_failed")
    data["outcomes"][2]["reason"] = "fail_fast"
    data.update(callSuccessCount=int(attempted), callFailureCount=1)
    if not attempted:
        data["outcomes"][1].update(state="not_run", reason="fail_fast")
        data.update(attemptedCount=1, notRunCount=2)
    for _ in range(2):
        check_batch_members(reply, commands)
        assert len(data["results"]) == data["attemptedCount"]
        assert data["callSuccessCount"] == 0
        assert data["callFailureCount"] == data["attemptedCount"]
        if attempted:
            assert_recovery(data["results"][1]["result"], "B")
        assert data["outcomes"][2]["state"] == "not_run"


@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("protected", [False, True])
@pytest.mark.parametrize("addressed", [False, True])
@pytest.mark.parametrize("location", ["handler", "data"])
@pytest.mark.parametrize("marker", [{"reason": "outcome_unknown"}, {"dispatch": "unknown"}])
def test_batch_failed_refresh_first_read_retains_only_requested_address(
    receipt_peer, operation, protected, addressed, location, marker
):
    from tests.test_cli_execution_receipts import PROJECT

    requested = "a" * 32
    commands, reply = unaddressed_batch("success", PROJECT)
    if addressed:
        commands[0]["params"]["compile_id"] = requested
    reply.update(success=False, error="One or more commands failed.")
    data = reply["data"]
    data.update(callSuccessCount=0, callFailureCount=1)
    data["outcomes"][0].update(state="failed", reason="handler_failed")
    row = data["results"][0]
    row["callSucceeded"] = False
    handler = row["result"]
    handler.update(success=False, error="refresh_failed", data={})
    (handler if location == "handler" else handler["data"]).update(marker)
    result = click_compile_batch(receipt_peer, operation, protected, commands, reply)
    assert result.exit_code == 1, result.output
    checked = json.loads(result.stdout)
    detail = checked["data"]["results"][0]["result"]["data"]
    assert not detail["compilation_goal_satisfied"]
    if addressed:
        follow_up = detail["follow_up"]
        assert follow_up["action"] == "poll_same_job"
        assert follow_up["next_call"]["arguments"] == {
            "compile_id": requested,
            "unity_instance": PROJECT,
        }
    else:
        assert "compilation" not in detail and "follow_up" not in detail
    assert check_raw_batch(deepcopy(checked), {"commands": commands}, PROJECT) == checked


@pytest.mark.parametrize("native", [False, True])
def test_uncertain_failed_batch_compile_keeps_original_lookup(native):
    from services.tools.get_compile_job import unknown_compile_job

    requested = "a" * 32
    params = {"compile": "Request", "compile_id": requested}
    commands = [{"tool": "refresh_unity", "params": params}]
    reply = batch(commands, {})
    reply.update(success=False, error="One or more commands failed.")
    data = reply["data"]
    data.update(callSuccessCount=0, callFailureCount=1)
    data["outcomes"][0].update(state="failed", reason="handler_failed")
    detail = {"dispatch": "dispatched", "reason": "outcome_unknown", "outcome": "unknown"}
    if native:
        detail = {
            "compilation": unknown_compile_job(requested, "compilation_trigger_outcome_unknown")
        }
    row = data["results"][0]
    row.update(
        callSucceeded=False, result={"success": False, "error": "refresh_failed", "data": detail}
    )
    for _ in range(2):
        check_batch_members(reply, commands, "Editor")
        assert row["result"]["error"] == "refresh_failed"
        result = row["result"]["data"]
        assert not result["compilation_goal_satisfied"]
        assert result["follow_up"]["next_call"]["arguments"] == {
            "compile_id": requested,
            "unity_instance": "Editor",
        }


@pytest.mark.parametrize("marker", [{}, {"isError": True}])
@pytest.mark.parametrize("explicit", [True, False])
def test_missing_legacy_results_with_wrapped_success_keep_requested_ids(marker, explicit):
    commands = [start("A"), start("B")]
    data = {"callSuccessCount": 2, "callFailureCount": 0, "results": []}
    reply = {"status": "success", "result": {"success": True, "data": data}, **marker}
    if not explicit:
        del reply["result"]["success"]
    for _ in range(2):
        reply = check_raw_batch(reply, {"commands": commands}, "Editor")
        result = reply.get("result", reply)
        assert result["success"] is False
        assert (data["callSuccessCount"], data["callFailureCount"]) == (0, 2)
        assert_recovery(data["results"][0]["result"], "A")
        assert_recovery(data["results"][1]["result"], "B")


@pytest.mark.parametrize("attempts", [0, 1])
@pytest.mark.parametrize("outer", [{}, {"isError": True}])
def test_implicit_status_does_not_invent_attempts_for_validation_or_a_tail(attempts, outer):
    commands = [start("A"), start("B")]
    reply = batch(commands, *([{"job_id": "A"}] * attempts))
    del reply["success"]
    data = reply["data"]
    if not attempts:
        data.update(executionStatus="not_started", callFailureCount=1)
        data["results"].append({"tool": "run_tests", "callSucceeded": False, "error": "invalid"})
    reply = {"status": "success", "result": reply, **outer}
    for _ in range(2):
        reply = check_raw_batch(reply, {"commands": commands}, "Editor")
        assert len(data["results"]) == 1 and data["attemptedCount"] == attempts
        assert data["outcomes"][1]["state"] == "not_run"
        if not attempts:
            assert "result" not in data["results"][0]
            assert (data["callSuccessCount"], data["callFailureCount"]) == (0, 1)
        elif outer:
            assert_recovery(data["results"][0]["result"], "A")


@pytest.mark.parametrize("marker", [{"isError": True}, {"_mcp_status": "pending"}])
def test_implicit_handler_conflicts_keep_only_possible_start_addresses(marker):
    commands, raw = unaddressed_batch("implicit_clean", "a" * 16)
    raw["result"].update(marker)
    checked = check_batch_members(raw, commands, "Editor")
    assert_batch_addresses(checked, commands, "implicit", "Editor")


@pytest.mark.parametrize(
    "marker", [{"success": False}, {"error": "invalid"}, {"dispatch": "not_dispatched"}]
)
def test_implicit_handler_refusal_does_not_invent_start_addresses(marker):
    commands = [start("A")]
    handler = {"data": {"results": []}, **marker}
    reply = {"status": "success", "result": handler}
    for _ in range(2):
        reply = check_batch_members(reply, commands, "Editor")
        assert reply["success"] is False and reply["data"]["results"] == []


@pytest.mark.parametrize("wrapped", [False, True])
def test_sparse_validation_refusal_is_not_a_missing_start(wrapped):
    commands = [start("A"), start("B")]
    reply = batch(commands)
    reply.update(success=False, error="One or more commands failed validation.")
    data = reply["data"]
    for outcome in data["outcomes"]:
        outcome["reason"] = "invalid_batch"
    data.update(executionStatus="not_started", callFailureCount=1)
    data["results"].append({"tool": "run_tests", "callSucceeded": False, "error": "invalid"})
    expected = deepcopy(reply)
    if wrapped:
        reply = {"status": "success", "isError": True, "result": reply}
        expected["error"] = "batch_result_not_confirmed"
    for _ in range(2):
        reply = check_raw_batch(reply, {"commands": commands}, "Editor")
        assert reply == expected


@pytest.mark.asyncio
@pytest.mark.parametrize("key", ["mode_", "mode___"])
@pytest.mark.parametrize("actual", ["A", "B"])
async def test_cli_native_mode_alias_binds_the_original_identity(monkeypatch, key, actual):
    commands = [{"tool": "run_tests", "params": {key: start("A")["params"]["mode"]}}]

    def handler(request):
        assert json.loads(request.content)["params"]["commands"] == commands
        return httpx.Response(200, json=batch(commands, {"job_id": actual}))

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(handler)),
    )
    reply = await connection.send_command("batch_execute", {"commands": commands}, CLIConfig())
    assert reply["success"] is (actual == "A")
    if actual != "A":
        assert_recovery(reply["data"]["results"][0]["result"], "A")


@pytest.mark.asyncio
@pytest.mark.parametrize("preview", [False, True])
@pytest.mark.parametrize("route", ["mcp", "cli"])
@pytest.mark.parametrize(
    "case",
    [
        "limit",
        "false_marker",
        "forged_marker",
        "not_run",
        "missing_prefix",
        "missing_suffix",
        "exception",
        "null",
        "foreign",
        "projected",
        "wrapper",
    ],
)
async def test_public_batch_reconciles_success_once(monkeypatch, preview, route, case):
    commands = [start("A"), {"tool": "read_console", "params": {}}]
    if case == "limit":
        commands = [
            start("A"),
            {"tool": "manage_editor", "params": {"action": "pause"}},
            start("C"),
        ]
        reply = batch(commands, {"job_id": "B"}, None, omitted=True)
    elif case in ("exception", "null", "foreign", "projected"):
        reply = failed_start_batch(commands, case)
    elif case == "wrapper":
        reply = batch(commands, {"job_id": "A"}, {})
        row = reply["data"]["results"][0]
        row["result"] = {
            "status": "success",
            "success": True,
            "data": {"test_job_created": False},
            "result": row["result"],
        }
    else:
        if case == "missing_prefix":
            commands.reverse()
        reply = batch(commands, {"job_id": "B"}, {"job_id": "B"})
        if case.startswith("missing"):
            reply["data"]["results"] = None
        elif case == "not_run":
            reply["data"]["outcomes"][0]["state"] = "not_run"
            reply["data"]["results"][0] = None
        else:
            reply["data"]["results"][0]["resultOmitted"] = case == "forged_marker"
    operation = "batch_apply_preview" if preview else "batch_execute"
    options = {"preview": {"token": "fixture"}} if preview else {}
    if route == "mcp":
        module = import_module("services.tools.batch_execute")
        send = AsyncMock(return_value=reply)
        monkeypatch.setattr(
            module, "get_unity_instance_from_context", AsyncMock(return_value="Editor")
        )
        monkeypatch.setattr(
            module, "_get_max_commands_from_editor_state", AsyncMock(return_value=20)
        )
        monkeypatch.setattr(module, "send_with_unity_instance", send)
        result = await module.batch_execute(None, commands, **options)
        assert send.await_count == 1 and send.await_args.args[2] == operation
    else:
        sent = []

        def handler(request):
            sent.append(json.loads(request.content)["type"])
            return httpx.Response(200, json={"status": "success", "result": reply})

        monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
        monkeypatch.setattr(
            connection,
            "_http_client",
            lambda _: httpx.AsyncClient(transport=httpx.MockTransport(handler)),
        )
        result = await connection.send_command(
            operation, {"commands": commands, **options}, CLIConfig(unity_instance="Editor")
        )
        assert sent == [operation]
    for _ in range(2):
        data = result["data"]
        assert result["success"] is False
        assert data["attemptedCount"] == 2
        missing = case.startswith("missing")
        assert (data["callSuccessCount"], data["callFailureCount"]) == (
            (0, 2) if missing else (1, 1)
        )
        slot = 1 if case == "missing_prefix" else 0
        if missing:
            assert data["results"][1 - slot]["callSucceeded"] is False
            assert data["outcomes"][1 - slot]["state"] == "failed"
        assert_recovery(data["results"][slot]["result"], "A")
        assert data["results"][slot]["result"]["data"]["unity_instance"] == "Editor"
        assert data["outcomes"][slot]["state"] == "failed"
        if case == "limit":
            assert result["code"] == "batch_result_limit"
            assert (
                data["results"][1]["callSucceeded"] is True and "result" not in data["results"][1]
            )
            assert data["outcomes"][2]["state"] == "not_run"
        expected = deepcopy(result)
        check_raw_batch(result, {"commands": commands}, "Editor")
        assert result == expected


@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("protected", [False, True])
@pytest.mark.parametrize("conflict", [{"attemptedCount": 0}, {"executionStatus": "not_started"}])
@pytest.mark.parametrize("body", ["present", "null", "missing"])
def test_explicit_compile_id_does_not_prove_an_attempt(
    receipt_peer, operation, protected, conflict, body
):
    from tests.test_cli_execution_receipts import PROJECT

    commands, reply = unaddressed_batch("success", PROJECT)
    commands[0]["params"]["compile_id"] = "a" * 32
    reply["data"].update(conflict)
    row = reply["data"]["results"][0]
    if body == "null":
        row["result"] = None
    if body == "missing":
        row.pop("result")
    result = click_compile_batch(receipt_peer, operation, protected, commands, reply)
    assert result.exit_code == 1, result.output
    checked = json.loads(result.stdout)
    for _ in range(2):
        row = checked["data"]["results"][0]
        assert not checked["success"] and not row["callSucceeded"]
        assert not row["result"]["data"]["compilation_goal_satisfied"]
        assert "follow_up" not in row["result"]["data"]
        checked = check_raw_batch(json.loads(json.dumps(checked)), {"commands": commands}, PROJECT)


@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("wrapped", [False, True])
@pytest.mark.parametrize("state", ["failed", "succeeded"])
@pytest.mark.parametrize("dispatch", ["unknown", "not_dispatched"])
@pytest.mark.parametrize("row_flags", [{}, {"notExecuted": True}, {"dispatch": "not_dispatched"}])
def test_failed_refresh_recovery_uses_final_verdict(
    receipt_peer, operation, wrapped, state, dispatch, row_flags
):
    from tests.test_cli_execution_receipts import PROJECT

    commands, reply = unaddressed_batch("success", PROJECT)
    commands[0]["params"]["compile_id"] = "a" * 32
    reply.update(success=False, error="One or more commands failed.")
    data = reply["data"]
    data.update(callSuccessCount=0, callFailureCount=1)
    data["outcomes"][0].update(state=state, reason="handler_failed")
    handler = dict(success=False, error="refresh_failed", dispatch=dispatch, data={})
    data["results"][0].update(
        callSucceeded=False,
        result={"status": "success", "result": handler} if wrapped else handler,
        **row_flags,
    )
    result = click_compile_batch(receipt_peer, operation, False, commands, reply)
    assert result.exit_code == 1
    checked = json.loads(result.stdout)
    for _ in range(2):
        data = checked["data"]
        assert (data["callSuccessCount"], data["callFailureCount"]) == (0, 1)
        child = data["results"][0]["result"]
        assert not child["success"]
        if dispatch == "unknown" and not row_flags:
            assert child["error"] == "refresh_failed"
            assert child["data"]["follow_up"]["next_call"]["arguments"] == {
                "compile_id": "a" * 32,
                "unity_instance": PROJECT,
            }
        else:
            assert "follow_up" not in child["data"]
        checked = check_raw_batch(json.loads(json.dumps(checked)), {"commands": commands}, PROJECT)


@pytest.mark.parametrize("command", ["run_tests", "get_test_job", "cancel_test_job"])
@pytest.mark.parametrize("placement", ["row", "outer", "outer_data", "handler", "data", "control"])
@pytest.mark.parametrize(
    "marker",
    [
        {"dispatch": "unknown"},
        {"outcome": "unknown"},
        {"dispatch": "not_dispatched"},
        {"_mcp_status": "pending"},
    ],
)
def test_job_observation_requires_consistent_delivery_on_replay(command, placement, marker):
    from transport.execution_receipts import _checked_rest_replay
    from tests.test_cli_execution_receipts import PROJECT

    cleanup = command == "run_tests"
    params = {"clear_stuck": True} if cleanup else {"job_id": "a" * 32}
    data = {"cleared": True} if cleanup else {"job_id": "a" * 32, "status": "succeeded"}
    commands = [{"tool": command, "params": params}]
    raw = batch(commands, data)
    row = raw["data"]["results"][0]
    handler = row["result"]
    row["result"] = outer = {"status": "success", "result": handler}
    if placement != "control":
        {
            "row": row,
            "outer": outer,
            "outer_data": outer.setdefault("data", {}),
            "handler": handler,
            "data": data,
        }[placement].update(marker)
    valid = placement == "control" or (
        "_mcp_status" in marker and placement in ("outer_data", "data")
    )
    for _ in range(2):
        raw = _checked_rest_replay("batch_execute", {"commands": commands}, PROJECT, raw)
        detail = raw["data"]
        assert raw["success"] is valid
        assert detail["results"][0]["callSucceeded"] is valid
        assert (detail["callSuccessCount"], detail["callFailureCount"]) == (
            int(valid),
            int(not valid),
        )
        assert detail["outcomes"][0]["state"] == ("succeeded" if valid else "failed")
        if not valid:
            assert detail["results"][0]["result"]["success"] is False


@pytest.mark.parametrize(
    "tool",
    sorted(
        JOB_COMMANDS
        | {
            "run_tests",
            "get_test_job",
            "cancel_test_job",
            "get_compile_job",
            "refresh_unity",
            "capture_ui_snapshot",
        }
    ),
)
@pytest.mark.parametrize("legacy", [False, True])
def test_checked_members_require_attempted_result_on_replay(tool, legacy):
    from transport.execution_receipts import _checked_rest_replay
    from tests.test_cli_execution_receipts import PROJECT

    params = {"clear_stuck": True} if tool == "run_tests" else {"job_id": "a" * 32}
    commands = [{"tool": tool, "params": params}]
    raw = batch(commands, {"cleared": True})
    if legacy:
        raw["data"] = {"callSuccessCount": 1, "callFailureCount": 0, "results": []}
    else:
        raw["data"]["results"].clear()
    for check in (
        lambda r: check_raw_batch(r, {"commands": commands}),
        lambda r: _checked_rest_replay("batch_execute", {"commands": commands}, PROJECT, r),
    ):
        raw = check(json.loads(json.dumps(raw)))
        data = raw["data"]
        assert raw["success"] is False
        assert data["results"][0]["callSucceeded"] is False
        assert (data["callSuccessCount"], data["callFailureCount"]) == (0, 1)
        if not legacy:
            assert data["outcomes"][0]["state"] == "failed"

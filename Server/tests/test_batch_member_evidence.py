"""Bind the invocation and the public evidence to the requested member before replay."""

from copy import deepcopy
import json

import pytest
from click.testing import CliRunner

from cli.main import cli
from models.unity_response import JOB_COMMANDS
from services.batch_member_checks import check_raw_batch
from tests.test_batch_settlement import (
    batch,
    click_compile_batch,
    compile_read_batch,
    send_mcp_batch,
    start,
    unaddressed_batch,
)
from tests.test_cli_execution_receipts import PROJECT, receipt_peer  # noqa: F401
from tests.test_stdio_json_codec import reply_connection  # noqa: F401
from tests.test_ui_snapshot_control_state import snapshot_v2
from transport.execution_receipts import _checked_rest_replay


JOB_ACTIONS = {
    "manage_build": ("status", "job_id"),
    "manage_editor": ("get_play_mode_job", "job_id"),
    "manage_navigation": ("bake_status", "job_id"),
    "manage_packages": ("status", "job_id"),
    "manage_play_scenario": ("status", "job_id"),
    "manage_project_auditor": ("status", "audit_id"),
    "manage_recording": ("status", "job_id"),
    "manage_scenario_recording": ("status", "recording_id"),
}
MEMBERS = [
    *JOB_ACTIONS,
    "start",
    "cleanup",
    "get_test_job",
    "cancel_test_job",
    "get_compile_job",
    "refresh_unity",
    "capture_ui_snapshot",
]


def member(kind, target):
    assert JOB_ACTIONS.keys() == JOB_COMMANDS
    identity = "a" * 32
    if kind in JOB_ACTIONS:
        action, field = JOB_ACTIONS[kind]
        return {"tool": kind, "params": {"action": action, field: identity}}, {field: identity}
    if kind == "start":
        return start(identity), {"job_id": identity}
    if kind == "cleanup":
        return {"tool": "run_tests", "params": {"clear_stuck": True}}, {"cleared": True}
    if kind in ("get_test_job", "cancel_test_job"):
        return {"tool": kind, "params": {"job_id": identity}}, {
            "job_id": identity,
            "status": "succeeded",
        }
    if kind == "capture_ui_snapshot":
        return {"tool": kind, "params": {"framework": "ugui"}}, snapshot_v2()
    if kind == "refresh_unity":
        commands, raw = unaddressed_batch("success", target)
    else:
        assert kind == "get_compile_job"
        commands, raw = compile_read_batch("control", {})
    return commands[0], raw["data"]["results"][0]["result"]["data"]


def failed_refresh(modes):
    commands = [{"tool": "refresh_unity", "params": {"compile_id": "a" * 32, **modes}}]
    raw = batch(commands, {})
    raw.update(success=False, error="One or more commands failed.")
    data = raw["data"]
    data.update(callSuccessCount=0, callFailureCount=1)
    data["outcomes"][0].update(state="failed", reason="handler_failed")
    data["results"][0].update(
        callSucceeded=False,
        result={"success": False, "error": "refresh_failed", "dispatch": "unknown", "data": {}},
    )
    return commands, raw


def member_case(kind, case, target=PROJECT):
    if case in ("refresh_default", "refresh_request"):
        return failed_refresh({"compile": "request"} if case == "refresh_request" else {})
    command, detail = member(kind, target)
    commands = [command]
    if case == "short":
        commands.append(deepcopy(command))
    if case in ("omitted", "exception"):
        commands.append(start("stopped"))
    bodies = [detail, deepcopy(detail)] if case == "short" else [detail]
    raw = batch(commands, *bodies, omitted=case == "omitted")
    data = raw["data"]
    row = data["results"][0]
    if case == "short":
        data.update(attemptedCount=1, executionStatus="partial", notRunCount=1)
    elif case == "empty":
        row.clear()
    elif case == "absent":
        data["results"].clear()
    elif case == "foreign":
        row["tool"] = "read_console"
    elif case == "wrong_checked":
        row["tool"] = "get_compile_job" if kind != "get_compile_job" else "run_tests"
    elif case == "truncated":
        row["toolTruncated"] = True
    elif case == "body":
        row.pop("result")
    elif case == "empty_body":
        row["result"] = {}
    elif case == "exception":
        raw.update(success=False, error="One or more commands failed.")
        row.pop("result")
        row.update(callSucceeded=False, error="handler exception")
        data["outcomes"][0].update(state="failed", reason="handler_exception")
        data["outcomes"][1]["reason"] = "fail_fast"
        data.update(callSuccessCount=0, callFailureCount=1)
    elif case == "not_started":
        data["executionStatus"] = "not_started"
    elif case == "zero":
        data["attemptedCount"] = 0
    elif case == "oversized":
        data["attemptedCount"] = 2
    elif case == "null_count":
        data["attemptedCount"] = None
    elif case == "boolean_count":
        data["attemptedCount"] = True
    else:
        assert case in ("control", "omitted")
    return commands, raw


def assert_member_decision(reply, commands, case, *, legacy=False, target=PROJECT):
    data = reply["data"]
    assert reply["success"] is (case == "control")
    assert len(data["results"]) == (2 if case == "short" else 1)
    row = data["results"][-1]
    success = case in ("control", "omitted")
    assert row["callSucceeded"] is success
    if not legacy:
        outcome = data["outcomes"][len(data["results"]) - 1]
        assert outcome["state"] == ("succeeded" if success else "failed")
    if case in RANGE_CONFLICTS:
        assert "callSuccessCount" not in data and "callFailureCount" not in data
        assert "next_read" not in str(row) and "follow_up" not in str(row)
        if case == "short":
            assert data["results"][0]["callSucceeded"] is True
            assert data["outcomes"][0]["state"] == "succeeded"
    else:
        assert (data["callSuccessCount"], data["callFailureCount"]) == (
            int(success),
            int(not success),
        )
    if case in ("exception", "omitted") and not legacy:
        assert data["outcomes"][1]["state"] == "not_run"
        assert outcome["reason"] == ("handler_exception" if case == "exception" else "result_limit")
    if case == "omitted":
        assert row["resultOmitted"] and "result" not in row
    elif not success:
        assert row.get("result", {}).get("success") is not True
    if case == "refresh_default":
        assert "follow_up" not in row["result"]["data"]
    elif case == "refresh_request":
        assert row["result"]["data"]["follow_up"]["next_call"] == {
            "tool": "get_compile_job",
            "arguments": {"compile_id": "a" * 32, "unity_instance": target},
        }
    for operation in ("batch_execute", "batch_apply_preview"):
        replay = _checked_rest_replay(
            operation, {"commands": commands}, target, json.loads(json.dumps(reply))
        )
        assert replay["data"] == data
        assert replay["success"] is reply["success"]


RANGE_CONFLICTS = ("zero", "short", "not_started", "oversized", "null_count", "boolean_count")


@pytest.mark.parametrize("kind", MEMBERS)
@pytest.mark.parametrize(
    "case",
    [
        "control",
        "empty",
        "absent",
        "foreign",
        "wrong_checked",
        "truncated",
        "body",
        "empty_body",
        "exception",
        "omitted",
        *RANGE_CONFLICTS,
    ],
)
def test_checked_member_evidence(kind, case):
    commands, raw = member_case(kind, case)
    if case != "omitted" and case not in RANGE_CONFLICTS:
        legacy = deepcopy(raw)
        for key in ("outcomes", "executionStatus", "attemptedCount", "notRunCount"):
            del legacy["data"][key]
        result = check_raw_batch(legacy, {"commands": commands}, PROJECT)
        assert_member_decision(result, commands, case, legacy=True)
    result = check_raw_batch(raw, {"commands": commands}, PROJECT)
    assert_member_decision(result, commands, case)


PUBLIC_CASES = [
    ("manage_packages", "control"),
    ("manage_build", "null_count"),
    ("manage_project_auditor", "boolean_count"),
    ("manage_recording", "truncated"),
    ("manage_scenario_recording", "absent"),
    ("manage_editor", "empty"),
    ("get_test_job", "foreign"),
    ("cancel_test_job", "wrong_checked"),
    ("capture_ui_snapshot", "body"),
    ("manage_navigation", "short"),
    ("start", "zero"),
    ("start", "not_started"),
    ("cleanup", "omitted"),
    ("manage_play_scenario", "exception"),
    ("get_compile_job", "empty_body"),
    ("refresh_unity", "refresh_default"),
    ("refresh_unity", "refresh_request"),
]


@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("protected", [False, True])
@pytest.mark.parametrize("kind,case", PUBLIC_CASES)
def test_click_member_evidence(receipt_peer, kind, case, operation, protected):
    commands, raw = member_case(kind, case)
    result = click_compile_batch(receipt_peer, operation, protected, commands, raw)
    assert result.exit_code == int(case != "control"), result.output
    assert_member_decision(json.loads(result.stdout), commands, case)


@pytest.mark.asyncio
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("route", ["stdio", "http"])
@pytest.mark.parametrize("kind,case", PUBLIC_CASES)
async def test_mcp_member_evidence(monkeypatch, reply_connection, kind, case, operation, route):
    commands, raw = member_case(kind, case)
    result = await send_mcp_batch(
        monkeypatch,
        reply_connection,
        operation,
        route,
        PROJECT,
        commands,
        {"status": "success", "result": raw},
    )
    assert_member_decision(result, commands, case)


@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("protected", [False, True])
@pytest.mark.parametrize(
    "modes,recover",
    [
        ({}, False),
        ({"compile": None}, False),
        ({"compile": "none"}, False),
        ({"compile": "invalid"}, False),
        ({"compile": " request "}, False),
        ({"compile": False}, False),
        ({"compile": "request"}, True),
        ({"compile___": "Request"}, True),
        ({"compile_": "REQUEST", "compile": "request"}, True),
        ({"compile": "request", "compile_": "REQUEST"}, True),
        ({"compile": "request", "compile___": "none"}, False),
        ({"compile___": "none", "compile": "request"}, False),
        ({"compile": None, "compile_": "request"}, False),
        ({"compile_": "request", "compile": None}, False),
    ],
)
def test_failed_refresh_requires_explicit_compile_request(
    receipt_peer, operation, protected, modes, recover
):
    requested = "a" * 32
    commands, raw = failed_refresh(modes)
    result = click_compile_batch(receipt_peer, operation, protected, commands, raw)
    assert result.exit_code == 1, result.output
    reply = json.loads(result.stdout)
    for _ in range(2):
        data = reply["data"]
        assert (data["callSuccessCount"], data["callFailureCount"]) == (0, 1)
        row = data["results"][0]
        assert reply["success"] is row["callSucceeded"] is row["result"]["success"] is False
        detail = row["result"]["data"]
        assert ("follow_up" in detail) is recover
        if recover:
            read = detail["follow_up"]["next_call"]
            assert read == {
                "tool": "get_compile_job",
                "arguments": {"compile_id": requested, "unity_instance": PROJECT},
            }
        else:
            assert "compilation" not in detail
        reply = _checked_rest_replay(
            operation, {"commands": commands}, PROJECT, json.loads(json.dumps(reply))
        )
    if recover:
        args = dict(read["arguments"])
        options = [
            "--no-project-context",
            "--instance",
            args.pop("unity_instance"),
            "--format",
            "json",
        ]
        receipt_peer.result_updates = compile_read_batch("control", {})[1]["data"]["results"][0][
            "result"
        ]
        replay = CliRunner().invoke(cli, [*options, "raw", read["tool"], json.dumps(args)])
        assert replay.exit_code == 0, replay.output
        sent = receipt_peer.requests[-1][1]
        assert sent["type"] == "get_compile_job"
        assert sent["params"] == {"compile_id": requested} and sent["unity_instance"] == PROJECT
    assert len(receipt_peer.requests) == 1 + int(protected) + int(recover)

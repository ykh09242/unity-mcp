"""Bind the invocation and the public evidence to the requested member before replay."""

from copy import deepcopy
import json
from pathlib import Path
import re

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
GENERIC_ACTIONS = {
    "manage_gameobject": {"action": "create", "name": "Cube"},
    "manage_scene": {"action": "get_active"},
    "read_console": {"action": "get"},
}
MEMBERS = [
    *JOB_ACTIONS,
    *GENERIC_ACTIONS,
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
    if kind in GENERIC_ACTIONS:
        return {"tool": kind, "params": dict(GENERIC_ACTIONS[kind])}, {"value": 1}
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
    if case in ("skipped", "skipped_empty"):
        raw = batch(commands)
        raw["data"].update(executionStatus="not_started", callSuccessCount=1)
        if case == "skipped_empty":
            raw["data"]["results"] = [{}]
        return commands, raw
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
        row["tool"] = "read_console" if kind != "read_console" else "manage_scene"
    elif case == "wrong_checked":
        row["tool"] = "get_compile_job" if kind != "get_compile_job" else "run_tests"
    elif case == "truncated":
        row["toolTruncated"] = True
    elif case == "body":
        row.pop("result")
    elif case == "empty_body":
        row["result"] = {}
    elif case in ("refused", "wrapped_refusal", "failed_refusal", "failed_wrapped_refusal"):
        row["result"] = {"success": False, "error": "refused"}
        if kind in JOB_ACTIONS:
            row["result"]["next_action"] = {"tool": kind, "job_id": "f" * 32}
            row["result"]["data"] = {"follow_up": {"job_id": "f" * 32}}
        if "wrapped" in case:
            row["result"] = {"status": "success", "result": row["result"]}
        if case.startswith("failed_"):
            raw.update(success=False, error="One or more commands failed.")
            row["callSucceeded"] = False
            data["outcomes"][0].update(state="failed", reason="handler_failed")
            data.update(callSuccessCount=0, callFailureCount=1)
    elif case == "row_refusal":
        row["dispatch"] = "not_dispatched"
    elif case == "outcome_refusal":
        data["outcomes"][0]["dispatch"] = "not_dispatched"
    elif case == "data_refusal":
        row["result"]["data"]["dispatch"] = "not_dispatched"
    elif case == "wrapped":
        row["result"] = {"status": "success", "result": row["result"]}
    elif case == "assigned":
        assert kind == "manage_build"
        command["params"] = {"action": "build"}
    elif case in ("default_compile", "requested_compile"):
        assert kind == "refresh_unity"
        command["params"] = {"compile_id": "a" * 32}
        if case == "requested_compile":
            command["params"]["compile"] = "request"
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


SUCCESSES = {"control", "wrapped", "assigned", "default_compile", "requested_compile"}


def assert_member_decision(reply, commands, case, *, legacy=False, target=PROJECT):
    data = reply["data"]
    assert reply["success"] is (case in SUCCESSES)
    if case in ("skipped", "skipped_empty"):
        assert data["results"] == ([] if case == "skipped" else [{}])
        assert data["attemptedCount"] == 0
        assert data["outcomes"][0]["state"] == "not_run"
        assert data.get("callSuccessCount", 0) == 0
        return
    assert len(data["results"]) == (2 if case == "short" else 1)
    row = data["results"][-1]
    success = case in SUCCESSES or case == "omitted"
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
        if commands[0]["tool"] in JOB_COMMANDS:
            assert "next_action" not in str(row) and "follow_up" not in str(row)
            if case in ("refused", "wrapped_refusal", "failed_refusal", "failed_wrapped_refusal"):
                assert row["result"]["error"] == "refused"
                assert "f" * 32 not in json.dumps(row)
                if case.startswith("failed_"):
                    assert outcome["reason"] == "handler_failed"
    if case in ("assigned", "wrapped"):
        assert "a" * 32 in json.dumps(row["result"])
    if case in ("default_compile", "requested_compile"):
        detail = row["result"]["data"]
        assert detail["compilation_goal_satisfied"] is (case == "requested_compile")
        if case == "requested_compile":
            assert detail["follow_up"]["next_call"] == {
                "tool": "get_compile_job",
                "arguments": {
                    "compile_id": "a" * 32,
                    "unity_instance": target,
                    "observe_source": True,
                },
            }
        else:
            assert "follow_up" not in detail and "compilation" not in detail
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
    if kind in GENERIC_ACTIONS and case == "empty_body":
        # A present empty object is a legal raw native result.
        case = "control"
    if case != "omitted" and case not in RANGE_CONFLICTS:
        legacy = deepcopy(raw)
        for key in ("outcomes", "executionStatus", "attemptedCount", "notRunCount"):
            del legacy["data"][key]
        result = check_raw_batch(legacy, {"commands": commands}, PROJECT)
        assert_member_decision(result, commands, case, legacy=True)
    result = check_raw_batch(raw, {"commands": commands}, PROJECT)
    assert_member_decision(result, commands, case)


@pytest.mark.parametrize(
    "body",
    [
        None,
        0,
        False,
        "",
        [],
        {},
        {"status": "running"},
        {"status": "failed", "result": {"success": False}},
    ],
)
def test_generic_business_values_are_not_protocol_wrappers(body):
    commands, raw = member_case("manage_scene", "control")
    row = raw["data"]["results"][0]
    row["result"] = body
    expected = deepcopy(raw)
    checked = check_raw_batch(raw, {"commands": commands}, PROJECT)
    assert checked == expected
    assert_member_decision(checked, commands, "control")


@pytest.mark.parametrize("kind", MEMBERS)
def test_outcome_refusal_cannot_authorize_success(kind):
    commands, raw = member_case(kind, "outcome_refusal")
    result = check_raw_batch(raw, {"commands": commands}, PROJECT)
    assert_member_decision(result, commands, "outcome_refusal")


@pytest.mark.parametrize("kind", JOB_ACTIONS)
@pytest.mark.parametrize("case", ["failed_refusal", "failed_wrapped_refusal"])
def test_failed_job_keeps_its_own_identity_without_unverified_directions(kind, case):
    commands, raw = member_case(kind, case)
    _, field = JOB_ACTIONS[kind]
    row = raw["data"]["results"][0]
    handler = row["result"].get("result", row["result"])
    handler["data"].update({field: "a" * 32, "reason": "refused", "buildId": "f" * 32})
    row["next_command"] = "f" * 32
    raw["data"]["outcomes"][0]["next_action"] = {"job_id": "f" * 32}
    result = check_raw_batch(raw, {"commands": commands}, PROJECT)
    assert_member_decision(result, commands, case)
    assert "f" * 32 not in json.dumps(result)
    assert row["result"]["data"] == {field: "a" * 32, "reason": "refused"}


@pytest.mark.parametrize("layer", ["row", "outcome"])
def test_explicit_omission_never_overrides_refusal(layer):
    commands, raw = member_case("manage_scene", "omitted")
    data = raw["data"]
    data["results" if layer == "row" else "outcomes"][0]["dispatch"] = "not_dispatched"
    checked = check_raw_batch(raw, {"commands": commands}, PROJECT)
    assert_member_decision(checked, commands, "row_refusal")
    assert data["outcomes"][1]["state"] == "not_run"


@pytest.mark.parametrize(
    "tool,action",
    [
        ("manage_graphics", "bake_start"),
        ("manage_light_baking", "bake_start"),
        ("import_model", "import"),
        ("import_model", "status"),
        *(
            (tool, action)
            for tool in ("generate_audio", "generate_image", "generate_model")
            for action in ("generate", "status")
        ),
    ],
)
@pytest.mark.parametrize("wrapped", [False, True])
@pytest.mark.parametrize("change", ["accepted", "pending_transport", "refused"])
def test_native_pending_acknowledges_only_a_delivered_generic_invocation(
    tool, action, wrapped, change
):
    commands = [{"tool": tool, "params": {"action": action}}]
    detail = {"mode": "async"} if action == "bake_start" else {"job_id": "A"}
    raw = batch(commands, detail)
    row = raw["data"]["results"][0]
    row["result"].update(_mcp_status="pending", _mcp_poll_interval=2.0)
    if change == "refused":
        detail["dispatch"] = "not_dispatched"
    if wrapped:
        row["result"] = {"status": "success", "result": row["result"]}
    if change == "pending_transport":
        (row["result"] if wrapped else row)["_mcp_status"] = "pending"
    expected = deepcopy(row["result"])
    checked = check_raw_batch(raw, {"commands": commands}, PROJECT)
    assert_member_decision(checked, commands, "control" if change == "accepted" else "refused")
    if change == "accepted":
        assert row["result"] == expected


def test_native_pending_response_producers_have_a_delivery_policy():
    # Only these handlers acknowledge an ongoing job. New producers must
    # classify their actions separately from an unconfirmed transport.
    editor = Path(__file__).resolve().parents[2] / "MCPForUnity/Editor"
    constructor = re.compile(r"\bnew\s+PendingResponse\s*\(")
    producers = {
        path.relative_to(editor).as_posix(): count
        for path in editor.rglob("*.cs")
        if (count := len(constructor.findall(path.read_text(encoding="utf-8-sig"))))
    }
    assert producers == {
        "Tools/AssetGen/AssetGenToolHelpers.cs": 1,
        "Tools/AssetGen/GenerateAudio.cs": 1,
        "Tools/AssetGen/GenerateImage.cs": 1,
        "Tools/AssetGen/GenerateModel.cs": 1,
        "Tools/AssetGen/ImportModel.cs": 1,
        "Tools/Graphics/LightBakingOps.cs": 1,
        # These use job_delivery_confirmed instead of the generic adapter.
        "Tools/Build/BuildRunner.cs": 2,
        "Tools/ManageBuild.cs": 4,
        "Tools/ManagePackages.cs": 8,
    }


@pytest.mark.parametrize(
    "tool,action",
    [("manage_graphics", "bake_cancel"), ("generate_image", "cancel"), ("import_model", "search")],
)
def test_other_actions_cannot_acknowledge_a_pending_result(tool, action):
    commands = [{"tool": tool, "params": {"action": action}}]
    raw = batch(commands, {})
    raw["data"]["results"][0]["result"]["_mcp_status"] = "pending"
    assert_member_decision(
        check_raw_batch(raw, {"commands": commands}, PROJECT), commands, "refused"
    )


@pytest.mark.parametrize("kind", ["manage_gameobject", "manage_build", "start", "refresh_unity"])
@pytest.mark.parametrize("status", ["completed", "partial", "not_started"])
def test_positive_batch_without_any_attempt_preserves_unexecuted_slots(kind, status):
    command, _ = member(kind, PROJECT)
    commands = [command]
    raw = batch(commands)
    raw["data"].update(executionStatus=status, callSuccessCount=1)
    for operation in ("batch_execute", "batch_apply_preview"):
        raw = _checked_rest_replay(
            operation, {"commands": commands}, PROJECT, json.loads(json.dumps(raw))
        )
        assert raw["success"] is False
        data = raw["data"]
        assert data["attemptedCount"] == 0 and data["results"] == []
        assert data.get("callSuccessCount", 0) == 0
        assert data["outcomes"][0]["state"] == "not_run"
        assert "next_read" not in str(raw) and "follow_up" not in str(raw)


@pytest.mark.parametrize("legacy", [False, True])
def test_every_native_member_name_and_capability_action_needs_a_row(legacy):
    """Inventory the reader independently of native argument validation or availability."""
    from services.operation_permissions import _NATIVE_COMMANDS
    from services.registry.capability_catalog import CAPABILITIES

    nested = {"batch_execute", "batch_apply_preview", "batch_validate"}
    names = _NATIVE_COMMANDS - nested
    commands = [{"tool": tool, "params": {}} for tool in sorted(names)]
    commands.extend(
        {"tool": feature.name, "params": {"action": action}}
        for feature in CAPABILITIES
        for action in feature.actions
    )
    commands.append({"tool": "Custom", "params": {}})
    for command in commands:
        raw = batch([command], {})
        raw["data"]["results"] = []
        if legacy:
            for key in ("outcomes", "executionStatus", "attemptedCount", "notRunCount"):
                del raw["data"][key]
        result = check_raw_batch(raw, {"commands": [command]}, PROJECT)
        assert result["success"] is False, command
        assert_member_decision(result, [command], "absent", legacy=legacy)


PUBLIC_CASES = [
    *((kind, "absent") for kind in GENERIC_ACTIONS),
    *((kind, "wrapped_refusal") for kind in JOB_ACTIONS),
    ("manage_gameobject", "skipped"),
    ("manage_gameobject", "skipped_empty"),
    ("manage_build", "failed_refusal"),
    ("manage_build", "failed_wrapped_refusal"),
    ("manage_gameobject", "control"),
    ("manage_scene", "zero"),
    ("read_console", "refused"),
    ("manage_gameobject", "wrapped_refusal"),
    ("manage_gameobject", "omitted"),
    ("manage_scene", "exception"),
    ("manage_build", "assigned"),
    ("manage_build", "wrapped"),
    ("manage_editor", "row_refusal"),
    ("manage_editor", "outcome_refusal"),
    ("manage_build", "refused"),
    ("manage_navigation", "data_refusal"),
    ("refresh_unity", "default_compile"),
    ("refresh_unity", "requested_compile"),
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
    assert result.exit_code == int(case not in SUCCESSES), result.output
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


COMPILE_MODES = [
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
]


@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("protected", [False, True])
@pytest.mark.parametrize("modes,recover", COMPILE_MODES)
def test_positive_refresh_respects_original_compile_intent(
    receipt_peer, operation, protected, modes, recover
):
    expected = "requested_compile" if recover else "default_compile"
    commands, raw = member_case("refresh_unity", "default_compile")
    commands[0]["params"].update(modes)
    result = click_compile_batch(receipt_peer, operation, protected, commands, raw)
    assert result.exit_code == 0, result.output
    assert_member_decision(json.loads(result.stdout), commands, expected)


@pytest.mark.asyncio
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("route", ["stdio", "http"])
@pytest.mark.parametrize("mode", [None, "none", "invalid"])
async def test_mcp_positive_refresh_cannot_adopt_a_non_request_id(
    monkeypatch, reply_connection, operation, route, mode
):
    commands, raw = member_case("refresh_unity", "default_compile")
    commands[0]["params"]["compile"] = mode
    reply = await send_mcp_batch(
        monkeypatch,
        reply_connection,
        operation,
        route,
        PROJECT,
        commands,
        {"status": "success", "result": raw},
    )
    assert_member_decision(reply, commands, "default_compile")


@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("protected", [False, True])
@pytest.mark.parametrize("modes,recover", COMPILE_MODES)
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

"""A settled native batch starts one check over confirmed final source identities."""

from hashlib import sha256
from importlib import import_module
import json
from pathlib import Path
import re
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

import services.verification.batch as module
from services.batch_member_checks import check_raw_batch
from services.verification.runner import VerificationRunner
from services.verification.service import VerificationService
from tests.test_batch_settlement import batch, click_compile_batch
from tests.test_cli_execution_receipts import receipt_peer  # noqa: F401


PATH = "Assets/Scripts/A.cs"
ORIGINAL = "class A {}"
CANDIDATE = "class A { int value; }"
SHA = sha256(ORIGINAL.encode()).hexdigest()
CANDIDATE_SHA = sha256(CANDIDATE.encode()).hexdigest()


def script(action="update", **params):
    args = {"name": "A", "path": "Scripts", "action": action, **params}
    if action.lower() in ("apply_text_edits", "preview_text_edits"):
        args["precondition_sha256"] = SHA
        args["edits"] = [
            {"startLine": 1, "startCol": 1, "endLine": 1, "endCol": 11, "newText": CANDIDATE}
        ]
    elif action.lower() in ("edit", "preview_edit"):
        args["edits"] = [{"mode": "replace_class", "className": "A", "replacement": CANDIDATE}]
    elif action.lower() in ("update", "create"):
        args["contents"] = ORIGINAL
    return {"tool": "manage_script", "params": args}


def saved(**changes):
    return {"path": PATH, "source_saved": True, "sha256": SHA, "bytes_sha256": SHA, **changes}


def preview():
    # ManageScript.ScriptPreviewResponse retains the original text identity.
    return {
        "path": PATH,
        "uri": "mcpforunity://path/" + PATH,
        "preview": True,
        "no_op": False,
        "editsApplied": 0,
        "editsPrepared": 1,
        "scheduledRefresh": False,
        "complete": True,
        "truncated": False,
        "original_contents": ORIGINAL,
        "new_contents": CANDIDATE,
        "original_sha256": SHA,
        "sha256": SHA,
        "candidate_sha256": CANDIDATE_SHA,
        "candidate_bytes_sha256": CANDIDATE_SHA,
        "encoding": "utf-8",
        "bom": False,
    }


async def execute(monkeypatch, commands, reply):
    tool = import_module("services.tools.batch_execute")
    monkeypatch.setattr(tool, "get_unity_instance_from_context", AsyncMock(return_value="Editor"))
    monkeypatch.setattr(tool, "_get_max_commands_from_editor_state", AsyncMock(return_value=1000))
    send = AsyncMock(return_value=reply)
    monkeypatch.setattr(tool, "send_with_unity_instance", send)
    start = AsyncMock(
        return_value={"success": True, "data": {"run_id": "a" * 32, "state": "running"}}
    )
    monkeypatch.setattr(VerificationService, "start_edit", start)
    ctx = SimpleNamespace(fastmcp=SimpleNamespace())
    result = await tool.batch_execute(ctx, commands, verification="scripts")
    assert send.await_count == 1 and send.await_args.args[2] == "batch_execute"
    replay = check_raw_batch(json.loads(json.dumps(result)), {"commands": commands}, "Editor")
    assert replay == result
    return result, start


def test_each_native_single_script_action_has_a_batch_selection_contract():
    from services.script_member_checks import script_write_action, takes_script_receipt

    source = Path(__file__).resolve().parents[2] / "MCPForUnity/Editor/Tools/ManageScript.cs"
    switch = (
        source.read_text(encoding="utf-8-sig")
        .split("switch (action)", 1)[1]
        .split("default:", 1)[0]
    )
    native = set(re.findall(r'case\s+"(\w+)"\s*:', switch))
    read_only = {"read", "validate", "validate_edit", "get_sha"}
    ordered = {"preview_script_buffer", "apply_prepared_script"}
    previews = {"preview_edit", "preview_text_edits"}
    writes = {"create", "update", "edit", "delete", "apply_text_edits"}
    assert native == read_only | ordered | previews | writes
    for action in native:
        params = {"action": action}
        assert takes_script_receipt("manage_script", params) == (action in previews | writes)
        assert script_write_action("manage_script", params) == (
            action if action in writes else None
        )
        params["options"] = {"preview": True}
        assert bool(script_write_action("manage_script", params)) == (
            action in {"create", "update", "delete"}
        )


@pytest.mark.parametrize(
    "action,options",
    [
        ("apply_text_edits", {"preview": True}),
        ("EDIT", {"preview": " True "}),
        ("preview_edit", {}),
        ("preview_text_edits", {"preview": False}),
    ],
)
@pytest.mark.asyncio
async def test_native_script_previews_never_consume_capacity_or_start_checks(
    monkeypatch, action, options
):
    commands = [script(action, options=options)]
    result, start = await execute(monkeypatch, commands, batch(commands, preview()))
    assert result["success"] is True
    assert result["data"]["batch_verification_selection"]["selected_commands"] == 0
    start.assert_not_awaited()
    at_limit = [script(name=f"Script{i}") for i in range(module.MAX_SELECTED_SCRIPTS)]
    module.require_script_verification_capacity([*at_limit, *commands])
    with pytest.raises(ValueError, match="distinct script"):
        module.require_script_verification_capacity(
            [*at_limit, script("EDIT", options={"preview": "false"})]
        )


@pytest.mark.asyncio
@pytest.mark.parametrize("write_index", [0, 1])
@pytest.mark.parametrize("bom", [False, True])
async def test_preview_order_cannot_replace_the_saved_byte_digest(monkeypatch, write_index, bom):
    commands = [script("apply_text_edits", options={"preview": True})]
    commands.insert(write_index, script())
    bodies = [preview()]
    bodies.insert(write_index, saved())
    result, start = await execute(monkeypatch, commands, batch(commands, *bodies))
    assert result["success"] is True
    assert result["data"]["batch_verification_selection"]["selected_command_indices"] == [
        write_index
    ]
    start.assert_awaited_once()
    expected = start.await_args.kwargs["expected_sources"]
    actual_bytes = (b"\xef\xbb\xbf" if bom else b"") + ORIGINAL.encode()
    actual = {"path": PATH, "sha256": SHA, "bytes_sha256": sha256(actual_bytes).hexdigest()}
    observed = {}
    native = AsyncMock(return_value={"success": True, "data": actual})
    owner = SimpleNamespace(
        expected_sources=expected,
        check=AsyncMock(),
        until=lambda _: 5,
        io=SimpleNamespace(native=native),
        stage=lambda name, state, _rows: observed.update({name: state}),
    )
    await VerificationRunner.observe_saved_sources(owner, "saved_source_final")
    native.assert_awaited_once_with(
        "manage_script", {"action": "get_sha", "name": "A", "path": "Assets/Scripts"}, 5
    )
    assert observed == {"saved_source_final": "stale" if bom else "passed"}
    assert expected == {PATH: {"sha256": SHA, "bytes_sha256": SHA}}


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "layer,marker",
    [
        ("row", {"dispatch": "unknown"}),
        ("row", {"notExecuted": True}),
        ("row", {"tool": "read_console"}),
        ("row", {"callSucceeded": False}),
        ("outcome", {"state": "not_run"}),
        ("outcome", {"state": "failed"}),
        ("outcome", {"tool": "read_console"}),
        ("outcome", {"index": False}),
        ("outcome", {"reason": "outcome_unknown"}),
        ("handler", {"dispatch": "not_dispatched"}),
        ("handler", {"_mcp_status": "pending"}),
        ("handler", {"action": "delete"}),
        ("body", {"status": "pending"}),
        ("body", {"reason": "outcome_unknown"}),
        ("body", {"dispatch": "unknown"}),
        ("body", {"path": "Assets/Scripts/B.cs"}),
        ("body", {"uri": "mcpforunity://path-v2/Assets/Scripts%2FA.cs"}),
        ("body", {"uri": "mcpforunity://path/Assets/Scripts/B.cs"}),
        ("body", {"bytes_sha256": "bad"}),
        ("body", {"preview": True}),
        ("body", {"source_saved": False}),
        ("body", {"deleted": True}),
        ("body", {"applied": False}),
        ("body", {"no_op": True}),
        ("batch", {"attemptedCount": 0}),
        ("batch", {"attemptedCount": True}),
        ("batch", {"attemptedCount": 2}),
        ("missing", "result"),
        ("missing", "callSucceeded"),
        ("missing", "name"),
        ("missing", "path"),
    ],
)
async def test_unconfirmed_script_write_fails_public_row_and_verification(
    monkeypatch, layer, marker
):
    commands = [script()]
    reply = batch(commands, saved())
    data = reply["data"]
    row, outcome = data["results"][0], data["outcomes"][0]
    body = row["result"]["data"]
    if layer == "missing":
        {"result": row, "callSucceeded": row, "name": commands[0]["params"], "path": body}[
            marker
        ].pop(marker)
    else:
        {"row": row, "outcome": outcome, "handler": row["result"], "body": body, "batch": data}[
            layer
        ].update(marker)
    result, start = await execute(monkeypatch, commands, reply)
    data = result["data"]
    assert result["success"] is False and data["results"][0]["callSucceeded"] is False
    assert data["results"][0].get("result", {}).get("success") is not True
    assert data["outcomes"][0]["state"] != "succeeded" or "callSuccessCount" not in data
    assert data.get("callSuccessCount", 0) == 0
    if layer not in ("batch", "outcome") and marker != {"tool": "read_console"}:
        assert data["callFailureCount"] == 1
    assert data["batch_verification_selection"]["selected_commands"] == 0
    start.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("failed", [False, True])
@pytest.mark.parametrize("action", ["create", "update", "delete", "edit", "apply_text_edits"])
async def test_confirmed_save_survives_a_failed_refresh(monkeypatch, action, failed):
    commands = [script(action)]
    body = saved(
        refresh_attempted=True,
        refresh_status="failed",
        refresh_confirmation="unknown",
        failed_stage="refresh" if action == "delete" else "import_and_compile",
    )
    if action == "delete":
        body.pop("sha256")
        body.pop("bytes_sha256")
        body["deleted"] = True
    if action in ("apply_text_edits", "edit"):
        body.update(applied=True, editsApplied=1)
    reply = batch(commands, body)
    if failed:
        # Simulate a failed handler that explicitly acknowledges the save.
        reply.update(success=False, error="One or more commands failed.")
        data = reply["data"]
        data.update(callSuccessCount=0, callFailureCount=1)
        data["outcomes"][0].update(state="failed", reason="handler_failed")
        data["results"][0]["callSucceeded"] = False
        data["results"][0]["result"].update(success=False, error="Refresh failed")
    result, start = await execute(monkeypatch, commands, reply)
    data = result["data"]
    assert result["success"] is not failed
    assert data["results"][0]["result"]["data"] == body
    assert data["batch_verification_selection"]["selected_command_indices"] == [0]
    start.assert_awaited_once()
    identity = {"absent": True} if action == "delete" else {"sha256": SHA, "bytes_sha256": SHA}
    assert start.await_args.kwargs["expected_sources"] == {PATH: identity}


@pytest.mark.parametrize("layer", ["control", "reply", "data", "wrapper", "handler", "detail"])
@pytest.mark.asyncio
async def test_partial_batch_preserves_only_the_confirmed_save(monkeypatch, layer):
    commands = [script("create"), script("delete", name="Later")]
    detail = saved(refresh_attempted=True, refresh_status="failed", refresh_confirmation="unknown")
    reply = batch(commands, detail)
    reply.update(success=False, error="One or more commands failed.")
    data = reply["data"]
    data.update(callSuccessCount=0, callFailureCount=1)
    data["outcomes"][0].update(state="failed", reason="handler_failed")
    row = data["results"][0]
    row["callSucceeded"] = False
    handler = row["result"]
    handler.update(success=False, error="Refresh failed")
    row["result"] = wrapper = {"status": "success", "result": handler}
    if layer != "control":
        frames = {
            "reply": reply,
            "data": data,
            "wrapper": wrapper,
            "handler": handler,
            "detail": detail,
        }
        frames[layer]["dispatch"] = "unknown"
    result, start = await execute(monkeypatch, commands, reply)
    assert result["success"] is False
    checked = result["data"]
    assert (checked["callSuccessCount"], checked["callFailureCount"]) == (0, 1)
    assert checked["outcomes"][1]["state"] == "not_run"
    expected = [0] if layer == "control" else []
    assert checked["batch_verification_selection"]["selected_command_indices"] == expected
    assert start.await_count == len(expected)
    if not expected:
        assert "source_saved" not in json.dumps(checked["results"])


@pytest.mark.asyncio
async def test_script_member_requires_the_request_and_receipt_to_agree_on_preview(monkeypatch):
    commands = [script("apply_text_edits", options={"preview": True})]
    result, start = await execute(monkeypatch, commands, batch(commands, saved(editsApplied=1)))
    assert result["success"] is False
    assert result["data"]["callFailureCount"] == 1
    start.assert_not_awaited()


@pytest.mark.asyncio
async def test_no_op_and_real_write_remain_separate(monkeypatch):
    commands = [script("apply_text_edits", options={"preview": False}), script("edit")]
    unchanged = {"path": PATH, "sha256": SHA, "editsApplied": 0, "no_op": True}
    result, start = await execute(
        monkeypatch, commands, batch(commands, saved(editsApplied=1), unchanged)
    )
    assert result["success"] is True
    assert result["data"]["batch_verification_selection"]["selected_command_indices"] == [0]
    start.assert_awaited_once()


@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("protected", [False, True])
@pytest.mark.parametrize("confirmed", [False, True])
def test_cli_batch_script_verdict_and_counts_survive_replay(
    receipt_peer, operation, protected, confirmed
):
    commands = [script("create")]
    body = saved(refresh_status="failed", refresh_confirmation="unknown")
    if not confirmed:
        body["reason"] = "outcome_unknown"
    result = click_compile_batch(
        receipt_peer, operation, protected, commands, batch(commands, body)
    )
    assert result.exit_code == int(not confirmed), result.output
    report = json.loads(result.stdout)
    assert report["success"] is confirmed
    data = report["data"]
    assert data["results"][0]["callSucceeded"] is confirmed
    assert data["outcomes"][0]["state"] == ("succeeded" if confirmed else "failed")
    assert (data["callSuccessCount"], data["callFailureCount"]) == (
        int(confirmed),
        int(not confirmed),
    )
    assert check_raw_batch(json.loads(result.stdout), {"commands": commands})["data"] == data


@pytest.mark.asyncio
async def test_contradictory_delete_never_verifies_a_neighbor(monkeypatch):
    check = AsyncMock()
    monkeypatch.setattr(module, "complete_edit", check)
    command = {
        "tool": "manage_script",
        "params": {"action": "delete", "name": "Foo", "path": "Assets/Nest.cs/"},
    }
    reply = {
        "success": True,
        "data": {
            "executionStatus": "completed",
            "outcomes": [{"index": 0, "state": "succeeded"}],
            "results": [
                {
                    "tool": "manage_script",
                    "result": {
                        "success": True,
                        "data": {"path": "Assets/Foo.cs", "source_saved": True},
                    },
                }
            ],
        },
    }
    await module.complete_batch(None, None, reply, [command])
    check.assert_not_awaited()
    assert reply["data"]["batch_verification_selection"]["selected_commands"] == 0


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "actions",
    [
        ("update", "update", "delete", "update"),
        ("Update", "UPDATE", "Delete", ["update"]),
        ("UPDATE", "update", "DELETE", {"action": "update"}),
    ],
)
async def test_partial_batch_coalesces_final_source_and_deletion_once(monkeypatch, actions):
    commands = [
        {"tool": "manage_script", "params": {"action": action, "path": "Assets", "name": name}}
        for action, name in zip(actions, "AABC")
    ]
    data = {
        "executionStatus": "partial",
        "results": [
            {
                "tool": "manage_script",
                "result": {
                    "success": True,
                    "data": {"path": "Assets/A.cs", "bytes_sha256": "a" * 64},
                },
            },
            {
                "tool": "manage_script",
                "result": {
                    "success": True,
                    "data": {"path": "Assets/A.cs", "bytes_sha256": "b" * 64},
                },
            },
            {"tool": "manage_script", "result": {"success": True, "data": {"path": "Assets/B.cs"}}},
            {"tool": "manage_script", "result": {"success": False, "error": "rejected"}},
        ],
        "outcomes": [
            {"index": index, "state": "succeeded" if index < 3 else "failed"} for index in range(4)
        ],
    }
    response = {"success": False, "data": data}
    check = AsyncMock(return_value=response)
    monkeypatch.setattr(module, "complete_edit", check)
    result = await module.complete_batch(None, "Project@original", response, commands)
    assert result is response and result["success"] is False
    check.assert_awaited_once_with(
        None,
        "Project@original",
        response,
        ["Assets/A.cs"],
        expected_sources={
            "Assets/A.cs": {"bytes_sha256": "b" * 64},
            "Assets/B.cs": {"absent": True},
        },
    )
    assert data["batch_verification_selection"]["excluded_commands"] == 1
    assert data["batch_verification_selection"]["selected_command_indices"] == [0, 1, 2]
    assert data["results"][3]["result"]["error"] == "rejected"


@pytest.mark.asyncio
async def test_unknown_or_unsupported_batch_does_not_start_checks(monkeypatch):
    check = AsyncMock()
    monkeypatch.setattr(module, "complete_edit", check)
    commands = [{"tool": "manage_components", "params": {"action": "add"}}]
    response = {
        "success": False,
        "data": {"results": [], "outcomes": [], "executionStatus": "partial"},
    }
    result = await module.complete_batch(None, "Project@original", response, commands)
    assert result["data"]["verification"]["complete"] is False
    check.assert_not_awaited()

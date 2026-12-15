"""Versioned typed UI state and privacy, through real saved-artifact consumers."""

from copy import deepcopy
import json
import os
from pathlib import Path
import subprocess
import sys
import textwrap
from types import SimpleNamespace
from unittest.mock import AsyncMock

from click.testing import CliRunner
import pytest

from cli.commands.play_scenario_ui import capture_ui_snapshot as capture_command
from cli.utils.play_scenario_ui import compare_ui_snapshots, load_ui_snapshot
from models import ui_snapshots as contracts
from services.tools.capture_ui_snapshot import capture_ui_snapshot
from .test_play_scenario_ui import snapshot, save

SECRET = "UI04_PRIVATE_SENTINEL_7a29"


def snapshot_v2():
    value = snapshot()
    value["schema_version"] = 2
    value["evidence"].update(
        control_state_method="typed_allowlist_v1", input_privacy="recognized_input_ownership_v1"
    )
    for node in value["nodes"]:
        node["state"] = {}
    return value


@pytest.mark.parametrize(
    "state",
    [
        {"toggle": {"value": True}},
        {
            "slider": {
                "kind": "float",
                "value": 0.25,
                "low": 0.0,
                "high": 1.0,
                "whole_numbers": False,
            }
        },
        {"slider": {"kind": "integer", "value": 3, "low": 0, "high": 10}},
        {"selection": {"kind": "index", "index": -1}},
        {"selection": {"kind": "indices", "selection_type": "multiple", "indices": [1, 3]}},
        {"input": {"redacted": True, "read_only": False, "password": True}},
        {"scroll": {"kind": "normalized", "position": [0.0, 0.5]}},
    ],
)
def test_v2_state_is_strict_and_parseable(state):
    value = snapshot_v2()
    value["nodes"][0]["state"] = state
    parsed = contracts.validate_ui_snapshot(value, expected_version=2)
    assert parsed.schema_version == 2
    assert parsed.nodes[0].state.model_dump(exclude_none=True, mode="json") == state


@pytest.mark.parametrize(
    "state",
    [
        {"toggle": {"value": 1}},
        {
            "slider": {
                "kind": "float",
                "value": True,
                "low": 0.0,
                "high": 1.0,
                "whole_numbers": False,
            }
        },
        {
            "slider": {
                "kind": "float",
                "value": float("nan"),
                "low": 0.0,
                "high": 1.0,
                "whole_numbers": False,
            }
        },
        {"slider": {"kind": "integer", "value": 1.5, "low": 0, "high": 10}},
        {"selection": {"kind": "indices", "selection_type": "multiple", "indices": [1, 1]}},
        {"selection": {"kind": "indices", "selection_type": "multiple", "indices": [3, 1]}},
        {"selection": {"kind": "indices", "selection_type": "multiple", "indices": [-1]}},
        {
            "selection": {
                "kind": "indices",
                "selection_type": "multiple",
                "indices": list(range(65)),
            }
        },
        {"input": {"redacted": False, "read_only": False, "password": False}},
        {"input": {"redacted": 1, "read_only": False, "password": False}},
        {"input": {"redacted": True, "read_only": False, "password": False, "value": SECRET}},
        {"unknown": {"value": SECRET}},
    ],
)
def test_invalid_state_refuses_without_echoing_payload(state):
    value = snapshot_v2()
    value["nodes"][0]["state"] = state
    with pytest.raises(ValueError) as error:
        contracts.validate_ui_snapshot(value)
    assert SECRET not in str(error.value)
    assert len(str(error.value)) < 300


def test_input_state_requires_null_text_without_echoing_secret():
    value = snapshot_v2()
    value["nodes"][0].update(
        text=SECRET, state={"input": {"redacted": True, "read_only": False, "password": True}}
    )
    with pytest.raises(ValueError) as error:
        contracts.validate_ui_snapshot(value)
    assert SECRET not in str(error.value)


def test_versions_preserve_legacy_without_silent_state_upgrade(tmp_path):
    old = save(tmp_path / "old.json", snapshot())
    assert load_ui_snapshot(old).schema_version == 1
    assert compare_ui_snapshots(old, old)["status"] == "same"
    new = save(tmp_path / "new.json", snapshot_v2())
    with pytest.raises(ValueError, match="schema_version"):
        compare_ui_snapshots(old, new)
    for version in (True, 3, "2"):
        value = snapshot_v2()
        value["schema_version"] = version
        with pytest.raises(ValueError):
            contracts.validate_ui_snapshot(value)
    legacy = snapshot()
    legacy["nodes"][0]["state"] = {}
    with pytest.raises(ValueError):
        contracts.validate_ui_snapshot(legacy)
    missing = snapshot_v2()
    missing["nodes"][0].pop("state")
    with pytest.raises(ValueError):
        contracts.validate_ui_snapshot(missing)


def test_state_only_real_comparator_ignores_geometry_tolerance_for_values(tmp_path):
    before = snapshot_v2()
    after = deepcopy(before)
    before["nodes"][0]["state"] = {"toggle": {"value": False}}
    after["nodes"][0]["state"] = {"toggle": {"value": True}}
    left, right = save(tmp_path / "a.json", before), save(tmp_path / "b.json", after)
    assert compare_ui_snapshots(left, right)["changed"] == [
        {"id": before["target"], "fields": ["state"]}
    ]
    assert compare_ui_snapshots(left, left)["status"] == "same"


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "native", [snapshot(), {"complete": True}, {**snapshot_v2(), "unexpected": SECRET}]
)
async def test_live_boundary_rejects_legacy_or_invalid_before_publishing(monkeypatch, native):
    monkeypatch.setattr(
        "services.tools.capture_ui_snapshot.preflight", AsyncMock(return_value=None)
    )
    monkeypatch.setattr(
        "services.tools.capture_ui_snapshot.get_unity_instance_from_context",
        AsyncMock(return_value=None),
    )
    monkeypatch.setattr(
        "services.tools.capture_ui_snapshot.send_with_unity_instance",
        AsyncMock(return_value={"success": True, "data": native}),
    )
    result = await capture_ui_snapshot(SimpleNamespace(), "ugui", "Canvas", 200)
    assert result["success"] is False
    assert SECRET not in json.dumps(result)


def test_cli_rejects_v1_live_without_new_file_or_secret_echo(tmp_path, monkeypatch):
    monkeypatch.setattr(
        "cli.commands.play_scenario_ui.get_config", lambda: SimpleNamespace(format="json")
    )
    native = snapshot()
    native["nodes"][0]["text"] = SECRET
    monkeypatch.setattr(
        "cli.commands.play_scenario_ui.run_command", lambda *_: {"success": True, "data": native}
    )
    output = tmp_path / "rejected.json"
    result = CliRunner().invoke(
        capture_command, ["--framework", "ugui", "--target", "Canvas", "--output", str(output)]
    )
    assert result.exit_code != 0
    assert not output.exists()
    assert SECRET not in result.output


@pytest.mark.asyncio
async def test_native_failure_never_echoes_untrusted_getter_error(monkeypatch):
    monkeypatch.setattr(
        "services.tools.capture_ui_snapshot.preflight", AsyncMock(return_value=None)
    )
    monkeypatch.setattr(
        "services.tools.capture_ui_snapshot.get_unity_instance_from_context",
        AsyncMock(return_value=None),
    )
    monkeypatch.setattr(
        "services.tools.capture_ui_snapshot.send_with_unity_instance",
        AsyncMock(return_value={"success": False, "error": SECRET}),
    )
    result = await capture_ui_snapshot(SimpleNamespace(), "ugui", "Canvas", 200)
    assert result["success"] is False
    assert SECRET not in json.dumps(result)


@pytest.mark.parametrize("mixed,expected,code", [(False, "failed", 1), (True, "unavailable", 2)])
def test_v2_saved_gate_keeps_state_change_or_version_refusal(
    tmp_path, monkeypatch, mixed, expected, code
):
    from cli.utils import play_scenario_regression as regression
    from .test_play_scenario_regression_gates import _ordinary_player

    before, after = snapshot_v2(), snapshot_v2()
    before["nodes"][0]["state"] = {"toggle": {"value": False}}
    after["nodes"][0]["state"] = {"toggle": {"value": True}}
    if mixed:
        before = snapshot()
    save(tmp_path / "before.json", before)
    save(tmp_path / "after.json", after)
    profile = tmp_path / "profile.json"
    save(
        profile,
        {
            "schema_version": 1,
            "name": "UI04 state gate",
            "execution": {"build_directory": "build"},
            "analyze": False,
            "ui_checks": [{"baseline": "before.json", "candidate": "after.json"}],
        },
    )
    monkeypatch.setattr(regression, "run_player", _ordinary_player)
    result = regression.run_regression(profile, tmp_path / "results")
    gates = {gate.name: gate for gate in result.gates}
    assert result.execution_exit_code == 0 and gates["execution"].status == "passed"
    assert result.exit_code == code and gates["saved-ui-0"].status == expected
    if not mixed:
        assert gates["saved-ui-0"].detail["changed"][0]["fields"] == ["state"]


def compare_native_exports(directory: Path):
    """Explicit QA replay entry point; ordinary CI does not pretend native outputs exist."""
    pairs = list(directory.glob("ui04-*-before.json"))
    assert len(pairs) >= 3, "Require actual uGUI and Toolkit exported state-only pairs"
    for before in pairs:
        after = before.with_name(before.name.replace("-before.json", "-after.json"))
        result = compare_ui_snapshots(before, after)
        if "-redacted-" in before.name:
            assert result["status"] == "same" and not result["changed"]
        else:
            assert result["status"] == "changed"
            assert result["changed"] and all(
                item["fields"] == ["state"] for item in result["changed"]
            )
        assert compare_ui_snapshots(before, before)["status"] == "same"
    return len(pairs)


SDK_PROGRAM = textwrap.dedent(r"""
    import asyncio
    import copy
    import importlib
    import json
    import os
    from fastmcp import Client, FastMCP
    from mcp.types import CallToolResult
    from core.logging_decorator import log_execution
    from core.telemetry_decorator import telemetry_tool
    from services.registry import get_registered_tools
    from models.response_limits import response_size, bounded_json_text, MAX_RESPONSE_BYTES, MAX_RESPONSE_DEPTH, MAX_RESPONSE_NODES

    source = json.load(open(os.environ["UI04_SNAPSHOT_JSON"], encoding="utf-8-sig"))
    native = {"success": True, "data": source}
    module = importlib.import_module("services.tools.capture_ui_snapshot")
    sent = []
    async def ready(*args, **kwargs): return None
    async def send(*args, **kwargs):
        sent.append(args)
        return copy.deepcopy(native)
    module.preflight = ready
    module.get_unity_instance_from_context = ready
    module.send_with_unity_instance = send
    server = FastMCP("ui04-state-privacy")
    metadata = next(item for item in get_registered_tools() if item["name"] == "capture_ui_snapshot")
    server.tool(name="capture_ui_snapshot", description=metadata["description"], **metadata["kwargs"])(telemetry_tool("capture_ui_snapshot")(
        log_execution("capture_ui_snapshot", "Tool")(module.capture_ui_snapshot)))

    async def main():
        global native
        for protocol in ("2026-07-28", "legacy"):
            async with Client(server, mode=protocol) as client:
                tool = next(t for t in await client.list_tools() if t.name == "capture_ui_snapshot")
                assert "schema version 2" in tool.description
                native = {"success": True, "data": source}
                result = await client.call_tool("capture_ui_snapshot", {"framework": source["framework"], "target": "123"})
                assert result.structured_content == native
                wire = CallToolResult(content=result.content, structuredContent=result.structured_content,
                    isError=result.is_error, _meta=result.meta).model_dump(mode="json", exclude_none=True)
                text = json.dumps(wire, ensure_ascii=False)
                assert response_size(wire) is not None
                assert bounded_json_text(text, max_bytes=MAX_RESPONSE_BYTES, max_depth=MAX_RESPONSE_DEPTH, max_nodes=MAX_RESPONSE_NODES) is not None
                print("UI04_SDK_WIRE", protocol, len(text.encode("utf-8")))
                for invalid in (True, 0, 1001):
                    before = len(sent)
                    try: await client.call_tool("capture_ui_snapshot", {"framework": source["framework"], "target": "123", "max_nodes": invalid})
                    except Exception: pass
                    else: raise AssertionError("invalid budget accepted")
                    assert len(sent) == before
                for legacy in (True, False):
                    value = copy.deepcopy(source)
                    if legacy: value["schema_version"] = 1
                    else:
                        value["nodes"][0]["state"] = {"input": {"redacted": True, "read_only": False, "password": True}}
                        value["nodes"][0]["text"] = "UI04_PRIVATE_SENTINEL_7a29"
                    native = {"success": True, "data": value}
                    failure = await client.call_tool("capture_ui_snapshot", {"framework": source["framework"], "target": "123"})
                    assert failure.structured_content["success"] is False
                    assert "UI04_PRIVATE_SENTINEL_7a29" not in str(failure)
        print("UI04 SDK contracts passed")
    asyncio.run(main())
""")


def replay_snapshot_sdk(snapshot_path: Path, temporary: Path):
    """Same actual-SDK path for synthetic tests and explicit native QA artifact replay."""
    temporary.mkdir(parents=True, exist_ok=True)
    result = subprocess.run(
        [sys.executable, "-B", "-c", SDK_PROGRAM],
        env={
            **os.environ,
            "PYTHONPATH": str(Path(__file__).resolve().parents[1] / "src"),
            "UI04_SNAPSHOT_JSON": str(snapshot_path),
            "APPDATA": str(temporary),
            "XDG_DATA_HOME": str(temporary),
            "UNITY_MCP_DISABLE_TELEMETRY": "true",
        },
        capture_output=True,
        text=True,
        timeout=60,
    )
    assert result.returncode == 0, result.stdout + result.stderr
    assert "UI04 SDK contracts passed" in result.stdout
    return [line for line in result.stdout.splitlines() if line.startswith("UI04_SDK_WIRE")]


def test_actual_sdk_v2_publication_and_privacy_refusals(tmp_path):
    source = save(tmp_path / "synthetic-v2.json", snapshot_v2())
    assert len(replay_snapshot_sdk(source, tmp_path / "sdk")) == 2


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("native", "code"),
    [
        (
            "Target is ambiguous. Use a unique full hierarchy path or instance ID: " + SECRET,
            "target_ambiguous",
        ),
        (
            "Target was not found in loaded scenes/current prefab stage: " + SECRET,
            "target_not_found",
        ),
        (
            "Target must be a loaded scene object; prefab/asset edits by asset ID are unsupported.",
            "target_not_scene_object",
        ),
        ("Target is outside the current prefab stage.", "target_outside_prefab_stage"),
        ("Preview scene targets are unsupported.", "target_in_preview_scene"),
        ("Getter failed: " + SECRET, None),
    ],
)
async def test_native_target_failures_keep_their_cause_without_echoing_text(
    monkeypatch, native, code
):
    monkeypatch.setattr(
        "services.tools.capture_ui_snapshot.preflight", AsyncMock(return_value=None)
    )
    monkeypatch.setattr(
        "services.tools.capture_ui_snapshot.get_unity_instance_from_context",
        AsyncMock(return_value=None),
    )
    monkeypatch.setattr(
        "services.tools.capture_ui_snapshot.send_with_unity_instance",
        AsyncMock(return_value={"success": False, "error": native}),
    )
    result = await capture_ui_snapshot(SimpleNamespace(), "ugui", "Canvas", 200)
    assert result["success"] is False
    assert result.get("code") == code
    assert SECRET not in json.dumps(result)
    if code is None:
        assert result["error"] == contracts.GENERIC_SNAPSHOT_FAILURE


def test_classified_native_target_prefixes_still_exist_in_the_editor():
    # A C# rewording would silently turn these causes back into the generic failure.
    root = Path(__file__).resolve().parents[2]
    source = (root / "MCPForUnity/Editor/Tools/ManageUGUI.cs").read_text(encoding="utf-8")
    for prefix, _code, _message in contracts._NATIVE_TARGET_FAILURES:
        assert f'"{prefix}' in source, prefix


@pytest.mark.asyncio
async def test_batched_captures_get_the_standalone_checks(monkeypatch):
    import importlib

    batch = importlib.import_module("services.tools.batch_execute")
    batch.invalidate_cached_max_commands()
    monkeypatch.setattr(batch.config, "transport_mode", "http")
    monkeypatch.setattr(batch.config, "http_remote_hosted", False)
    monkeypatch.setattr(batch, "get_unity_instance_from_context", AsyncMock(return_value=None))
    monkeypatch.setattr(batch, "authorize_remote_operation", AsyncMock(return_value=None))
    leaked = snapshot_v2()
    leaked["nodes"][0].update(
        text=SECRET, state={"input": {"redacted": True, "read_only": False, "password": True}}
    )
    good = snapshot_v2()
    native = [
        {
            "tool": "capture_ui_snapshot",
            "callSucceeded": True,
            "result": {"success": True, "data": good},
        },
        {
            "tool": "capture_ui_snapshot",
            "callSucceeded": True,
            "result": {"success": True, "data": leaked},
        },
        {
            "tool": "capture_ui_snapshot",
            "callSucceeded": False,
            "result": {
                "success": False,
                "error": "Target is ambiguous. Use a unique path: " + SECRET,
            },
        },
        {
            "tool": "read_console",
            "callSucceeded": True,
            "result": {"success": True, "data": SECRET},
        },
    ]

    async def send(_send_fn, _instance, command, params):
        if command == "get_editor_state":
            return {"success": True, "data": {"settings": {}}}
        return {
            "success": True,
            "message": "Batch execution completed.",
            "data": {
                "results": deepcopy(native),
                "outcomes": [
                    {"index": i, "state": "succeeded" if row["callSucceeded"] else "failed"}
                    for i, row in enumerate(native)
                ],
                "callSuccessCount": 3,
                "callFailureCount": 1,
            },
        }

    monkeypatch.setattr(batch, "send_with_unity_instance", send)
    commands = [
        {"tool": "capture_ui_snapshot", "params": {"framework": "ugui", "target": "Canvas"}}
        for _ in range(3)
    ] + [{"tool": "read_console", "params": {}}]
    reply = await batch.batch_execute(SimpleNamespace(), commands)
    batch.invalidate_cached_max_commands()
    results, outcomes = reply["data"]["results"], reply["data"]["outcomes"]
    assert results[0]["result"]["data"] == good
    assert results[1]["callSucceeded"] is False
    assert outcomes[1] == {"index": 1, "state": "failed", "reason": "result_validation_failed"}
    assert results[2]["result"] == {
        "success": False,
        "error": "UI snapshot target matches more than one object.",
        "code": "target_ambiguous",
    }
    assert SECRET not in json.dumps(results[:3])
    # Other tools keep their native result untouched.
    assert results[3] == native[3]
    assert (reply["data"]["callSuccessCount"], reply["data"]["callFailureCount"]) == (2, 2)
    assert reply["success"] is False and reply["error"] == "One or more commands failed."


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("tool", "action"),
    [
        ("manage_ugui", "diagnose_device_profiles"),
        ("manage_ugui", "diagnose_projection"),
        ("manage_ugui", "diagnose_text"),
        ("manage_ugui", "diagnose_raycast"),
        ("manage_ui", "diagnose"),
        ("ui_inspect", "DIAGNOSE"),
    ],
)
async def test_batch_refuses_reads_whose_replies_the_server_validates(monkeypatch, tool, action):
    import importlib

    batch = importlib.import_module("services.tools.batch_execute")
    send = AsyncMock()
    monkeypatch.setattr(batch, "send_with_unity_instance", send)
    commands = [
        {"tool": "read_console", "params": {}},
        {"tool": tool, "params": {"action": action, "target": "Canvas"}},
    ]
    with pytest.raises(ValueError, match="index 1 .*call it directly"):
        await batch.batch_execute(SimpleNamespace(), commands)
    send.assert_not_called()


def test_batch_member_checks_use_only_aligned_rows_and_hide_exception_text():
    from services.batch_member_checks import check_batch_members

    commands = [
        {"tool": "read_console", "params": {}},
        {"tool": "capture_ui_snapshot", "params": {"framework": "ugui", "target": "A"}},
    ]
    # A validation-failure envelope lists only failing members.
    envelope = {
        "success": False,
        "data": {
            "results": [{"tool": "read_console", "callSucceeded": False, "error": SECRET}],
            "outcomes": [{"index": 0}, {"index": 1}],
        },
    }
    assert check_batch_members(deepcopy(envelope), commands[::-1]) == envelope
    crashed = {
        "success": False,
        "data": {
            "results": [
                {"tool": "read_console", "callSucceeded": True, "result": {"success": True}},
                {"tool": "capture_ui_snapshot", "callSucceeded": False, "error": SECRET},
            ],
            "outcomes": [{"index": 0}, {"index": 1}],
        },
    }
    checked = check_batch_members(crashed, commands)
    assert checked["data"]["results"][1]["error"] == contracts.GENERIC_SNAPSHOT_FAILURE


def test_legacy_batch_uses_request_bound_capture_checks():
    from services.batch_member_checks import check_batch_members, direct_only_member

    assert direct_only_member("custom_inspection", {"action": {"name": "custom"}}) is None
    snapshot = snapshot_v2()
    for framework, limit, valid in (
        ("ugui", 200, True),
        ("uitoolkit", 200, False),
        ("ugui", 1, False),
    ):
        member = {
            "tool": "capture_ui_snapshot",
            "params": {"framework": framework, "max_nodes": limit},
        }
        row = {
            "tool": member["tool"],
            "callSucceeded": True,
            "result": {"success": True, "data": snapshot},
        }
        reply = check_batch_members({"success": True, "data": {"results": [row]}}, [member])
        assert reply["success"] is valid
        assert row["result"]["success"] is valid
        assert ("data" in row["result"]) is valid

    row = {
        "tool": "capture_ui_snapshot",
        "callSucceeded": True,
        "result": {"success": True, "data": snapshot},
    }
    reply = check_batch_members(
        {"success": True, "data": {"results": [row]}}, [{"tool": "read_console"}, member]
    )
    assert not reply["success"] and "data" not in row["result"]


def test_legacy_fail_fast_prefix_and_native_capture_budget():
    from services.batch_member_checks import check_batch_members

    member = {"tool": "capture_ui_snapshot", "params": {"framework": "ugui"}}
    row = {
        "tool": member["tool"],
        "callSucceeded": False,
        "result": {"success": False, "error": "Target is ambiguous."},
    }
    check_batch_members(
        {"success": False, "data": {"results": [row]}}, [member, {"tool": "read_console"}]
    )
    assert row["result"]["code"] == "target_ambiguous"
    for requested, observed, valid in [
        (None, 100, False),
        (None, 200, True),
        (" +200 ", 200, True),
        ("1_0", 10, False),
        ("200\0", 200, True),
        ("\u00a0200", 200, False),
    ]:
        member["params"]["maxNodes"] = requested
        snapshot = snapshot_v2()
        snapshot["max_nodes"] = observed
        row = {
            "tool": member["tool"],
            "callSucceeded": True,
            "result": {"success": True, "data": snapshot},
        }
        check_batch_members({"success": True, "data": {"results": [row]}}, [member])
        assert row["result"]["success"] is valid


@pytest.mark.parametrize("refresh_first", [False, True])
@pytest.mark.parametrize("requested, valid", [("200", True), ("100", False)])
def test_raw_capture_budget_is_independent_of_refresh_order(refresh_first, requested, valid):
    from services.batch_member_checks import check_raw_batch

    commands = [
        {"tool": "capture_ui_snapshot", "params": {"framework": "ugui", "max_nodes": requested}},
        {"tool": "refresh_unity", "params": {"compile_id": "a" * 32}},
    ]
    snapshot = {"success": True, "data": snapshot_v2()}
    refresh = {"success": True, "data": {"compilation_goal_satisfied": True}}
    rows = [
        {"tool": command["tool"], "callSucceeded": True, "result": result}
        for command, result in zip(commands, [snapshot, refresh], strict=True)
    ]
    capture_row = rows[0]
    if refresh_first:
        commands.reverse()
        rows.reverse()
    reply = {"status": "success", "result": {"success": True, "data": {"results": rows}}}
    check_raw_batch(reply, {"commands": commands})
    assert capture_row["result"]["success"] is valid
    assert refresh["data"]["compilation_goal_satisfied"] is False


def test_legacy_fail_fast_exception_retains_previous_capture_and_counts():
    from services.batch_member_checks import check_batch_members

    commands = [
        {"tool": "capture_ui_snapshot", "params": {"framework": "ugui"}},
        {"tool": "custom"},
        {"tool": "read_console"},
    ]
    capture = {"success": True, "data": snapshot_v2()}
    rows = [
        {"tool": "capture_ui_snapshot", "callSucceeded": True, "result": capture},
        {"tool": "custom", "callSucceeded": False, "error": "handler exception"},
    ]
    reply = {
        "success": False,
        "error": "One or more commands failed.",
        "data": {"results": rows, "callSuccessCount": 1, "callFailureCount": 1},
    }
    check_batch_members(reply, commands)
    assert rows[0]["result"]["data"] == capture["data"]
    assert (reply["data"]["callSuccessCount"], reply["data"]["callFailureCount"]) == (1, 1)


def test_aligned_not_executed_capture_preserves_native_admission_explanation():
    from services.batch_member_checks import check_batch_members

    row = {
        "tool": "capture_ui_snapshot",
        "callSucceeded": False,
        "notExecuted": True,
        "result": {"success": False, "error": "blocked during compilation"},
    }
    check_batch_members(
        {
            "success": False,
            "data": {
                "results": [row],
                "outcomes": [{"index": 0, "state": "not_run", "reason": "editor_compiling"}],
            },
        },
        [{"tool": "capture_ui_snapshot"}],
    )
    assert row["result"] == {
        "success": False,
        "error": "Native command was not started: editor_compiling",
    }

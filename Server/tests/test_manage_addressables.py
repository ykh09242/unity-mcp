"""Dedicated Addressables admission and wire contracts."""

import asyncio
import importlib
import importlib.util
import os
from pathlib import Path
import subprocess
import sys
import textwrap
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

REV = "addr1:" + "a" * 64
SETTINGS = "Assets/Owned/Settings.asset"


def test_addressables_tool_exists():
    assert importlib.util.find_spec("services.tools.manage_addressables") is not None, (
        "SPEC15 dedicated Addressables tool is missing."
    )


@pytest.fixture
def wire(monkeypatch):
    if importlib.util.find_spec("services.tools.manage_addressables") is None:
        pytest.skip("Addressables implementation is not present yet.")
    module = importlib.import_module("services.tools.manage_addressables")
    send = AsyncMock(return_value={"success": True, "data": {"revision": REV}})
    context = AsyncMock(return_value="owned")
    monkeypatch.setattr(module, "send_with_unity_instance", send)
    monkeypatch.setattr(module, "get_unity_instance_from_context", context)
    return module, send, context


def invoke(wire, **kwargs):
    return asyncio.run(wire[0].manage_addressables(SimpleNamespace(), **kwargs))


def test_large_group_membership_is_paged_by_exact_group(wire):
    group = "a" * 32
    query = dict(action="inspect", settings_path=SETTINGS, group_guid=group)
    for options in ({}, {"section": "entries", "page_number": 2, "expected_revision": REV}):
        assert invoke(wire, **query, **options)["success"]
        assert wire[1].await_args.args[3]["group_guid"] == group
    wire[1].reset_mock()
    for section in ("groups", "profiles"):
        assert not invoke(wire, **query, section=section)["success"]
    assert not invoke(wire, **{**query, "group_guid": "bad"})["success"]
    wire[1].assert_not_awaited()


def test_prefab_public_handle_requires_receipt_and_isolates_owner_target_and_server(wire):
    from services.execution_receipt_context import execution_owner
    from services.execution_receipt_identity import ReceiptOptions, ReceiptScope
    from transport.execution_receipts import ExecutionReceipts, PreparedExecution

    operation_id = "d" * 32
    options = {"action": "register_prefab", "operation_id": operation_id}
    assert invoke(wire, **options)["success"] is False
    wire[1].assert_not_awaited()
    runtime = ExecutionReceipts(None)

    def observed(owner, project, server=runtime):
        prepared = PreparedExecution(
            server,
            SimpleNamespace(scope=ReceiptScope(owner, project)),
            ReceiptOptions("1" * 32, project),
            None,
            frozenset(),
            None,
        )
        token = execution_owner.set(prepared)
        try:
            assert invoke(wire, **options)["success"]
            sent = wire[1].await_args.args[3]
            assert set(sent) == {"action", "checkpoint"}
            assert sent["action"] == options["action"]
            assert sent["checkpoint"] != operation_id
            return sent["checkpoint"]
        finally:
            execution_owner.reset(token)

    key = observed("one", "a" * 16)
    assert key == observed("one", "a" * 16)
    assert key != observed("two", "a" * 16)
    assert key != observed("one", "b" * 16)
    assert key != observed("one", "a" * 16, ExecutionReceipts(None))


def test_prefab_recovery_cannot_supply_replacement_intent_or_private_checkpoint(wire):
    from services.addressable_prefab import prefab_parameters

    for extra in ({"checkpoint": "b" * 64}, {"prefab_path": "Assets/Other.prefab"}):
        with pytest.raises(ValueError, match="exactly"):
            prefab_parameters({"action": "register_prefab", "operation_id": "a" * 32, **extra})
    assert invoke(wire, action="create_prefab", operation_id="invalid")["success"] is False
    wire[1].assert_not_awaited()


def test_reconcile_and_approve_derive_both_checkpoint_keys_from_current_receipt(wire):
    from services.execution_receipt_context import execution_owner

    targets = {"d" * 32: "9" * 64, "e" * 32: "8" * 64}
    owner = SimpleNamespace(prefab_checkpoint=targets.__getitem__)
    old, fresh = targets
    observed = "c" * 64
    request = {
        "action": "replan_prefab",
        "operation_id": fresh,
        "previous_operation_id": old,
        "expected_observation": observed,
    }
    assert not invoke(wire, **request)["success"]
    assert not invoke(wire, action="reconcile_prefab", operation_id=old)["success"]
    token = execution_owner.set(owner)
    try:
        for overrides in (
            {"operation_id": old},
            {"previous_operation_id": targets[old]},
            {"expected_observation": "bad"},
            {"prefab_path": "Assets/Unapproved.prefab"},
        ):
            assert not invoke(wire, **(request | overrides))["success"]
        wire[1].assert_not_awaited()
        assert invoke(wire, action="reconcile_prefab", operation_id=old)["success"]
        assert wire[1].await_args.args[3] == {
            "action": "reconcile_prefab",
            "checkpoint": targets[old],
        }
        assert invoke(wire, **request)["success"]
        assert wire[1].await_args.args[3] == {
            "action": "replan_prefab",
            "checkpoint": targets[fresh],
            "previous_checkpoint": targets[old],
            "expected_observation": observed,
        }
    finally:
        execution_owner.reset(token)


@pytest.mark.parametrize(
    "action,extra",
    [
        ("inspect", {"section": "groups"}),
        ("preflight", {}),
        (
            "set_address",
            {"entry_guid": "b" * 32, "address": "owned/address", "expected_revision": REV},
        ),
        ("move_entry", {"entry_guid": "b" * 32, "group_guid": "c" * 32, "expected_revision": REV}),
        (
            "preview_registration",
            {"entry_guid": "b" * 32, "group_guid": "c" * 32, "asset_path": "Assets/Logo.png"},
        ),
        (
            "register_existing",
            {
                "entry_guid": "b" * 32,
                "group_guid": "c" * 32,
                "asset_path": "Assets/Logo.png",
                "expected_revision": REV,
                "address": "logo",
            },
        ),
        (
            "set_profile_value",
            {
                "profile_id": "c" * 32,
                "variable_name": "Local.BuildPath",
                "value": "Library/Owned",
                "expected_revision": REV,
            },
        ),
    ],
)
def test_explicit_settings_actions_exact_wire(wire, action, extra):
    assert invoke(wire, action=action, settings_path=SETTINGS, **extra)["success"]
    assert wire[1].await_args.args[3] == {
        "action": action,
        "settings_path": SETTINGS,
        "page_number": 1,
        "page_size": 50,
        **extra,
    }


@pytest.mark.parametrize(
    "extra",
    [
        {"settings_path": "../Settings.asset"},
        {"settings_path": "/absolute"},
        {"page_size": True},
        {"page_size": 101},
        {"page_number": 0},
        {"page_number": 2},
        {"section": "all"},
        {"layout_path": "Library/secret.json"},
    ],
)
def test_invalid_read_refused_before_io(wire, extra):
    args = {"action": "inspect", "settings_path": SETTINGS}
    args.update(extra)
    assert invoke(wire, **args)["success"] is False
    wire[1].assert_not_awaited()
    wire[2].assert_not_awaited()


@pytest.mark.parametrize(
    "action,extra",
    [
        ("set_address", {"entry_guid": "b" * 32, "address": ""}),
        ("set_address", {"entry_guid": "bad", "address": "new"}),
        ("set_address", {"entry_guid": "b" * 32, "address": "[bad]", "expected_revision": REV}),
        ("move_entry", {"entry_guid": "b" * 32, "group_guid": "bad"}),
        (
            "preview_registration",
            {"entry_guid": "b" * 32, "group_guid": "c" * 32, "asset_path": "Assets/../Other.asset"},
        ),
        (
            "register_existing",
            {"entry_guid": "b" * 32, "group_guid": "c" * 32, "asset_path": "Assets/Existing.asset"},
        ),
        (
            "set_profile_value",
            {"profile_id": "c" * 32, "variable_name": "x", "value": "new", "expected_revision": ""},
        ),
    ],
)
def test_invalid_authoring_refused_before_io(wire, action, extra):
    assert invoke(wire, action=action, settings_path=SETTINGS, **extra)["success"] is False
    wire[1].assert_not_awaited()


@pytest.mark.parametrize("directory", ["BuildReports", "buildReports"])
def test_layout_is_explicit_read_only_report_path(wire, directory):
    assert invoke(
        wire,
        action="analyze_layout",
        layout_path=f"Library/com.unity.addressables/{directory}/buildlayout_owned.json",
    )["success"]
    assert wire[1].await_args.args[3]["action"] == "analyze_layout"
    wire[1].reset_mock()
    assert invoke(wire, action="build", settings_path=SETTINGS)["success"] is False
    wire[1].assert_not_awaited()


def test_registered_addressables_sdk_wire_and_strict_pages():
    code = textwrap.dedent("""
        import asyncio, importlib
        from unittest.mock import AsyncMock
        from fastmcp import FastMCP, Client
        from fastmcp.exceptions import ToolError
        from core.logging_decorator import log_execution
        from core.telemetry_decorator import telemetry_tool
        module = importlib.import_module("services.tools.manage_addressables")
        sent = []
        contexts = []
        async def context(ctx):
            contexts.append(True)
            return "owned"
        async def send(fn, instance, command, args):
            assert command == "manage_addressables" and instance in {"owned", "Owned@0123456789abcdef"}
            sent.append(args)
            return {"success": True, "data": {"total": 2}}
        module.get_unity_instance_from_context = context
        module.send_with_unity_instance = send
        server = FastMCP("addressables-contract")
        wrapped = log_execution("manage_addressables", "Tool")(module.manage_addressables)
        server.tool(name="manage_addressables")(telemetry_tool("manage_addressables")(wrapped))
        async def main():
            for mode in ("2026-07-28", "legacy"):
                async with Client(server, mode=mode) as client:
                    args = {"action": "set_address", "settings_path": "Assets/Owned/Settings.asset",
                            "entry_guid": "b" * 32, "address": "owned/address", "expected_revision": "addr1:" + "a" * 64}
                    result = await client.call_tool("manage_addressables", args)
                    assert result.structured_content["data"]["total"] == 2
                    assert sent[-1] == {**args, "page_number": 1, "page_size": 50}
                    before = (len(sent), len(contexts))
                    for invalid in (True, "10", 1.5):
                        try:
                            await client.call_tool("manage_addressables", {"action": "inspect", "settings_path": "Assets/Owned/Settings.asset", "page_size": invalid})
                        except ToolError:
                            pass
                        else:
                            raise AssertionError("Page scalar was coerced")
                    result = await client.call_tool("manage_addressables", {"action": "analyze_layout", "layout_path": "Library/secret.json"})
                    assert result.structured_content["success"] is False
                    assert before == (len(sent), len(contexts))
                    module.get_unity_instance_from_context = AsyncMock(return_value="Owned@0123456789abcdef")
                    opened = await client.call_tool("manage_addressables", {"action":"open_snapshot", "settings_path": args["settings_path"]})
                    assert opened.structured_content["success"]
                    owner = sent[-1]["snapshot_owner"]
                    handle = {"settings_path": args["settings_path"], "snapshot_id":"b"*32, "expected_revision":args["expected_revision"]}
                    for action, extra in [("read_snapshot",{"snapshot_offset":0}),("close_snapshot",{})]:
                        result = await client.call_tool("manage_addressables", {"action":action, **handle, **extra})
                        assert result.structured_content["success"]
                        assert sent[-1]["snapshot_owner"] == owner
                    assert len(owner) == 64
                    module.get_unity_instance_from_context = context
            print("registered addressables contracts passed")
        asyncio.run(main())
    """)
    result = subprocess.run(
        [sys.executable, "-B", "-c", code],
        capture_output=True,
        text=True,
        timeout=30,
        env={
            **os.environ,
            "UNITY_MCP_DISABLE_TELEMETRY": "true",
            "PYTHONPATH": str(Path(__file__).resolve().parents[1] / "src"),
        },
    )
    assert result.returncode == 0, result.stdout + result.stderr
    assert "registered addressables contracts passed" in result.stdout

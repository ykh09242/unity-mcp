import importlib
from copy import deepcopy
from unittest.mock import AsyncMock, Mock

import pytest

from models.models import MCPResponse
from tests.batch_fixtures import successful_batch


@pytest.fixture
def batch_module(monkeypatch):
    module = importlib.import_module("services.tools.batch_execute")
    module.invalidate_cached_max_commands()
    monkeypatch.setattr(module.config, "transport_mode", "http")
    monkeypatch.setattr(module.config, "http_remote_hosted", False)
    monkeypatch.setattr(
        module,
        "get_unity_instance_from_context",
        AsyncMock(
            side_effect=lambda ctx: ctx.instance,
        ),
    )
    yield module
    module.invalidate_cached_max_commands()


@pytest.mark.asyncio
async def test_large_batch_honors_selected_editor_capacity(batch_module, monkeypatch):
    sends, _ = install_editor(monkeypatch, batch_module, {"A@hash-a": 500})
    result = await batch_module.batch_execute(Context("A@hash-a"), [{"tool": "read_console"}] * 300)
    assert result["success"] is True
    assert len(sends[-1][2]["commands"]) == 300


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("distinct_scripts", "verification", "admitted"),
    [(256, "scripts", True), (257, "scripts", False), (257, "off", True)],
)
async def test_script_verification_capacity_precedes_writes(
    batch_module, monkeypatch, distinct_scripts, verification, admitted
):
    sends, _ = install_editor(monkeypatch, batch_module, {"A@hash-a": 1000})
    commands = [
        {"tool": "manage_script", "params": {"action": "Update", "name": f"Script{i}"}}
        for i in range(distinct_scripts)
    ]
    commands.extend(
        [
            {"tool": "manage_script", "params": {"action": "delete", "name": "Script0"}},
            {
                "tool": "manage_script",
                "params": {
                    "action": "edit",
                    "name": "Script0",
                    # A matching .cs suffix also denotes a genuine directory and
                    # consumes a separate verification slot until native resolution.
                    "path": "Assets/Scripts",
                },
            },
            {"tool": "manage_script", "params": {"action": "read", "name": "Other"}},
        ]
    )
    if admitted:
        await batch_module.batch_execute(Context("A@hash-a"), commands, verification=verification)
        assert sends[-1][1] == "batch_execute"
    else:
        with pytest.raises(ValueError, match="256 distinct script"):
            await batch_module.batch_execute(
                Context("A@hash-a"), commands, verification=verification
            )
        assert sends == []


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("first", "second"),
    [
        (("Runner", "Scripts"), ("Runner", "Assets/scripts")),
        (("Runner", "Scripts"), ("runner", "Scripts")),
        (("Runner", "Assets/Scripts/Runner.cs"), ("runner", r"Assets\Scripts\runner.cs")),
        (("Runner", "Scripts"), ("runner", r"Scripts\runner.cs")),
        (("Runner", "Scripts"), ("Runner", "C:/Project/Assets/scripts/Runner.cs")),
        (("Runner", "C:/Project/Assets/./Scripts"), ("Runner", "scripts")),
        (("Runner", "/project/Assets/tmp/../Scripts"), ("Runner", "scripts")),
    ],
)
async def test_case_ambiguous_script_verification_precedes_writes(
    batch_module, monkeypatch, first, second
):
    sends, _ = install_editor(monkeypatch, batch_module, {"A@hash-a": 1000})
    commands = [
        {"tool": "manage_script", "params": {"action": "update", "name": name, "path": path}}
        for name, path in (first, second)
    ]
    with pytest.raises(ValueError, match="differ only in case"):
        await batch_module.batch_execute(Context("A@hash-a"), commands, verification="scripts")
    assert sends == []


@pytest.mark.asyncio
async def test_distinct_legacy_parent_is_not_a_case_alias(batch_module, monkeypatch):
    sends, _ = install_editor(monkeypatch, batch_module, {"A@hash-a": 1000})
    commands = [
        {"tool": "manage_script", "params": {"action": "update", "name": n, "path": p}}
        for n, p in (("Runner", "Scripts"), ("runner", r"Other\runner.cs"))
    ]
    await batch_module.batch_execute(Context("A@hash-a"), commands, verification="scripts")
    assert sends[-1][1] == "batch_execute"


@pytest.mark.asyncio
async def test_verified_multi_target_batch_rejects_drive_relative_editor_paths(
    batch_module, monkeypatch
):
    sends, _ = install_editor(monkeypatch, batch_module, {"A@hash-a": 1000})
    commands = [
        {"tool": "manage_script", "params": {"action": "update", "name": "Runner", "path": path}}
        for path in ("Scripts", "C:Scripts")
    ]
    with pytest.raises(ValueError, match="project-relative or full absolute path"):
        await batch_module.batch_execute(Context("A@hash-a"), commands, verification="scripts")
    assert sends == []


class Context:
    def __init__(self, instance, user="user-a"):
        self.instance = instance
        self.get_state = AsyncMock(
            side_effect=lambda key: {
                "user_id": user,
                "unity_session_id": "owned-session:" + str(instance),
            }.get(key)
        )


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "options",
    [
        {"parallel": 1},
        {"fail_fast": 0},
        {"parallel": "yes"},
        {"max_parallelism": True},
        {"max_parallelism": 1.5},
        {"max_parallelism": "1.9"},
    ],
)
async def test_invalid_batch_scalars_fail_before_editor_lookup(batch_module, monkeypatch, options):
    sends, _ = install_editor(monkeypatch, batch_module, {"A@hash-a": 3})
    with pytest.raises(ValueError):
        await batch_module.batch_execute(Context("A@hash-a"), [{"tool": "read_console"}], **options)
    assert sends == []


@pytest.mark.asyncio
async def test_batch_preserves_false_zero_and_native_command_parameter_keys(
    batch_module, monkeypatch
):
    sends, _ = install_editor(monkeypatch, batch_module, {"A@hash-a": 3})
    commands = [
        {
            "tool": "manage_gameobject",
            "params": {
                "set_active": False,
                "searchMethod": None,
                "layer": 0,
                "properties": {"field_name_": None, "fieldName": 1},
            },
        }
    ]
    expected_commands = deepcopy(commands)
    await batch_module.batch_execute(
        Context("A@hash-a"), commands, parallel=False, fail_fast=False, max_parallelism=0
    )
    assert sends[-1][2] == {
        "commands": expected_commands,
        "parallel": False,
        "failFast": False,
        "maxParallelism": 0,
    }


def install_editor(monkeypatch, module, limits):
    sends = []
    resource_calls = []

    async def resource(ctx):
        resource_calls.append(ctx.instance)
        return MCPResponse(
            success=True, data={"settings": {"batch_execute_max_commands": limits[ctx.instance]}}
        )

    async def send(_send_fn, instance, command, params):
        sends.append((instance, command, params))
        if command == "get_editor_state":
            return {
                "success": True,
                "data": {"settings": {"batch_execute_max_commands": limits[instance]}},
            }
        reply = successful_batch(params["commands"])
        reply["data"]["executed"] = len(params["commands"])
        return reply

    monkeypatch.setattr("services.resources.editor_state.get_editor_state", resource)
    monkeypatch.setattr(module, "send_with_unity_instance", send)
    return sends, resource_calls


@pytest.mark.asyncio
async def test_batch_limits_follow_selected_unity_instance(batch_module, monkeypatch):
    sends, _ = install_editor(monkeypatch, batch_module, {"A@hash-a": 1, "B@hash-b": 3})
    command = {"tool": "read_console", "params": {}}
    await batch_module.batch_execute(Context("A@hash-a"), [command])

    result = await batch_module.batch_execute(Context("B@hash-b"), [command] * 3)

    assert result["success"] is True
    assert sends[-1][0] == "B@hash-b"


@pytest.mark.asyncio
async def test_batch_limit_cache_refreshes_after_settings_change(batch_module, monkeypatch):
    now = [0.0]
    monkeypatch.setattr(batch_module, "time", Mock(monotonic=lambda: now[0]), raising=False)
    limits = {"A@hash-a": 1}
    install_editor(monkeypatch, batch_module, limits)
    command = {"tool": "read_console"}
    ctx = Context("A@hash-a")
    await batch_module.batch_execute(ctx, [command])
    limits[ctx.instance] = 2
    now[0] = 60.0

    result = await batch_module.batch_execute(ctx, [command, command])

    assert result["success"] is True


@pytest.mark.asyncio
async def test_batch_limit_lookup_avoids_enriched_resource_and_reuses_cached_state(
    batch_module, monkeypatch
):
    sends, resource_calls = install_editor(monkeypatch, batch_module, {"A@hash-a": 3})
    ctx = Context("A@hash-a")
    await batch_module.batch_execute(ctx, [{"tool": "read_console"}])
    await batch_module.batch_execute(ctx, [{"tool": "read_console"}])

    assert resource_calls == []
    assert [command for _, command, _ in sends] == [
        "get_editor_state",
        "batch_execute",
        "batch_execute",
    ]


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "commands",
    [
        [],
        [None],
        [{"tool": "read_console", "params": []}],
        [{"tool": "read_console", "params": {"unity_instance": "B"}}],
        [{"tool": "read_console", "params": {"unityInstance": "B"}}],
        [{"tool": "read_console", "params": {"action_": "clear"}}],
        [{"tool": "execute_code", "params": {"action": "get_history", "action_": "execute"}}],
        [{"tool": "execute_code", "params": {"action_": "execute", "action": "get_history"}}],
        [{"tool": "manage_ui", "params": {"action": "patch_source", "preview_": False}}],
        [{"tool": "read_console", "params": {"page_size": 1, "pageSize": 2}}],
        [{"tool": "read_console", "params": {"pageSize": 2, "page_size": 1}}],
        [{"tool": "read_console", "params": {"page__size": 1}}],
        [{"tool": "manage_animation", "params": {"runtime_only": True, "runtime_Only": False}}],
    ],
)
async def test_invalid_batch_commands_are_rejected_before_any_unity_request(
    batch_module, monkeypatch, commands
):
    sends, resource_calls = install_editor(monkeypatch, batch_module, {"A@hash-a": 3})

    with pytest.raises(ValueError):
        await batch_module.batch_execute(Context("A@hash-a"), commands)

    assert sends == []
    assert resource_calls == []


@pytest.mark.asyncio
async def test_batch_limit_cache_is_isolated_between_users(batch_module, monkeypatch):
    limits = {"A@hash-a": 1}
    sends, _ = install_editor(monkeypatch, batch_module, limits)
    await batch_module.batch_execute(Context("A@hash-a", "user-a"), [{"tool": "read_console"}])
    limits["A@hash-a"] = 3

    result = await batch_module.batch_execute(
        Context("A@hash-a", "user-b"), [{"tool": "read_console"}] * 3
    )

    assert result["success"] is True
    assert sum(command == "get_editor_state" for _, command, _ in sends) == 2


@pytest.mark.asyncio
@pytest.mark.parametrize("invalid_limit", [True, False, 0, -1, 1001, "3", None])
async def test_malformed_editor_batch_limits_defer_to_editor(
    batch_module, monkeypatch, invalid_limit
):
    install_editor(monkeypatch, batch_module, {"A@hash-a": invalid_limit})
    result = await batch_module.batch_execute(Context("A@hash-a"), [{"tool": "read_console"}] * 101)
    assert result["success"] is True


@pytest.mark.asyncio
async def test_batch_over_observed_editor_limit_is_rejected_before_dispatch(
    batch_module, monkeypatch
):
    sends, _ = install_editor(monkeypatch, batch_module, {"A@hash-a": 2})
    with pytest.raises(ValueError, match="supports up to 2"):
        await batch_module.batch_execute(Context("A@hash-a"), [{"tool": "read_console"}] * 3)
    assert [command for _, command, _ in sends] == ["get_editor_state"]


@pytest.mark.asyncio
async def test_unresolved_instance_is_not_cached(batch_module, monkeypatch):
    limits = {None: 1}
    sends, _ = install_editor(monkeypatch, batch_module, limits)
    ctx = Context(None)
    await batch_module.batch_execute(ctx, [{"tool": "read_console"}])
    limits[None] = 2
    result = await batch_module.batch_execute(ctx, [{"tool": "read_console"}] * 2)
    assert result["success"] is True
    assert sum(command == "get_editor_state" for _, command, _ in sends) == 2


@pytest.mark.asyncio
async def test_batch_limit_cache_has_bounded_capacity(batch_module, monkeypatch):
    limits = {f"Project@hash-{i}": 3 for i in range(129)}
    sends, _ = install_editor(monkeypatch, batch_module, limits)
    for instance in limits:
        await batch_module.batch_execute(Context(instance), [{"tool": "read_console"}])
    assert len(batch_module._cached_max_commands) == 128
    await batch_module.batch_execute(Context("Project@hash-0"), [{"tool": "read_console"}])
    assert sum(command == "get_editor_state" for _, command, _ in sends) == 130


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "native_reply",
    [
        {"success": False, "error": "Unknown or unsupported command type: batch_validate"},
        {"success": False, "error": "Other failure", "code": "recovery_required"},
        {"success": False, "error": "Native operation is busy", "code": "unknown_code"},
        {"success": True, "data": {"executed": 1}},
        {"success": True, "data": {"validation": {"contractVersion": True, "validateOnly": True}}},
        {"success": True, "data": {"validation": {"contractVersion": 1, "validateOnly": "true"}}},
    ],
)
async def test_preview_old_or_malformed_peer_never_falls_back_to_execution(
    batch_module, monkeypatch, native_reply
):
    sends = []

    async def limit(ctx, instance):
        return 25

    async def send(fn, instance, command, params):
        sends.append((command, params))
        return native_reply

    monkeypatch.setattr(batch_module, "_get_max_commands_from_editor_state", limit)
    monkeypatch.setattr(batch_module, "send_with_unity_instance", send)
    commands = [{"tool": "manage_gameobject", "params": {"action": "create", "name": "Preview"}}]
    result = await batch_module.batch_execute(Context("A@hash-a"), commands, validate_only=True)
    assert result["success"] is False
    assert result["data"]["reason"] == "batch_validation_unavailable"
    assert sends == [("batch_validate", {"commands": commands})]


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("scope", "peer_scope", "change"),
    [
        ("action_names", "action_names", None),
        ("targets", "targets", None),
        ("targets", "action_names", None),
        ("action_names", "targets", None),
        ("action_names", "action_names", "missing_outcomes"),
        ("targets", "action_names", "missing_outcomes"),
        ("targets", "action_names", "wrong_tool"),
        ("targets", "action_names", "mixed_reasons"),
        ("targets", "targets", "attempted"),
        ("action_names", "action_names", "attempted"),
        ("targets", "targets", "executed"),
        ("targets", "action_names", "failed_execution"),
        ("targets", "action_names", "exception"),
        ("targets", "action_names", "wrong_result_tool"),
        ("targets", "action_names", "repeated_result"),
        ("targets", "action_names", "excess_results"),
        ("targets", "action_names", "reversed_results"),
        ("targets", "action_names", "missing_legacy_counts"),
        ("targets", "action_names", "orphaned_legacy_counts"),
        ("targets", "action_names", "group_error_without_details"),
        ("targets", "action_names", "execution_error_with_details"),
        ("targets", "action_names", "cap_error_with_details"),
        ("action_names", "action_names", "configured_cap"),
        ("targets", "action_names", "configured_cap"),
        ("targets", "targets", "configured_cap"),
        ("targets", "action_names", "zero_cap"),
        ("targets", "action_names", "equal_cap"),
        ("targets", "action_names", "higher_cap"),
        ("targets", "action_names", "wrong_hard_cap"),
        ("targets", "targets", "boolean_count"),
        ("targets", "targets", "guard"),
        ("targets", "targets", "snapshot"),
    ],
)
async def test_preview_preserves_only_exact_native_envelope_rejections(
    batch_module, monkeypatch, scope, peer_scope, change
):
    commands = [
        {"tool": "manage_gameobject", "params": {"action": "create", "name": "Preview"}},
        {"tool": "manage_addressables", "params": {"action": "preview_prefab"}},
        {"tool": "MANAGE_ADDRESSABLES", "params": {"action": "CREATE_PREFAB"}},
    ]
    if change == "group_error_without_details":
        commands = [{"tool": "read_console", "params": {}}]
    outcomes = [
        {
            "index": index,
            "tool": command["tool"],
            "toolTruncated": False,
            "reason": "invalid_batch",
            "state": "not_run",
        }
        for index, command in enumerate(commands)
    ]
    reply = {
        "success": False,
        "error": "One or more commands failed validation.",
        "data": {
            "results": [
                {
                    "tool": command["tool"],
                    "callSucceeded": False,
                    "error": "Each prefab workflow step requires its own receipt and project binding.",
                }
                for command in commands[1:]
            ],
            "callSuccessCount": 0,
            "callFailureCount": 2,
            "parallelRequested": False,
            "parallelApplied": False,
            "maxParallelism": None,
            "outcomes": outcomes,
            "requestedCount": len(commands),
            "attemptedCount": 0,
            "notRunCount": len(commands),
            "executionStatus": "not_started",
            "rollbackPerformed": False,
            "validation": {
                "contractVersion": 1,
                "validateOnly": True,
                "scope": peer_scope,
                "complete": True,
                "valid": False,
                "items": [
                    {
                        **{key: value for key, value in row.items() if key != "state"},
                        "status": "rejected",
                    }
                    for row in outcomes
                ],
            },
        },
    }
    data = reply["data"]
    if change == "snapshot":
        from services.batch_preview_receipt import _invalid_batch_preview_is_exact

        commands[1]["params"]["action"] = "open_snapshot"
        data["results"][0]["error"] = (
            "Addressables snapshots require individual owner-scoped requests."
        )
        assert _invalid_batch_preview_is_exact(
            reply["error"], data, data["validation"]["items"], commands
        )
        return
    elif change == "missing_outcomes":
        del data["outcomes"]
    elif change == "wrong_tool":
        outcomes[0]["tool"] = commands[1]["tool"]
    elif change == "mixed_reasons":
        data["validation"]["items"][0]["reason"] = "unsupported_action"
    elif change == "attempted":
        outcomes[0]["state"] = "failed"
        data.update(executionStatus="complete", attemptedCount=1, notRunCount=1)
    elif change == "executed":
        data["results"][0]["callSucceeded"] = True
        data["callSuccessCount"] = 1
    elif change == "failed_execution":
        first = data["results"][0]
        del first["error"]
        first["result"] = {"success": False, "error": "Native handler rejected the operation."}
    elif change == "exception":
        data["results"][0]["error"] = "Native handler threw an exception."
    elif change == "wrong_result_tool":
        data["results"][0]["tool"] = "manage_gameobject"
    elif change == "repeated_result":
        data["results"][1] = dict(data["results"][0])
    elif change == "excess_results":
        data["results"].extend((dict(data["results"][0]), dict(data["results"][1])))
        data["callFailureCount"] = 4
    elif change == "reversed_results":
        data["results"].reverse()
    elif change == "missing_legacy_counts":
        del data["callSuccessCount"]
    elif change == "orphaned_legacy_counts":
        del data["results"]
        data["callFailureCount"] = 0
    elif change == "execution_error_with_details":
        reply["error"] = "One or more commands failed."
    elif change == "cap_error_with_details":
        reply["error"] = (
            "A maximum of 2 commands are allowed per batch (configurable in MCP Tools window, hard max 1000)."
        )
    elif change in {
        "configured_cap",
        "group_error_without_details",
        "zero_cap",
        "equal_cap",
        "higher_cap",
        "wrong_hard_cap",
    }:
        cap = {"zero_cap": 0, "equal_cap": 3, "higher_cap": 4}.get(change, 2)
        hard_cap = 1001 if change == "wrong_hard_cap" else 1000
        if change != "group_error_without_details":
            reply["error"] = (
                f"A maximum of {cap} commands are allowed per batch (configurable in MCP Tools window, hard max {hard_cap})."
            )
        for key in (
            "results",
            "callSuccessCount",
            "callFailureCount",
            "parallelRequested",
            "parallelApplied",
            "maxParallelism",
        ):
            del data[key]
    elif change == "boolean_count":
        data["attemptedCount"] = False
    elif change == "guard":
        data["preview"] = {}
    reply["code"] = reply["error"]

    send = AsyncMock(return_value=reply)
    monkeypatch.setattr(
        batch_module, "_get_max_commands_from_editor_state", AsyncMock(return_value=None)
    )
    monkeypatch.setattr(batch_module, "send_with_unity_instance", send)
    result = await batch_module.batch_execute(
        Context("A@hash-a"), commands, validate_only=True, preview_scope=scope
    )

    assert send.await_count == 1
    assert send.await_args.args[2] == "batch_validate"
    if change in (None, "configured_cap") and (scope, peer_scope) != ("action_names", "targets"):
        assert result["error"] == reply["error"]
        assert result["data"]["executionStatus"] == "not_started"
        assert result["data"]["attemptedCount"] == 0
        assert [row["reason"] for row in result["data"]["validation"]["items"]] == [
            "invalid_batch"
        ] * 3
    else:
        assert result["error"] == "batch_validation_unavailable"


@pytest.mark.asyncio
@pytest.mark.parametrize("action", ["open_snapshot", "read_snapshot", "close_snapshot"])
async def test_snapshot_members_cannot_reach_an_older_editor(batch_module, monkeypatch, action):
    from services.batch_member_checks import prepare_raw_command

    commands = [
        {"tool": "manage_gameobject", "params": {"action": "create", "name": "never"}},
        {"tool": "MANAGE_ADDRESSABLES", "params": {"action": action.upper()}},
    ]
    send = AsyncMock()
    monkeypatch.setattr(batch_module, "send_with_unity_instance", send)
    for validate in (True, False):
        with pytest.raises(ValueError, match="directly"):
            await batch_module.batch_execute(Context("Owned@123"), commands, validate_only=validate)
    send.assert_not_awaited()
    for tool in ("batch_execute", "batch_validate", "batch_apply_preview"):
        with pytest.raises(ValueError, match="directly"):
            prepare_raw_command(tool, {"commands": commands})


@pytest.mark.asyncio
@pytest.mark.parametrize("scope", ["action_names", "targets"])
async def test_preview_preserves_native_busy_reason_without_replay(
    batch_module, monkeypatch, scope
):
    from unittest.mock import AsyncMock
    from models.unity_response import normalize_unity_response

    reply = normalize_unity_response(
        {
            "status": "error",
            "error": "Native operation is busy",
            "code": "recovery_required",
            "data": {
                "native_coordination": {
                    "blocked": True,
                    "reason": "recovery_required",
                    "retryable": False,
                }
            },
        }
    )
    send = AsyncMock(return_value=reply)
    monkeypatch.setattr(
        batch_module, "_get_max_commands_from_editor_state", AsyncMock(return_value=25)
    )
    monkeypatch.setattr(batch_module, "send_with_unity_instance", send)
    result = await batch_module.batch_execute(
        Context("A@hash-a"), [{"tool": "ping"}], validate_only=True, preview_scope=scope
    )
    assert result == reply
    assert send.await_count == 1
    assert send.await_args.args[2] == "batch_validate"


@pytest.mark.asyncio
@pytest.mark.parametrize("bad", [None, "true", 0, 1, [], {}])
async def test_direct_preview_nonboolean_refuses_before_any_lookup(batch_module, monkeypatch, bad):
    async def forbidden(*args, **kwargs):
        raise AssertionError("Invalid preview flag reached routing")

    monkeypatch.setattr(batch_module, "get_unity_instance_from_context", forbidden)
    with pytest.raises(ValueError, match="validate_only"):
        await batch_module.batch_execute(Context("A@hash-a"), [{"tool": "ping"}], validate_only=bad)


@pytest.mark.parametrize(
    "change", ["row_count", "index_bool", "wrong_tool", "reason_graph", "false_valid", "scope"]
)
def test_preview_receipt_rejects_inexact_native_rows(batch_module, change):
    reply = {
        "success": True,
        "data": {
            "validation": {
                "contractVersion": 1,
                "validateOnly": True,
                "scope": "action_names",
                "complete": True,
                "valid": True,
                "items": [
                    {
                        "index": 0,
                        "tool": "manage_components",
                        "toolTruncated": False,
                        "status": "valid",
                        "reason": "ok",
                    }
                ],
            }
        },
    }
    validation = reply["data"]["validation"]
    if change == "row_count":
        validation["items"].append(dict(validation["items"][0]))
    elif change == "index_bool":
        validation["items"][0]["index"] = False
    elif change == "wrong_tool":
        validation["items"][0]["tool"] = "another"
    elif change == "reason_graph":
        validation["items"][0]["reason"] = {"secret": "not echoed"}
    elif change == "false_valid":
        validation["items"][0].update(status="incomplete", reason="action_validation_unavailable")
    else:
        validation["scope"] = "all_parameters"
    assert not batch_module._preview_reply_is_exact(
        reply, [{"tool": "manage_components", "params": {"action": "add"}}]
    )


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "reply",
    [
        {"success": False, "error": "permission_denied"},
        {"success": False, "error": "auth_required"},
        {
            "success": False,
            "error": "Original transport uncertainty",
            "data": {"reason": "outcome_unknown", "command": "batch_validate"},
        },
    ],
)
async def test_preview_preserves_existing_authorization_and_unknown_delivery_envelopes(
    batch_module, monkeypatch, reply
):
    sent = []

    async def limit(ctx, instance):
        return 25

    async def send(fn, instance, name, params):
        sent.append(name)
        return reply

    monkeypatch.setattr(batch_module, "_get_max_commands_from_editor_state", limit)
    monkeypatch.setattr(batch_module, "send_with_unity_instance", send)
    result = await batch_module.batch_execute(
        Context("A@hash-a"),
        [{"tool": "manage_components", "params": {"action": "add"}}],
        validate_only=True,
    )
    assert result is reply
    assert sent == ["batch_validate"]


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "tool,params",
    [
        ("manage_gameobject", {"action": "delete", "target": None}),
        ("manage_gameobject", {"action": "delete", "target": ""}),
        ("gameobject_edit", {"action": "delete", "target": "  "}),
        ("gameobject_edit", {"action": "delete"}),
        (
            "manage_gameobject",
            {"action": "create", "name": "Box", "components_to_remove": ["BoxCollider"]},
        ),
        ("gameobject_create", {"name": "Box", "componentsToRemove": ["BoxCollider"]}),
        ("gameobject_create", {"name": " "}),
    ],
)
async def test_gameobject_batch_rejects_before_any_send(batch_module, monkeypatch, tool, params):
    sends, _ = install_editor(monkeypatch, batch_module, {"A@hash-a": 500})
    with pytest.raises(ValueError, match="target|components_to_remove|name"):
        await batch_module.batch_execute(
            Context("A@hash-a"), [{"tool": "read_console"}, {"tool": tool, "params": params}]
        )
    assert not sends


@pytest.mark.parametrize(
    "envelope", [None, "batch_execute", "batch_validate", "batch_apply_preview"]
)
@pytest.mark.parametrize(
    "tool,params",
    [
        ("manage_gameobject", {"action": "delete", "target": ""}),
        ("gameobject_edit", {"action": "delete", "target": None}),
        ("gameobject_create", {"name": "Box", "componentsToRemove": ["BoxCollider"]}),
        ("gameobject_create", {"name": " "}),
    ],
)
def test_raw_gameobject_admission(envelope, tool, params):
    from services.batch_member_checks import prepare_raw_command

    def prepare(member):
        return prepare_raw_command(
            envelope or tool,
            {"commands": [{"tool": tool, "params": member}]} if envelope else member,
        )

    with pytest.raises(ValueError, match="target|components_to_remove|name"):
        prepare(params)
    assert prepare({"action": "delete", "target": None, "name": "valid"})


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "tool,key",
    [("manage_gameobject", "components_to_remove"), ("gameobject_create", "componentsToRemove")],
)
async def test_create_admits_only_empty_removals_in_raw_and_batch(
    batch_module, monkeypatch, tool, key
):
    from services.batch_member_checks import prepare_raw_command

    sends, _ = install_editor(monkeypatch, batch_module, {"A@hash-a": 500})
    params = {"action": "create", "name": "Empty", key: []}
    assert prepare_raw_command(tool, dict(params))
    for invalid in (False, 0, "", {}, ["BoxCollider"]):
        with pytest.raises(ValueError, match="components_to_remove"):
            prepare_raw_command(tool, {**params, key: invalid})
    with pytest.raises(ValueError, match="components_to_remove|[Cc]onflict"):
        prepare_raw_command(
            tool, {**params, "componentsToRemove": [], "components_to_remove": ["Collider"]}
        )
    await batch_module.batch_execute(Context("A@hash-a"), [{"tool": tool, "params": params}])
    assert sends[-1][1] == "batch_execute"


@pytest.mark.parametrize(
    "target", [0, False, -(2**31) - 1, 2**31, -(2**31), 2**31 - 1, "2147483648"]
)
def test_delete_id_validation_matches_native_selector_contract(target):
    from services.batch_member_checks import refused_member_input

    error = refused_member_input(
        "manage_gameobject", {"action": "delete", "target": target, "name": "other"}
    )
    assert (error is None) == (target in (-(2**31), 2**31 - 1, "2147483648"))


def test_native_gameobject_refusal_is_a_recognized_validation_result():
    from services.batch_preview_receipt import preview_reply_is_exact

    commands = [{"tool": "manage_gameobject", "params": {"action": "delete", "target": 2**31}}]
    item = {
        "index": 0,
        "tool": "manage_gameobject",
        "toolTruncated": False,
        "status": "rejected",
        "reason": "invalid_gameobject_input",
    }
    validation = {
        "contractVersion": 1,
        "validateOnly": True,
        "scope": "action_names",
        "complete": True,
        "valid": False,
        "items": [item],
    }
    reply = {"success": False, "data": {"validation": validation}}
    assert preview_reply_is_exact(reply, commands)
    item["reason"] = "made_up"
    assert not preview_reply_is_exact(reply, commands)

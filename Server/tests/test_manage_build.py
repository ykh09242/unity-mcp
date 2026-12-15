"""Tests for manage_build MCP tool."""

import asyncio
import re
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from services.tools.manage_build import ALL_ACTIONS, manage_build


@pytest.fixture
def mock_unity(monkeypatch):
    """Patch Unity transport layer and return captured call dict."""
    captured: dict[str, object] = {}

    async def fake_send(send_fn, unity_instance, tool_name, params):
        captured["unity_instance"] = unity_instance
        captured["tool_name"] = tool_name
        captured["params"] = params
        return {
            "success": True,
            "message": "ok",
            "data": {"job_id": params.get("build_id", params.get("job_id"))},
        }

    monkeypatch.setattr(
        "services.tools.manage_build.get_unity_instance_from_context",
        AsyncMock(return_value="unity-instance-1"),
    )
    monkeypatch.setattr(
        "services.tools.manage_build.send_with_unity_instance",
        fake_send,
    )
    return captured


# ── action validation ───────────────────────────────────────────────


def test_all_actions_count():
    assert len(ALL_ACTIONS) == 14


def test_unknown_action_returns_error(mock_unity):
    result = asyncio.run(manage_build(SimpleNamespace(), action="nonexistent"))
    assert result["success"] is False
    assert "Unknown action" in result["message"]
    assert "tool_name" not in mock_unity


# ── build action ────────────────────────────────────────────────────


def test_build_forwards_params(mock_unity):
    result = asyncio.run(
        manage_build(
            SimpleNamespace(),
            action="build",
            target="windows64",
            development="true",
            output_path="Builds/Win/Game.exe",
            scripting_backend="il2cpp",
        )
    )
    assert result["success"] is True
    params = mock_unity["params"]
    assert params["action"] == "build"
    assert params["target"] == "windows64"
    assert params["development"] is True
    assert params["output_path"] == "Builds/Win/Game.exe"
    assert params["scripting_backend"] == "il2cpp"


def test_build_omits_none_params(mock_unity):
    asyncio.run(manage_build(SimpleNamespace(), action="build"))
    params = mock_unity["params"]
    assert re.fullmatch("build-[0-9a-f]{12}7[0-9a-f]{3}[89ab][0-9a-f]{15}", params.pop("build_id"))
    assert params == {"action": "build"}


def test_build_with_options(mock_unity):
    asyncio.run(
        manage_build(
            SimpleNamespace(),
            action="build",
            options='["clean_build", "auto_run"]',
        )
    )
    params = mock_unity["params"]
    assert params["options"] == ["clean_build", "auto_run"]


def test_build_with_scenes(mock_unity):
    asyncio.run(
        manage_build(
            SimpleNamespace(),
            action="build",
            scenes='["Assets/Scenes/Main.unity", "Assets/Scenes/Level1.unity"]',
        )
    )
    params = mock_unity["params"]
    assert params["scenes"] == ["Assets/Scenes/Main.unity", "Assets/Scenes/Level1.unity"]


# ── status action ──────────────────────────────────────────────────


def test_status_forwards_job_id(mock_unity):
    asyncio.run(manage_build(SimpleNamespace(), action="status", job_id="build-abc123"))
    params = mock_unity["params"]
    assert params["action"] == "status"
    assert params["job_id"] == "build-abc123"


def test_status_without_job_id(mock_unity):
    asyncio.run(manage_build(SimpleNamespace(), action="status"))
    params = mock_unity["params"]
    assert params == {"action": "status"}


# ── platform action ────────────────────────────────────────────────


def test_platform_read(mock_unity):
    asyncio.run(manage_build(SimpleNamespace(), action="platform"))
    params = mock_unity["params"]
    assert params == {"action": "platform"}


def test_platform_switch(mock_unity):
    asyncio.run(
        manage_build(SimpleNamespace(), action="platform", target="android", subtarget="player")
    )
    params = mock_unity["params"]
    assert params["target"] == "android"
    assert params["subtarget"] == "player"


# ── settings action ────────────────────────────────────────────────


def test_settings_read(mock_unity):
    asyncio.run(manage_build(SimpleNamespace(), action="settings", property="product_name"))
    params = mock_unity["params"]
    assert params["action"] == "settings"
    assert params["property"] == "product_name"
    assert "value" not in params


def test_settings_write(mock_unity):
    asyncio.run(
        manage_build(
            SimpleNamespace(),
            action="settings",
            property="product_name",
            value="My Game",
        )
    )
    params = mock_unity["params"]
    assert params["property"] == "product_name"
    assert params["value"] == "My Game"


# ── scenes action ──────────────────────────────────────────────────


def test_scenes_read(mock_unity):
    asyncio.run(manage_build(SimpleNamespace(), action="scenes"))
    params = mock_unity["params"]
    assert params == {"action": "scenes"}


def test_scenes_write(mock_unity):
    scenes_json = '[{"path": "Assets/Scenes/Main.unity", "enabled": true}]'
    asyncio.run(manage_build(SimpleNamespace(), action="scenes", scenes=scenes_json))
    params = mock_unity["params"]
    assert params["scenes"] == [{"path": "Assets/Scenes/Main.unity", "enabled": True}]


@pytest.mark.parametrize(
    "scenes", ["", " , , ", '["Assets/Scenes/Main.unity"', "[invalid]", "null"]
)
def test_invalid_scenes_cannot_clear_settings(mock_unity, scenes):
    result = asyncio.run(manage_build(SimpleNamespace(), action="scenes", scenes=scenes))
    assert not result["success"]
    assert not mock_unity


@pytest.mark.parametrize("scenes", ["[]", []])
def test_explicit_empty_list_clears_scenes(mock_unity, scenes):
    asyncio.run(manage_build(SimpleNamespace(), action="scenes", scenes=scenes))
    assert mock_unity["params"]["scenes"] == []


# ── profiles action ────────────────────────────────────────────────


def test_profiles_list(mock_unity):
    asyncio.run(manage_build(SimpleNamespace(), action="profiles"))
    params = mock_unity["params"]
    assert params == {"action": "profiles"}


def test_profiles_activate(mock_unity):
    asyncio.run(
        manage_build(
            SimpleNamespace(),
            action="profiles",
            profile="Assets/Settings/Build Profiles/iOS.asset",
            activate="true",
        )
    )
    params = mock_unity["params"]
    assert params["profile"] == "Assets/Settings/Build Profiles/iOS.asset"
    assert params["activate"] is True


# ── batch action ────────────────────────────────────────────────────


def test_batch_with_targets(mock_unity):
    asyncio.run(
        manage_build(
            SimpleNamespace(),
            action="batch",
            targets='["windows64", "linux64", "webgl"]',
            development="true",
        )
    )
    params = mock_unity["params"]
    assert params["action"] == "batch"
    assert params["targets"] == ["windows64", "linux64", "webgl"]
    assert params["development"] is True


def test_batch_with_profiles(mock_unity):
    asyncio.run(
        manage_build(
            SimpleNamespace(),
            action="batch",
            profiles='["Assets/Profiles/A.asset", "Assets/Profiles/B.asset"]',
        )
    )
    params = mock_unity["params"]
    assert params["profiles"] == ["Assets/Profiles/A.asset", "Assets/Profiles/B.asset"]


# ── cancel action ──────────────────────────────────────────────────


def test_cancel_forwards_job_id(mock_unity):
    asyncio.run(manage_build(SimpleNamespace(), action="cancel", job_id="batch-xyz789"))
    params = mock_unity["params"]
    assert params["action"] == "cancel"
    assert params["job_id"] == "batch-xyz789"


# ── minimal param forwarding ────────────────────────────────────────


def test_batch_without_targets_sends_minimal_params(mock_unity):
    asyncio.run(manage_build(SimpleNamespace(), action="batch"))
    params = mock_unity["params"]
    assert re.fullmatch("batch-[0-9a-f]{32}", params.pop("build_id"))
    assert params == {"action": "batch"}


def test_settings_without_property_sends_minimal_params(mock_unity):
    asyncio.run(manage_build(SimpleNamespace(), action="settings"))
    params = mock_unity["params"]
    assert params == {"action": "settings"}


def test_cancel_without_job_id_sends_minimal_params(mock_unity):
    asyncio.run(manage_build(SimpleNamespace(), action="cancel"))
    params = mock_unity["params"]
    assert params == {"action": "cancel"}


# ── transport ───────────────────────────────────────────────────────


def test_sends_to_correct_tool_name(mock_unity):
    asyncio.run(manage_build(SimpleNamespace(), action="status"))
    assert mock_unity["tool_name"] == "manage_build"


@pytest.mark.parametrize("action", ["build", "batch"])
@pytest.mark.parametrize(
    "options",
    [
        "strict_mdoe",
        '["strict_mode", "invalid"]',
        '["strict_mode", 123]',
        '["strict_mode", null]',
        '["strict_mode", ""]',
        '["strict_mode", " "]',
        "123",
        "{}",
        "",
        " ",
        123,
        True,
        {},
    ],
)
def test_invalid_build_options_reject_before_transport(mock_unity, action, options):
    result = asyncio.run(manage_build(SimpleNamespace(), action=action, options=options))
    assert result["success"] is False
    assert "options" in result["message"]
    assert mock_unity == {}


@pytest.mark.parametrize("action", ["build", "batch", "platform"])
@pytest.mark.parametrize("subtarget", ["sevrer", "123", "", " ", 123, {}, ["player"]])
def test_invalid_subtarget_rejects_before_transport(mock_unity, action, subtarget):
    result = asyncio.run(manage_build(SimpleNamespace(), action=action, subtarget=subtarget))
    assert result["success"] is False
    assert "subtarget" in result["message"]
    assert mock_unity == {}


@pytest.mark.parametrize(
    "options, expected",
    [
        ("STRICT_MODE", "STRICT_MODE"),
        (
            '["STRICT_MODE", "allow_debugging", "connect_profiler", "scripts_only", "show_player", "include_tests"]',
            [
                "STRICT_MODE",
                "allow_debugging",
                "connect_profiler",
                "scripts_only",
                "show_player",
                "include_tests",
            ],
        ),
        ('["[\\"strict_mode\\"]"]', ['["strict_mode"]']),
        ('[["strict_mode"]]', [["strict_mode"]]),
        ("[]", []),
        (None, None),
    ],
)
def test_valid_build_option_forms_remain_forwarded(mock_unity, options, expected):
    result = asyncio.run(manage_build(SimpleNamespace(), action="build", options=options))
    assert result["success"] is True
    assert mock_unity["params"].get("options") == expected


@pytest.mark.parametrize("subtarget", [None, "player", "SERVER", "Player"])
def test_valid_subtargets_remain_forwarded(mock_unity, subtarget):
    result = asyncio.run(manage_build(SimpleNamespace(), action="build", subtarget=subtarget))
    assert result["success"] is True
    assert mock_unity["params"].get("subtarget") == subtarget


@pytest.mark.parametrize(
    "options",
    [
        [[["strict_mode"]]],
        ['["[\\"strict_mode\\"]"]'],
    ],
)
def test_deep_option_wrappers_reject_before_transport(mock_unity, options):
    result = asyncio.run(manage_build(SimpleNamespace(), action="build", options=options))
    assert result["success"] is False
    assert mock_unity == {}


@pytest.mark.parametrize("action", ["plan", "build_from_plan"])
def test_plan_actions_preserve_resolved_input_transport(action, mock_unity):
    kwargs = {"expected_plan_sha256": "a" * 64} if action == "build_from_plan" else {}
    result = asyncio.run(
        manage_build(
            SimpleNamespace(),
            action=action,
            target="windows64",
            scenes='["Assets/First.unity","Assets/Second.unity"]',
            options='["clean_build","auto_run"]',
            development="false",
            scripting_backend="il2cpp",
            **kwargs,
        )
    )
    assert result["success"] is True
    if action == "build_from_plan":
        assert re.fullmatch("build-[0-9a-f]{32}", mock_unity["params"].pop("build_id"))
    assert mock_unity["params"] == {
        "action": action,
        "target": "windows64",
        "scenes": ["Assets/First.unity", "Assets/Second.unity"],
        "options": ["clean_build", "auto_run"],
        "development": False,
        "scripting_backend": "il2cpp",
        **kwargs,
    }


@pytest.mark.parametrize("value", [None, "", "a" * 63, "g" * 64, " a" * 32, "a" * 65])
def test_guarded_build_rejects_bad_hash_before_transport(value, mock_unity):
    result = asyncio.run(
        manage_build(SimpleNamespace(), action="build_from_plan", expected_plan_sha256=value)
    )
    assert result["success"] is False
    assert "expected_plan_sha256" in result["message"]
    assert "tool_name" not in mock_unity


@pytest.mark.parametrize("action", ["build", "plan", "batch", "status"])
def test_hash_cannot_silently_guard_an_old_action(action, mock_unity):
    result = asyncio.run(
        manage_build(SimpleNamespace(), action=action, expected_plan_sha256="a" * 64)
    )
    assert result["success"] is False
    assert "tool_name" not in mock_unity


@pytest.mark.parametrize("action", ["plan", "build_from_plan"])
@pytest.mark.parametrize(
    "extra",
    [
        {"profile": "Assets/Profile.asset"},
        {"profiles": '["Assets/Profile.asset"]'},
        {"targets": '["windows64"]'},
        {"property": "defines"},
        {"value": ""},
        {"activate": "false"},
        {"output_dir": "Builds"},
        {"job_id": "existing"},
    ],
)
def test_plan_scope_rejects_unrelated_mutation_inputs(action, extra, mock_unity):
    kwargs = {"expected_plan_sha256": "a" * 64} if action == "build_from_plan" else {}
    result = asyncio.run(manage_build(SimpleNamespace(), action=action, **kwargs, **extra))
    assert result["success"] is False
    assert "build_plan_scope_unsupported" in result["message"]
    assert "tool_name" not in mock_unity


@pytest.mark.parametrize("action", ["plan", "build_from_plan"])
@pytest.mark.parametrize(
    "extra", [{"options": '["invalid"]'}, {"subtarget": "sevrer"}, {"dry_run": True}]
)
def test_plan_input_validation_precedes_transport(action, extra, mock_unity):
    kwargs = {"expected_plan_sha256": "a" * 64} if action == "build_from_plan" else {}
    result = asyncio.run(manage_build(SimpleNamespace(), action=action, **kwargs, **extra))
    assert result["success"] is False
    assert "tool_name" not in mock_unity


@pytest.mark.parametrize("action", ["build", "build_from_plan", "batch"])
def test_lost_reply_identifies_original_build_among_concurrent_starts(action, monkeypatch):
    async def exercise():
        admitted = {}
        second_started = asyncio.Event()
        first_started = asyncio.Event()

        async def send(ctx, params):
            if params["action"] == "status":
                return {
                    "success": True,
                    "data": {"original": admitted[params["job_id"]], "job_id": params["job_id"]},
                }
            job_id = params["build_id"]
            assert job_id not in admitted
            admitted[job_id] = len(admitted) + 1
            if len(admitted) == 1:
                first_started.set()
                await asyncio.wait_for(second_started.wait(), timeout=2)
                return {
                    "success": False,
                    "data": {"dispatch": "dispatched", "phase": "result_delivery"},
                }
            second_started.set()
            return {"success": True, "data": {"job_id": job_id}}

        monkeypatch.setattr("services.tools.manage_build._send_build_command", send)
        args = {"expected_plan_sha256": "a" * 64} if action == "build_from_plan" else {}
        ctx = SimpleNamespace()
        pending = asyncio.create_task(manage_build(ctx, action=action, **args))
        await asyncio.wait_for(first_started.wait(), timeout=2)
        second = await manage_build(ctx, action=action, **args)
        first = await pending
        assert not first["success"]
        assert first["data"]["job_id"] != second["data"]["job_id"]
        next_action = first["data"]["next_action"]
        assert next_action["tool"] == "manage_build"
        assert next_action["arguments"] == {"action": "status", "job_id": first["data"]["job_id"]}
        assert (await manage_build(ctx, **next_action["arguments"]))["data"] == {
            "original": 1,
            "job_id": first["data"]["job_id"],
        }

    asyncio.run(exercise())


@pytest.mark.parametrize(
    "action,key,value",
    [
        ("settings", "dry_run", True),
        ("settings", "dryRun", False),
        ("build", "expectedPlanSha256", "a" * 64),
        ("build", "expected_plan_sha256", "a" * 64),
    ],
)
def test_no_build_guard_is_silently_ignored(action, key, value):
    from services.batch_member_checks import prepare_raw_command

    p = {"action": action, key: value}
    with pytest.raises(ValueError, match="supported only"):
        prepare_raw_command("manage_build", p)
    for batch in ("batch_execute", "batch_apply_preview", "batch_validate"):
        with pytest.raises(ValueError, match="supported only"):
            prepare_raw_command(batch, {"commands": [{"tool": "manage_build", "params": p}]})
    allowed = "clean_output" if action == "settings" else "build_from_plan"
    assert prepare_raw_command("manage_build", {**p, "action": allowed})[key] == value

"""Build CLI settings and machine-readable pending responses."""

import json
import re
import shlex
from unittest.mock import patch

import pytest
from click.testing import CliRunner

from cli.commands.build import build
from cli.utils.config import CLIConfig
from cli.utils.connection import UnityCommandError


@pytest.mark.parametrize(
    "value,scenes",
    [
        (None, None),
        ("", []),
        (
            " Assets/Scenes/Main.unity , Assets/Scenes/Level1.unity ",
            [
                {"path": "Assets/Scenes/Main.unity", "enabled": True},
                {"path": "Assets/Scenes/Level1.unity", "enabled": True},
            ],
        ),
    ],
)
def test_scenes_distinguishes_read_clear_and_replacement(value, scenes):
    args = ["scenes"] if value is None else ["scenes", "--set", value]
    response = {
        "success": True,
        "message": f"Updated build scenes ({len(scenes or [])}).",
        "data": {"scenes": scenes or []},
    }
    with patch("cli.commands.build.get_config", return_value=CLIConfig(format="json")):
        with patch("cli.commands.build.run_command", return_value=response) as send:
            result = CliRunner().invoke(build, args)
    assert result.exit_code == 0, result.output
    expected = {"action": "scenes"}
    if scenes is not None:
        expected["scenes"] = scenes
    assert send.call_args.args[:2] == ("manage_build", expected)
    assert json.loads(result.output) == response


@pytest.mark.parametrize("value", [" ", ",", "Assets/Main.unity,", ",Assets/Main.unity", "a, ,b"])
def test_scenes_rejects_blank_segments_without_transport(value):
    with patch("cli.commands.build.run_command") as send:
        result = CliRunner().invoke(build, ["scenes", "--set", value])
    assert result.exit_code != 0
    assert "Scene paths cannot be blank" in result.output
    send.assert_not_called()


@pytest.mark.parametrize("value", [None, "", "NEW"])
def test_settings_preserves_explicit_empty_value(value):
    args = ["settings", "defines"]
    if value is not None:
        args += ["--value", value]
    with patch("cli.commands.build.get_config", return_value=CLIConfig(format="json")):
        with patch("cli.commands.build.run_command", return_value={"success": True}) as send:
            result = CliRunner().invoke(build, args)
    assert result.exit_code == 0, result.output
    params = send.call_args.args[1]
    assert ("value" in params) is (value is not None)
    if value is not None:
        assert params["value"] == value


@pytest.mark.parametrize("args", [["run"], ["batch", "--targets", "windows64"]])
def test_pending_build_json_is_one_document(args):
    response = {"success": True, "_mcp_status": "pending", "data": {"job_id": "fixture-build"}}
    with patch("cli.commands.build.get_config", return_value=CLIConfig(format="json")):
        with patch("cli.commands.build.run_command", return_value=response):
            result = CliRunner().invoke(build, args)
    assert result.exit_code == 0, result.output
    parsed = json.loads(result.output)
    assert "original Editor" in parsed.pop("hint")
    assert parsed == response


@pytest.mark.parametrize("args", [["run"], ["batch", "--targets", "windows64"]])
def test_text_pending_build_retains_polling_guidance(args):
    with patch("cli.commands.build.get_config", return_value=CLIConfig(format="text")):
        with patch(
            "cli.commands.build.run_command",
            return_value={
                "success": True,
                "unity_instance": "a" * 16,
                "data": {"job_id": "fixture-build"},
            },
        ):
            result = CliRunner().invoke(build, args)
    assert result.exit_code == 0, result.output
    hint = result.output.split("Poll with: ", 1)[1].splitlines()[0]
    assert shlex.split(hint)[-3:] == ["build", "status", "fixture-build"]


@pytest.mark.parametrize(
    "args,expected",
    [
        (["plan"], {"action": "plan"}),
        (
            [
                "plan",
                "--target",
                "windows64",
                "--output",
                "Builds/Game.exe",
                "--development",
                "--backend",
                "il2cpp",
                "--subtarget",
                "server",
                "--clean",
                "--auto-run",
            ],
            {
                "action": "plan",
                "target": "windows64",
                "output_path": "Builds/Game.exe",
                "development": True,
                "scripting_backend": "il2cpp",
                "subtarget": "server",
                "options": ["clean_build", "auto_run"],
            },
        ),
        (
            ["run", "--expected-plan", "a" * 64],
            {"action": "build_from_plan", "expected_plan_sha256": "a" * 64},
        ),
        (["run"], {"action": "build"}),
    ],
)
def test_plan_cli_payload_and_terminal_json(args, expected):
    reply = {"success": True, "data": {"plan_sha256": "a" * 64, "ready_to_schedule": True}}
    with patch("cli.commands.build.get_config", return_value=CLIConfig(format="json")):
        with patch("cli.commands.build.run_command", return_value=reply) as send:
            result = CliRunner().invoke(build, args)
    assert result.exit_code == 0, result.output
    assert json.loads(result.output) == reply
    assert send.call_count == 1
    if expected["action"] in {"build", "build_from_plan"}:
        build_id = send.call_args.args[1]["build_id"]
        assert re.fullmatch("build-[0-9a-f]{32}", build_id)
        expected = {**expected, "build_id": build_id}
    assert send.call_args.args[:2] == ("manage_build", expected)


@pytest.mark.parametrize(
    "args", [["run"], ["run", "--expected-plan", "a" * 64], ["batch", "--targets", "windows64"]]
)
def test_lost_start_reply_returns_only_its_targeted_status(args):
    error = UnityCommandError({"success": False, "data": {"reason": "outcome_unknown"}})
    with patch("cli.commands.build.run_command", side_effect=error) as send:
        config = CLIConfig(format="json", unity_instance="Fixture@aaaaaaaaaaaaaaaa")
        with (
            patch("cli.commands.build.get_config", return_value=config),
            patch("cli.utils.connection.get_config", return_value=config),
        ):
            result = CliRunner().invoke(build, args)
    assert result.exit_code == 1
    job_id = send.call_args.args[1]["build_id"]
    data = json.loads(result.output)["data"]
    assert data["job_id"] == job_id
    assert data["next_action"]["unity_instance"] == config.unity_instance
    assert data["next_action"]["arguments"] == {
        "action": "status",
        "job_id": job_id,
        "unity_instance": config.unity_instance,
    }


@pytest.mark.parametrize("value", ["", "a" * 63, "g" * 64, "a" * 65, " a" * 32])
def test_cli_bad_expected_hash_never_sends(value):
    with patch("cli.commands.build.run_command") as send:
        result = CliRunner().invoke(build, ["run", "--expected-plan", value])
    assert result.exit_code != 0
    assert not send.called


def test_plan_has_no_started_or_polling_guidance():
    with patch("cli.commands.build.get_config", return_value=CLIConfig(format="text")):
        with patch(
            "cli.commands.build.run_command",
            return_value={"success": True, "data": {"plan_sha256": "a" * 64}},
        ):
            result = CliRunner().invoke(build, ["plan"])
    assert result.exit_code == 0
    assert "Build started" not in result.output
    assert "build status" not in result.output

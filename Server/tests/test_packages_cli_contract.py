"""Package operation output remains machine-readable and describes scheduling honestly."""

import json
import shlex
from unittest.mock import patch
import re

import pytest
from click.testing import CliRunner

from cli.commands.packages import packages
from cli.utils.config import CLIConfig
from cli.utils.connection import UnityCommandError, UnityCommandTimeoutError
import httpx


@pytest.mark.parametrize(
    "failure", ["read_timeout", "lost_editor_reply", "rejected", "connect_timeout"]
)
@pytest.mark.parametrize(
    "args,id_key",
    [
        (["search", "fixture"], "query_id"),
        (["add", "com.fixture.tool"], "mutation_id"),
        (["resolve"], "mutation_id"),
    ],
)
def test_job_recovery_only_reports_id_for_uncertain_dispatch(failure, args, id_key):
    config = CLIConfig(format="json", unity_instance="Fixture@aaaaaaaaaaaaaaaa")

    def send(*args):
        if failure in {"read_timeout", "connect_timeout"}:
            cause = httpx.ReadTimeout("") if failure == "read_timeout" else httpx.ConnectTimeout("")
            raise UnityCommandTimeoutError("timeout") from cause
        reason = "outcome_unknown" if failure == "lost_editor_reply" else "command_not_dispatched"
        raise UnityCommandError({"success": False, "data": {"reason": reason}})

    with (
        patch("cli.commands.packages.get_config", return_value=config),
        patch("cli.utils.config.get_config", return_value=config),
        patch("cli.utils.connection.get_config", return_value=config),
        patch("cli.commands.packages.run_command", side_effect=send) as command,
    ):
        result = CliRunner().invoke(packages, args)
    assert result.exit_code == 1
    response = json.loads(result.output)
    job_id = response.get("data", {}).get("job_id")
    if failure in {"read_timeout", "lost_editor_reply"}:
        assert job_id == command.call_args.args[1][id_key]
        assert response["data"]["next_action"] == {
            "unity_instance": config.unity_instance,
            "tool": "manage_packages",
            "arguments": {
                "action": "status",
                "job_id": job_id,
                "unity_instance": config.unity_instance,
            },
        }
        assert job_id in response["message"]
    else:
        assert job_id is None


@pytest.mark.parametrize("args", [["list"], ["search", "fixture"]])
@pytest.mark.parametrize("dispatched", [False, True])
def test_result_capacity_identifies_only_dispatched_cli_query(args, dispatched):
    from transport.plugin_hub import _result_limit_response

    receipt = _result_limit_response(
        "result_capacity",
        phase="result_delivery" if dispatched else "readiness",
        command_id="fixture" if dispatched else None,
    )
    config = CLIConfig(format="json", unity_instance="Fixture@aaaaaaaaaaaaaaaa")
    with (
        patch("cli.commands.packages.get_config", return_value=config),
        patch("cli.utils.connection.get_config", return_value=config),
        patch("cli.commands.packages.run_command", side_effect=UnityCommandError(receipt)) as send,
    ):
        result = CliRunner().invoke(packages, args)
    assert result.exit_code == 1
    response = json.loads(result.output)
    if dispatched:
        assert response["error"] == receipt["error"]
        job_id = send.call_args.args[1]["query_id"]
        assert response["data"] == {
            **receipt["data"],
            "job_id": job_id,
            "next_action": {
                "unity_instance": config.unity_instance,
                "tool": "manage_packages",
                "arguments": {
                    "action": "status",
                    "job_id": job_id,
                    "unity_instance": config.unity_instance,
                },
            },
        }
    else:
        assert response == receipt


@pytest.mark.parametrize("count", [2, 12])
@pytest.mark.parametrize("format_type", ["text", "json"])
@pytest.mark.parametrize("command", ["list", "info"])
def test_package_reads_keep_versions_and_bounded_details(count, format_type, command):
    rows = [{"name": f"com.example.fixture{i}", "version": f"1.0.{i}"} for i in range(count)]
    if command == "list":
        for row in rows:
            row.update(display_name="Fixture", source="Registry")
        data = {"packages": rows, "count": count}
        args = ["list"]
        expected = {"action": "list_packages"}
    else:
        data = {
            "name": "com.example.parent",
            "version": "2.0.0",
            "display_name": "Parent",
            "description": "Fixture parent",
            "source": "Embedded",
            "resolved_path": "Packages/com.example.parent",
            "author": "Fixture",
            "dependencies": rows,
            "dependency_count": count,
        }
        args = ["info", "com.example.parent"]
        expected = {"action": "get_package_info", "package": "com.example.parent"}
    response = {"success": True, "message": "Package query complete.", "data": data}
    with patch("cli.commands.packages.get_config", return_value=CLIConfig(format=format_type)):
        with patch("cli.commands.packages.run_command", return_value=response) as send:
            result = CliRunner().invoke(packages, args)
    assert result.exit_code == 0, result.output
    if command == "list":
        query_id = send.call_args.args[1]["query_id"]
        assert re.fullmatch(r"query-[0-9a-f]{32}", query_id)
        expected["query_id"] = query_id
    assert send.call_args.args[:2] == ("manage_packages", expected)
    if format_type == "json":
        assert json.loads(result.output) == response
    else:
        visible = range(count) if count <= 10 else [*range(5), *range(count - 5, count)]
        for index in visible:
            assert f"name: com.example.fixture{index}\n" in result.output
            assert f"version: 1.0.{index}\n" in result.output
        if command == "list":
            assert result.output.count("source: Registry") == min(count, 10)
        if count > 10:
            assert "name: com.example.fixture5\n" not in result.output
            assert f"... ({count - 10} more)" in result.output


@pytest.mark.parametrize(
    "args",
    [
        ["add", "com.example.fixture"],
        ["remove", "com.example.fixture", "--force"],
        ["embed", "com.example.fixture"],
        ["resolve"],
        ["add-registry", "Fixture", "--url", "https://example.com", "--scope", "com.example"],
        ["remove-registry", "Fixture"],
    ],
)
@pytest.mark.parametrize("success", [True, False])
def test_package_operation_json_is_one_document(args, success):
    response = {"success": success, "message": "Fixture", "data": {"job_id": "fixture-package"}}
    with patch("cli.commands.packages.get_config", return_value=CLIConfig(format="json")):
        with patch("cli.commands.packages.run_command", return_value=response):
            result = CliRunner().invoke(packages, args)
    assert result.exit_code == 0, result.output
    parsed = json.loads(result.output)
    if (success or args[0] == "resolve") and not args[0].endswith("-registry"):
        assert "original Editor" in parsed.pop("hint")
    assert parsed == response


def test_resolve_text_does_not_claim_completion():
    response = {
        "success": True,
        "message": "Package resolution triggered. Unity will re-resolve all packages.",
    }
    with patch("cli.commands.packages.get_config", return_value=CLIConfig(format="text")):
        with patch("cli.commands.packages.run_command", return_value=response):
            result = CliRunner().invoke(packages, ["resolve"])
    assert result.exit_code == 0, result.output
    assert "Packages resolved" not in result.output
    assert "resolution triggered" in result.output


@pytest.mark.parametrize("format_type", ["text", "json"])
def test_empty_package_status_shows_native_acknowledgement(format_type):
    response = {"success": True, "message": "No package jobs found."}
    with patch("cli.commands.packages.get_config", return_value=CLIConfig(format=format_type)):
        with patch("cli.commands.packages.run_command", return_value=response):
            result = CliRunner().invoke(packages, ["status"])

    assert result.exit_code == 0, result.output
    assert result.stderr == ""
    if format_type == "json":
        assert json.loads(result.stdout) == response
    else:
        assert result.stdout.strip() == response["message"]


def test_package_text_retains_job_polling_guidance():
    with patch("cli.commands.packages.get_config", return_value=CLIConfig(format="text")):
        with patch(
            "cli.commands.packages.run_command",
            return_value={
                "success": True,
                "unity_instance": "a" * 16,
                "data": {"job_id": "fixture-package"},
            },
        ):
            result = CliRunner().invoke(packages, ["add", "com.example.fixture"])
    assert result.exit_code == 0, result.output
    hint = result.output.split("Poll with: ", 1)[1].splitlines()[0]
    assert shlex.split(hint)[-3:] == ["packages", "status", "fixture-package"]


@pytest.fixture(autouse=True)
def isolated_shared_output_config(monkeypatch):
    import cli.utils.config as shared_config

    monkeypatch.setattr(shared_config, "_config", CLIConfig(format="json"))


def test_resolve_unknown_receipt_prints_job_and_limit_without_completion_claim():
    response = {
        "success": True,
        "unity_instance": "a" * 16,
        "message": "Package resolution triggered; completion is unknown.",
        "data": {
            "job_id": "resolve-owned",
            "status": "unknown",
            "resolve": {"completion": "unknown", "persistence_scope": "editor_session"},
        },
    }
    with patch("cli.commands.packages.get_config", return_value=CLIConfig(format="text")):
        with patch("cli.commands.packages.run_command", return_value=response) as send:
            result = CliRunner().invoke(packages, ["resolve"])
    assert result.exit_code == 0, result.output
    hint = result.output.split("Observe with: ", 1)[1].splitlines()[0]
    assert shlex.split(hint)[-3:] == ["packages", "status", "resolve-owned"]
    assert "unknown" in result.output.lower()
    assert "safe to retry" not in result.output.lower()
    send.assert_called_once()


@pytest.mark.parametrize("success", [True, False])
def test_resolve_job_json_preserves_native_receipt_without_an_unbound_command(success):
    response = {
        "success": success,
        "data": {"job_id": "resolve-owned", "status": "unknown"},
    }
    with patch("cli.commands.packages.get_config", return_value=CLIConfig(format="json")):
        with patch("cli.commands.packages.run_command", return_value=response) as send:
            result = CliRunner().invoke(packages, ["resolve"])
    parsed = json.loads(result.output)
    assert "original Editor" in parsed.pop("hint")
    assert parsed == response
    send.assert_called_once()


def test_failed_resolve_text_exposes_receipt_without_claiming_triggered():
    response = {
        "success": False,
        "unity_instance": "a" * 16,
        "error": "Resolve invocation did not return normally; native completion remains unknown.",
        "data": {"job_id": "resolve-failed", "status": "failed"},
    }
    with patch("cli.commands.packages.get_config", return_value=CLIConfig(format="text")):
        with patch("cli.commands.packages.run_command", return_value=response) as send:
            result = CliRunner().invoke(packages, ["resolve"])
    assert result.exit_code == 0, result.output
    hint = result.output.split("Observe with: ", 1)[1].splitlines()[0]
    assert shlex.split(hint)[-3:] == ["packages", "status", "resolve-failed"]
    assert "unknown" in result.output.lower()
    assert "Editor session" in result.output
    assert "resolution triggered" not in result.output.lower()
    send.assert_called_once()

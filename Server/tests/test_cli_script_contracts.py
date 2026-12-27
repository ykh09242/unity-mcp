"""CLI script commands must match Unity's manage_script endpoint."""

import importlib
import json
from pathlib import Path
from unittest.mock import Mock

import httpx
import pytest
from click.testing import CliRunner
from cli.utils.config import CLIConfig

script_cli = importlib.import_module("cli.commands.script")


def test_dependent_cli_actions_stay_on_the_reviewed_paths():
    # Classify new callers before another read/write path inherits name fallback.
    import ast

    root = Path(__file__).resolve().parents[1] / "src" / "cli"
    sites = []
    for path in root.rglob("*.py"):
        source = path.read_text(encoding="utf-8")
        for node in ast.walk(ast.parse(source)):
            if isinstance(node, ast.Constant) and node.value in ("get_sha", "apply_text_edits"):
                sites.append((path.relative_to(root).as_posix(), node.value))
            elif isinstance(node, ast.Call):
                name = getattr(node.func, "id", None) or getattr(node.func, "attr", None)
                if name in ("prepare_test_start", "observe_source_freshness"):
                    sites.append((path.relative_to(root).as_posix(), name))
    assert sorted(sites) == [
        ("commands/script.py", "apply_text_edits"),
        ("commands/script.py", "get_sha"),
        ("utils/connection.py", "prepare_test_start"),
        ("utils/source_freshness.py", "observe_source_freshness"),
    ]


@pytest.mark.parametrize(
    "selector,inventory,accepted",
    [
        (None, {"target_ready": True}, True),
        (None, {}, False),
        (None, {"target_ready": False}, False),
        (None, {"target_ready": True, "selected_hash": "b" * 16}, False),
        (None, {"target_ready": True, "selected_hash": "a" * 8}, False),
        (None, {"target_ready": True, "selected_hash": None}, False),
        (
            "Game",
            {
                "instances": [
                    {"project": "Game", "hash": "a" * 16},
                    {"project": "Game", "hash": "b" * 16},
                ]
            },
            False,
        ),
        (
            "Game",
            {
                "instances": [
                    {"project": "Game", "hash": "a" * 16},
                    {"project": "Other", "hash": "a" * 16},
                ]
            },
            False,
        ),
        (None, {"target_ready": True, "instances": [{"project": "Game", "hash": "a" * 8}]}, False),
        ("Game", {}, True),
        ("a" * 16, {}, True),
        ("a" * 8, {}, False),
        ("b" * 16, {}, False),
        ("Game@" + "a" * 16, None, True),
    ],
)
def test_legacy_script_edit_requires_an_unambiguous_project(
    monkeypatch, selector, inventory, accepted
):
    from cli.utils import connection

    config = CLIConfig(format="json", unity_instance=selector)
    monkeypatch.setattr(script_cli, "get_config", lambda: config)
    monkeypatch.setattr(connection, "get_config", lambda: config)
    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    commands = []

    def respond(request):
        if request.url.path == "/api/instances":
            assert inventory is not None
            if request.method == "POST" and not inventory:
                return httpx.Response(405)
            return httpx.Response(
                200,
                json={"instances": [{"project": "Game", "hash": "a" * 16}], **inventory},
            )
        body = json.loads(request.content)
        assert body["unity_instance"] == "Game@" + "a" * 16
        commands.append(body["params"]["action"])
        # This peer supplies no accepting header and an unrelated body selector.
        return httpx.Response(
            200, json={"success": True, "unity_instance": "b" * 16, "data": {"sha256": "a" * 64}}
        )

    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    result = CliRunner().invoke(script_cli.script, ["edit", "Assets/Foo.cs", "--edits", "[]"])
    assert result.exit_code == (0 if accepted else 1), result.output
    assert json.loads(result.stdout)["success"] is accepted
    assert commands == (["get_sha", "apply_text_edits"] if accepted else [])


@pytest.fixture
def command_sender(monkeypatch):
    config = CLIConfig(format="json", unity_instance="Owned@" + "a" * 16)
    monkeypatch.setattr(script_cli, "get_config", lambda: config)
    monkeypatch.setattr("cli.utils.connection.get_config", lambda: config)
    sender = Mock(return_value={"success": True, "data": {"contents": "first\nsecond\nthird\n"}})
    monkeypatch.setattr(script_cli, "run_command", sender)
    return sender


@pytest.mark.parametrize("format_type", ["text", "table", "json"])
@pytest.mark.parametrize("explicit", [False, True])
def test_script_edit_refusal_does_not_advertise_an_effect(command_sender, format_type, explicit):
    from cli.utils.connection import UnityCommandError

    config = script_cli.get_config()
    config.format = format_type
    failure = {"success": False, "error": "stale_file"}
    args = ["edit", "Assets/Foo.cs", "--edits", "[]"]
    if explicit:
        config.unity_instance = None
        args.extend(["--expected-sha", "a" * 64])
        command_sender.side_effect = UnityCommandError(failure)
    else:
        command_sender.side_effect = [
            {"success": True, "data": {"sha256": "a" * 64}},
            UnityCommandError(failure),
        ]
    result = CliRunner().invoke(script_cli.script, args)
    assert result.exit_code == 1
    assert "Applied edits" not in result.output and "No changes" not in result.output
    if format_type == "json":
        assert json.loads(result.stdout) == failure
    else:
        assert "stale_file" in result.output
    assert command_sender.call_count == (1 if explicit else 2)


@pytest.mark.parametrize("format_type", ["text", "table", "json"])
@pytest.mark.parametrize("explicit", [False, True])
@pytest.mark.parametrize(
    "submitted,data,notice",
    [
        (1, {"no_op": True, "editsApplied": 0}, "No changes"),
        (1, {"source_saved": True, "editsApplied": 1}, "Applied edits"),
        (2, {"source_saved": True, "editsApplied": 2}, "Applied edits"),
        (0, {"source_saved": True, "editsApplied": 2}, None),
        (1, {"source_saved": True, "editsApplied": 2}, None),
        (2, {"source_saved": True, "editsApplied": 1}, None),
        (1, {"source_saved": True, "editsApplied": True}, None),
        (1, {"source_saved": False, "editsApplied": 1}, None),
        (1, {"editsApplied": 0}, None),
        (1, {"no_op": True, "editsApplied": 1, "source_saved": True}, None),
        (1, {}, None),
    ],
)
def test_script_edit_reports_only_the_observed_effect(
    command_sender, format_type, explicit, submitted, data, notice
):
    script_cli.get_config().format = format_type
    edits = [
        {"startLine": line, "startCol": 1, "endLine": line, "endCol": 2, "newText": "c"}
        for line in range(1, submitted + 1)
    ]
    args = ["edit", "Assets/Foo.cs", "--edits", json.dumps(edits)]
    receipt = {"success": True, "data": data}
    digest = "a" * 64
    if explicit:
        args.extend(["--expected-sha", digest])
        command_sender.return_value = receipt
    else:
        command_sender.side_effect = [{"success": True, "data": {"sha256": digest}}, receipt]
    result = CliRunner().invoke(script_cli.script, args)
    assert result.exit_code == 0, result.output
    if format_type == "json":
        assert json.loads(result.stdout) == receipt
    else:
        assert ("Applied edits" in result.stdout) == (notice == "Applied edits")
        assert ("No changes" in result.stdout) == (notice == "No changes")
    assert command_sender.call_args.args[1]["edits"] == edits
    assert command_sender.call_count == (1 if explicit else 2)


@pytest.mark.parametrize("command,expected_action", [("read", "read"), ("delete", "delete")])
def test_windows_script_path_routes_to_requested_file(command_sender, command, expected_action):
    # Given: a Windows-separated script path.
    args = [command, r"Assets\Scripts\Foo.cs"] + (["--force"] if command == "delete" else [])
    # When: the actual Click command runs.
    result = CliRunner().invoke(script_cli.script, args)
    # Then: Unity receives its supported locator/action.
    assert result.exit_code == 0, result.output
    assert command_sender.call_args.args[:2] == (
        "manage_script",
        {"action": expected_action, "name": "Foo", "path": "Assets/Scripts"},
    )


def test_edit_uses_unity_manage_script_action(command_sender):
    # Given: the documented CLI text edit payload.
    edits = [{"startLine": 1, "startCol": 1, "endLine": 1, "endCol": 2, "newText": "X"}]
    command_sender.side_effect = [
        {"success": True, "data": {"sha256": "a" * 64}},
        {"success": True, "data": {"editsApplied": 1}},
    ]
    # When: the CLI executes an edit.
    result = CliRunner().invoke(
        script_cli.script, ["edit", "Assets/Scripts/Foo.cs", "--edits", json.dumps(edits)]
    )
    # Then: it calls the real Unity command, not the Python-only MCP wrapper name.
    assert result.exit_code == 0, result.output
    assert command_sender.call_args.args[:2] == (
        "manage_script",
        {
            "action": "apply_text_edits",
            "name": "Foo",
            "path": "Assets/Scripts",
            "edits": edits,
            "precondition_sha256": "a" * 64,
        },
    )
    assert command_sender.call_count == 2
    assert command_sender.call_args_list[0].args[:2] == (
        "manage_script",
        {"action": "get_sha", "name": "Foo", "path": "Assets/Scripts"},
    )


@pytest.mark.parametrize(
    "data", [None, "unexpected", {}, {"sha256": False}, {"sha256": "not-a-hash"}]
)
def test_edit_rejects_missing_or_invalid_sha_without_mutating(command_sender, data):
    command_sender.return_value = {"success": True, "data": data}
    result = CliRunner().invoke(script_cli.script, ["edit", "Assets/Foo.cs", "--edits", "[]"])
    assert result.exit_code == 1
    assert json.loads(result.output)["success"] is False
    assert "SHA-256" in result.output
    assert command_sender.call_count == 1


def test_edit_keeps_failed_sha_lookup_and_does_not_mutate(command_sender):
    from cli.utils.connection import UnityCommandError

    failure = {"success": False, "message": "Script not found"}
    command_sender.side_effect = UnityCommandError(failure)
    result = CliRunner().invoke(script_cli.script, ["edit", "Assets/Foo.cs", "--edits", "[]"])
    assert result.exit_code == 1
    assert json.loads(result.output) == failure
    assert command_sender.call_count == 1


def test_validate_uses_unity_manage_script_action(command_sender):
    # Given: a script path and standard validation.
    # When: the CLI executes validation.
    result = CliRunner().invoke(
        script_cli.script, ["validate", "Assets/Scripts/Foo.cs", "--level", "standard"]
    )
    # Then: the supported Unity action gets the name/directory locator.
    assert result.exit_code == 0, result.output
    assert command_sender.call_args.args[:2] == (
        "manage_script",
        {"action": "validate", "name": "Foo", "path": "Assets/Scripts", "level": "standard"},
    )


def test_read_respects_requested_line_window(command_sender):
    # Given: Unity's read action returns the full source.
    # When: the CLI requests only the second line.
    result = CliRunner().invoke(
        script_cli.script, ["read", "Assets/Foo.cs", "--start-line", "2", "--line-count", "1"]
    )
    # Then: output contains precisely the requested window, with no ignored wire fields.
    assert result.exit_code == 0, result.output
    import json

    assert json.loads(result.output)["data"]["contents"] == "second\n"
    assert command_sender.call_args.args[1] == {
        "action": "read",
        "name": "Foo",
        "path": "Assets",
        "start_line": 2,
        "line_count": 1,
    }


@pytest.mark.parametrize(
    "option,value", [("--start-line", "0"), ("--start-line", "-1"), ("--line-count", "0")]
)
def test_read_rejects_nonpositive_line_bounds(command_sender, option, value):
    # Given: a line bound that cannot name a 1-based window.
    # When: Click parses it.
    result = CliRunner().invoke(script_cli.script, ["read", "Assets/Foo.cs", option, value])
    # Then: validation fails before Unity is contacted.
    assert result.exit_code == 2
    command_sender.assert_not_called()


@pytest.mark.parametrize("encoded", [False, True])
def test_read_native_window_is_not_sliced_twice(command_sender, encoded):
    import base64

    contents = "한😀\r\n"
    data = {"lineWindowApplied": True, "sha256": "b" * 64, "contentsEncoded": encoded}
    if encoded:
        data["encodedContents"] = base64.b64encode(contents.encode()).decode()
    else:
        data["contents"] = contents
    command_sender.return_value = {"success": True, "data": data}
    result = CliRunner().invoke(
        script_cli.script, ["read", "Assets/Foo.cs", "--start-line", "2", "--line-count", "1"]
    )
    assert result.exit_code == 0, result.output
    response = json.loads(result.output)["data"]
    assert response["contents"] == contents
    assert response["sha256"] == "b" * 64
    if encoded:
        assert base64.b64decode(response["encodedContents"]).decode() == contents


def test_edit_forwards_observed_sha_without_a_fresh_lookup(command_sender):
    sha = "AB" * 32
    command_sender.return_value = {"success": True, "data": {}}
    result = CliRunner().invoke(
        script_cli.script, ["edit", "Assets/Foo.cs", "--edits", "[]", "--expected-sha", sha]
    )
    assert result.exit_code == 0, result.output
    assert command_sender.call_count == 1
    assert command_sender.call_args.args[1]["precondition_sha256"] == sha


def test_edit_rejects_invalid_expected_sha_before_contacting_unity(command_sender):
    result = CliRunner().invoke(
        script_cli.script, ["edit", "Assets/Foo.cs", "--edits", "[]", "--expected-sha", "bad"]
    )
    assert result.exit_code == 1
    command_sender.assert_not_called()


@pytest.mark.parametrize("format_type", ["json", "text"])
def test_legacy_encoded_read_preserves_unicode_and_crlf(monkeypatch, command_sender, format_type):
    import base64

    monkeypatch.setattr(script_cli, "get_config", lambda: CLIConfig(format=format_type))
    source = "one\r\n한😀\r\nlast"
    command_sender.return_value = {
        "success": True,
        "data": {
            "contentsEncoded": True,
            "encodedContents": base64.b64encode(source.encode()).decode(),
        },
    }
    result = CliRunner().invoke(
        script_cli.script, ["read", "Assets/Foo.cs", "--start-line", "2", "--line-count", "1"]
    )
    assert result.exit_code == 0, result.output
    if format_type == "json":
        data = json.loads(result.output)["data"]
        assert data["contents"] == "한😀\r\n"
        assert base64.b64decode(data["encodedContents"]).decode() == data["contents"]
    else:
        assert result.stdout_bytes == "한😀\r\n".encode("utf-8") + b"\n"


def test_edit_surfaces_stale_file_from_observed_sha(command_sender):
    from cli.utils.connection import UnityCommandError

    failure = {"success": False, "error": "stale_file", "data": {"status": "stale_file"}}
    command_sender.side_effect = UnityCommandError(failure)
    result = CliRunner().invoke(
        script_cli.script, ["edit", "Assets/Foo.cs", "--edits", "[]", "--expected-sha", "a" * 64]
    )
    assert result.exit_code == 1
    assert json.loads(result.output) == failure
    assert command_sender.call_count == 1


@pytest.mark.parametrize("command", ["code", "script"])
@pytest.mark.parametrize("format_type", ["text", "json"])
def test_read_preserves_crlf_in_real_stdout_subprocess(command, format_type):
    import os
    import subprocess
    import sys

    program = r"""
import importlib
import sys
from cli.utils.config import CLIConfig
module = importlib.import_module('cli.commands.' + sys.argv[1])
module.get_config = lambda: CLIConfig(format=sys.argv[2])
module.run_command = lambda *args: {'success': True, 'data': {'contents': 'first\r\n한😀\r\n'}}
getattr(module, sys.argv[1]).main(args=['read', 'Assets/Foo.cs', '-s', '2', '-n', '1'])
"""
    process = subprocess.run(
        [sys.executable, "-c", program, command, format_type],
        capture_output=True,
        env={**os.environ, "PYTHONIOENCODING": "utf-8"},
        check=False,
    )
    assert process.returncode == 0, process.stderr.decode("utf-8", "replace")
    if format_type == "json":
        assert json.loads(process.stdout) == {"success": True, "data": {"contents": "한😀\r\n"}}
    else:
        assert process.stdout == "한😀\r\n".encode("utf-8") + b"\n"


@pytest.mark.parametrize("format_type", ["text", "table", "json"])
@pytest.mark.parametrize(
    "phase,explicit", [("get_sha", False), ("apply_text_edits", False), ("apply_text_edits", True)]
)
@pytest.mark.parametrize(
    "case",
    [
        "clean",
        "legacy",
        "pending",
        "error",
        "unknown",
        "missing",
        "wrong_path",
        "handler_error",
        "refusal",
        "not_started",
        "truncated",
        "wrapper_path",
        "wrong_uri",
        "matching_uri",
        "negative_status",
        "negative_success",
        "wrong_outer_sha",
        "preview",
        "unapplied",
    ],
)
def test_script_edit_binds_both_confirmations(monkeypatch, format_type, phase, explicit, case):
    from cli.utils import connection

    config = CLIConfig(format=format_type, unity_instance="Owned@" + "a" * 16)
    monkeypatch.setattr(script_cli, "get_config", lambda: config)
    monkeypatch.setattr(connection, "get_config", lambda: config)
    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    actions = []

    def respond(request):
        params = json.loads(request.content)["params"]
        action = params["action"]
        actions.append(action)
        data = (
            {"sha256": "a" * 64}
            if action == "get_sha"
            else {"source_saved": True, "editsApplied": 1}
        )
        handler = {"success": True, "data": data}
        reply = {"status": "success", "result": handler}
        if action == phase:
            if case != "legacy":
                data["path"] = "Assets/Foo.cs"
            if case == "pending":
                reply["_mcp_status"] = "pending"
            elif case == "error":
                reply["status"] = "error"
            elif case == "unknown":
                reply["dispatch"] = "unknown"
            elif case == "wrong_path":
                data["path"] = "Assets/Other.cs"
            elif case == "wrapper_path":
                reply["data"] = {"path": "Assets/Other.cs"}
            elif case == "wrong_uri":
                data["uri"] = "mcpforunity://path/Assets/Other.cs"
            elif case == "matching_uri":
                data["uri"] = "mcpforunity://path-v2/Assets/Foo.cs"
            elif case == "negative_status":
                data["status"] = "error"
            elif case == "negative_success":
                data["success"] = False
            elif case == "wrong_outer_sha":
                data["sha256"] = "a" * 64
                reply["data"] = {"sha256": "b" * 64}
            elif case == "preview":
                data["preview"] = True
            elif case == "unapplied":
                data["applied"] = False
            elif case == "refusal":
                data["started"] = False
            elif case == "not_started":
                data["execution"] = "not_started"
            elif case == "truncated":
                data.update(
                    reason="response_payload_limit", execution="completed", retry_safe=False
                )
            elif case == "handler_error":
                handler["error"] = "unconfirmed"
            elif case == "missing":
                reply = {"data": data}
        return httpx.Response(200, json=reply)

    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    args = [
        "edit",
        "Assets/Foo.cs",
        "--edits",
        '[{"startLine":1,"startCol":1,"endLine":1,"endCol":1,"newText":"// "}]',
    ]
    if explicit:
        args.extend(["--expected-sha", "a" * 64])
    result = CliRunner().invoke(script_cli.script, args)
    # A SHA read has no requested write. A legacy applied=false flag is harmless there.
    ok = case in ("clean", "legacy", "matching_uri") or case == "unapplied" and phase == "get_sha"
    assert result.exit_code == (0 if ok else 1), result.output
    assert actions.count("get_sha") == int(not explicit)
    assert actions.count("apply_text_edits") == int(ok or phase != "get_sha")
    if format_type == "json":
        assert json.loads(result.stdout)["success"] is ok
    else:
        assert ("Applied edits" in result.output) is ok

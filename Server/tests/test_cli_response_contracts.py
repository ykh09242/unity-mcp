"""CLI regressions using real HTTP decoding and Unity's dispatcher envelope."""

import json

import httpx
import pytest
from click.testing import CliRunner

from cli.main import cli
from cli.utils import connection
from tests.batch_fixtures import successful_batch


@pytest.fixture
def command_response(monkeypatch):
    requests = []
    response = {"success": True, "data": {}}
    client_type = httpx.AsyncClient

    def respond(request):
        if request.method == "GET":
            requests.append({"method": "GET", "path": request.url.path})
            return httpx.Response(200, json={"success": True, "tools": [{"name": "BuildPipeline"}]})
        requests.append(json.loads(request.content))
        return httpx.Response(200, json=response)

    monkeypatch.setattr(
        connection.httpx,
        "AsyncClient",
        lambda **_options: client_type(transport=httpx.MockTransport(respond)),
    )
    monkeypatch.setattr(connection, "_auth_headers", lambda config: {})
    return response, requests


@pytest.mark.parametrize(
    "command",
    [
        ["asset", "info", "Assets/Missing.asset"],
        ["component", "add", "Cube", "MissingComponent"],
        ["raw", "manage_asset", '{"action":"get_info"}'],
    ],
)
@pytest.mark.parametrize("wrapped", [False, True])
def test_domain_failure_exits_nonzero_and_preserves_json(command_response, command, wrapped):
    response, requests = command_response
    failure = {"success": False, "error": "Target not found", "data": {"target": "Missing"}}
    response.clear()
    response.update({"status": "success", "result": failure} if wrapped else failure)
    result = CliRunner().invoke(cli, ["--format", "json", *command])
    assert result.exit_code == 1, result.output
    assert json.loads(result.stdout) == failure
    assert len(requests) == 1


def test_dispatcher_error_exits_nonzero(command_response):
    response, _ = command_response
    response.clear()
    response.update({"status": "error", "error": "Tool disabled"})
    result = CliRunner().invoke(cli, ["--format", "json", "raw", "disabled"])
    assert result.exit_code == 1
    assert json.loads(result.stdout)["error"] == "Tool disabled"


def test_success_envelope_is_normalized_and_keeps_instance(command_response):
    response, requests = command_response
    response.clear()
    response.update(
        {"status": "success", "result": {"success": True, "data": {"path": "Assets/A.asset"}}}
    )
    result = CliRunner().invoke(
        cli, ["--instance", "Project@abc", "--format", "json", "asset", "info", "Assets/A.asset"]
    )
    assert result.exit_code == 0, result.output
    assert json.loads(result.stdout) == response["result"]
    assert requests[0]["unity_instance"] == "Project@abc"


@pytest.mark.parametrize("mode", ["run", "inline"])
@pytest.mark.parametrize("count", [100, 101, 1000])
def test_batch_accepts_editor_supported_sizes(command_response, tmp_path, mode, count):
    response, requests = command_response
    commands = [{"tool": "manage_scene", "params": {"action": "get_active"}}] * count
    response.update(successful_batch(commands))
    path = tmp_path / "commands.json"
    path.write_text(json.dumps(commands))
    argument = str(path) if mode == "run" else json.dumps(commands)
    result = CliRunner().invoke(cli, ["batch", mode, argument])
    assert result.exit_code == 0, result.output
    assert len(requests) == 1
    assert requests[0]["params"]["commands"] == commands


@pytest.mark.parametrize("mode", ["run", "inline"])
def test_batch_failure_preserves_partial_results(command_response, tmp_path, mode):
    response, _ = command_response
    failure = {
        "success": False,
        "error": "One command failed",
        "data": {
            "results": [
                {
                    "tool": "manage_scene",
                    "callSucceeded": False,
                    "result": {"success": False, "error": "Failed"},
                }
            ],
            "callSuccessCount": 0,
            "callFailureCount": 1,
        },
    }
    response.clear()
    response.update({"status": "success", "result": failure})
    commands = [{"tool": "manage_scene", "params": {}}]
    path = tmp_path / "commands.json"
    path.write_text(json.dumps(commands))
    argument = str(path) if mode == "run" else json.dumps(commands)
    result = CliRunner().invoke(cli, ["--format", "json", "batch", mode, argument])
    assert result.exit_code == 1, result.output
    assert json.loads(result.stdout) == failure


def test_batch_run_counts_call_success_and_null_results(command_response, tmp_path):
    response, _ = command_response
    response["data"] = {
        "results": [{"tool": "custom", "callSucceeded": True, "result": None}],
        "callSuccessCount": 1,
        "callFailureCount": 0,
    }
    path = tmp_path / "commands.json"
    path.write_text('[{"tool":"custom","params":{}}]')
    result = CliRunner().invoke(cli, ["batch", "run", str(path)])
    assert result.exit_code == 0, result.output
    assert "All 1 commands completed successfully" in result.output


def test_batch_run_json_is_one_document(command_response, tmp_path):
    response, _ = command_response
    response.update(successful_batch([{"tool": "custom"}]))
    path = tmp_path / "commands.json"
    path.write_text('[{"tool":"custom","params":{}}]')
    result = CliRunner().invoke(cli, ["--format", "json", "batch", "run", str(path)])
    assert result.exit_code == 0, result.output
    assert json.loads(result.stdout) == response


@pytest.mark.parametrize(
    "command",
    [
        ["gameobject", "find", "Player"],
        ["gameobject", "create", "Player"],
        ["scene", "active"],
        ["scene", "save"],
        ["editor", "play"],
        ["asset", "mkdir", "Assets/New"],
        ["component", "set", "Cube", "Transform", "position", "[1,2,3]"],
    ],
)
def test_other_domains_propagate_operation_failure(command_response, command):
    response, requests = command_response
    response.clear()
    response.update(
        {"status": "success", "result": {"success": False, "error": "Operation failed"}}
    )
    result = CliRunner().invoke(cli, command)
    assert result.exit_code == 1, result.output
    assert "Operation failed" in result.output
    assert len(requests) == 1


def test_custom_tool_failure_retains_suggestions(command_response):
    response, requests = command_response
    response.clear()
    response.update({"success": False, "error": "Tool BuildPipline not found"})
    result = CliRunner().invoke(cli, ["editor", "custom-tool", "BuildPipline"])
    assert result.exit_code == 1, result.output
    assert "BuildPipeline" in result.output
    assert requests[1] == {"method": "GET", "path": "/api/custom-tools"}


@pytest.mark.parametrize("mode", ["run", "inline"])
def test_batch_over_hard_ceiling_does_not_send(command_response, tmp_path, mode):
    _, requests = command_response
    commands = [{"tool": "manage_scene", "params": {}}] * 1001
    path = tmp_path / "commands.json"
    path.write_text(json.dumps(commands))
    argument = str(path) if mode == "run" else json.dumps(commands)
    result = CliRunner().invoke(cli, ["batch", mode, argument])
    assert result.exit_code == 1
    assert "Maximum 1000 commands per batch, got 1001" in result.output
    assert requests == []


@pytest.mark.parametrize("mode", ["run", "inline"])
@pytest.mark.parametrize("output_format", ["text", "json", "table"])
def test_batch_preserves_selected_editors_lower_limit_refusal(
    command_response, tmp_path, mode, output_format
):
    # Given a selected Editor whose configured limit rejects this admitted batch.
    response, requests = command_response
    failure = {
        "success": False,
        "error": (
            "A maximum of 100 commands are allowed per batch "
            "(configurable in MCP Tools window, hard max 1000)."
        ),
        "data": {"requestedCount": 101, "attemptedCount": 0, "notRunCount": 101},
    }
    response.clear()
    response.update({"status": "success", "result": failure})
    commands = [{"tool": "manage_scene", "params": {"action": "get_active"}}] * 101
    path = tmp_path / "commands.json"
    path.write_text(json.dumps(commands), encoding="utf-8")
    argument = str(path) if mode == "run" else json.dumps(commands)

    # When the dedicated CLI sends the batch through the real HTTP helper.
    result = CliRunner().invoke(
        cli,
        ["--instance", "Selected@abc", "--format", output_format, "batch", mode, argument],
    )

    # Then the native refusal retains its diagnostics and failure exit status.
    assert result.exit_code == 1, result.output
    assert requests == [
        {
            "type": "batch_execute",
            "unity_instance": "Selected@abc",
            "params": {"commands": commands},
        }
    ]
    if output_format == "json":
        assert json.loads(result.stdout) == failure
    else:
        assert failure["error"] in result.output
        assert "All " not in result.output


def test_raw_custom_payload_without_status_is_not_failure(command_response):
    response, _ = command_response
    response.clear()
    response.update({"payload": "custom result"})
    result = CliRunner().invoke(cli, ["--format", "json", "raw", "custom"])
    assert result.exit_code == 0
    assert json.loads(result.stdout) == response


@pytest.mark.parametrize(
    "payload",
    [[1, 2], [], "owned", "", 42, 0, True, False, None, {}, {"data": [1], "label": "owned"}],
)
def test_raw_native_envelope_keeps_business_values(command_response, payload):
    response, requests = command_response
    response.clear()
    response.update({"status": "success", "result": payload})

    result = CliRunner().invoke(cli, ["--format", "json", "raw", "owned_custom"])

    assert result.exit_code == 0, result.output
    document = json.loads(result.stdout)
    assert document["success"] is True
    assert document["data"] == payload
    assert type(document["data"]) is type(payload)
    assert requests == [{"type": "owned_custom", "params": {}}]


@pytest.mark.parametrize("output_format", ["text", "json", "table"])
def test_raw_message_only_success_remains_visible(command_response, output_format):
    response, requests = command_response
    response.clear()
    response.update({"success": True, "message": "Game paused."})

    result = CliRunner().invoke(
        cli, ["--format", output_format, "raw", "manage_editor", '{"action":"pause"}']
    )

    assert result.exit_code == 0, result.output
    assert result.stdout.count("Game paused.") == 1
    if output_format == "json":
        assert json.loads(result.stdout) == {"success": True, "message": "Game paused."}
    assert requests == [{"type": "manage_editor", "params": {"action": "pause"}}]


@pytest.mark.parametrize(
    ("rows", "expected"),
    [
        (
            [{"name": "First"}, {"name": "Second", "diagnostic": "LaterField"}],
            ["First", "Second", "diagnostic", "LaterField"],
        ),
        ([["First"], ["Second", "LaterCell"]], ["First", "Second", "LaterCell"]),
        ([[], ["LaterCell"]], ["LaterCell"]),
        ([{"name": "First"}, None, ["LaterCell"], 42], ["First", "None", "LaterCell", "42"]),
    ],
)
def test_raw_table_preserves_heterogeneous_visible_rows(command_response, rows, expected):
    response, requests = command_response
    response["data"] = rows
    result = CliRunner().invoke(
        cli,
        [
            "--host",
            "127.0.0.1",
            "--port",
            "8080",
            "--timeout",
            "30",
            "--instance",
            "Owned@fixture",
            "--format",
            "table",
            "raw",
            "owned_tool",
        ],
    )
    assert result.exit_code == 0, (result.exception, result.output)
    assert result.stderr == ""
    for value in expected:
        assert value in result.stdout, result.stdout
    assert requests == [{"type": "owned_tool", "params": {}, "unity_instance": "Owned@fixture"}]


@pytest.mark.parametrize("failure", ["http", "connect", "timeout"])
def test_transport_errors_still_exit_nonzero(monkeypatch, failure):
    client_type = httpx.AsyncClient

    def respond(request):
        if failure == "connect":
            raise httpx.ConnectError("Unavailable", request=request)
        if failure == "timeout":
            raise httpx.ReadTimeout("Too slow", request=request)
        return httpx.Response(503, json={"success": False, "error": "No Unity connected"})

    monkeypatch.setattr(
        connection.httpx,
        "AsyncClient",
        lambda **_options: client_type(transport=httpx.MockTransport(respond)),
    )
    monkeypatch.setattr(connection, "_auth_headers", lambda config: {})
    result = CliRunner().invoke(cli, ["scene", "active"])
    assert result.exit_code == 1
    assert {"http": "HTTP error", "connect": "Cannot connect", "timeout": "timed out"}[
        failure
    ] in result.output


@pytest.mark.parametrize("mode", ["run", "inline"])
@pytest.mark.parametrize("output_format", ["text", "table"])
def test_batch_text_failure_shows_indexed_execution_and_rollback(
    command_response, tmp_path, mode, output_format
):
    response, _ = command_response
    response.clear()
    response.update(
        {
            "success": False,
            "error": "Batch partially executed",
            "data": {
                "partialExecution": True,
                "rollbackStatus": "failed",
                "results": [
                    {
                        "index": 0,
                        "tool": "owned_mutation",
                        "callSucceeded": True,
                        "result": {"success": True},
                    },
                    {
                        "index": 1,
                        "tool": "owned_mutation",
                        "callSucceeded": False,
                        "result": {
                            "success": False,
                            "error": "The second mutation failed after dispatch",
                        },
                    },
                ],
            },
        }
    )
    commands = [{"tool": "owned_mutation", "params": {}}] * 2
    path = tmp_path / "commands.json"
    path.write_text(json.dumps(commands))
    argument = str(path) if mode == "run" else json.dumps(commands)
    result = CliRunner().invoke(cli, ["--format", output_format, "batch", mode, argument])
    assert result.exit_code == 1
    for detail in (
        "partialExecution: True",
        "rollbackStatus: failed",
        "[0]",
        "[1]",
        "callSucceeded: True",
        "callSucceeded: False",
        "The second mutation failed after dispatch",
    ):
        assert detail in result.output, result.output


def test_failure_details_are_bounded_and_json_remains_lossless():
    from cli.utils.output import format_output

    failure = {
        "success": False,
        "error": "failed",
        "data": {
            "rows": [{"error": "x" * 10000, "nested": {"deeper": {"value": "y" * 10000}}}] * 200
        },
    }
    rendered = format_output(failure)
    assert "rows" in rendered
    assert "omitted" in rendered or "more" in rendered
    assert len(rendered) < 20000
    assert json.loads(format_output(failure, "json")) == failure


@pytest.mark.parametrize("output_format", ["text", "json"])
@pytest.mark.parametrize("command", [["scene", "save"], ["tool", "list"]])
@pytest.mark.parametrize("status_code", [404, 409])
@pytest.mark.parametrize("selector", [None, "Same@aaa"])
def test_target_refusal_preserves_available_instances_and_failure_status(
    monkeypatch, output_format, command, status_code, selector
):
    failure = {
        "success": False,
        "error": "Select an exact target",
        "data": {"dispatch": "not_dispatched", "available_instances": ["Same@aaa", "Same@bbb"]},
    }
    client_type = httpx.AsyncClient
    requests = []

    def respond(request):
        requests.append(request)
        return httpx.Response(status_code, json=failure)

    monkeypatch.setattr(
        connection.httpx,
        "AsyncClient",
        lambda **_options: client_type(transport=httpx.MockTransport(respond)),
    )
    monkeypatch.setattr(connection, "_auth_headers", lambda config: {})
    arguments = ["--no-project-context", "--format", output_format]
    if selector:
        arguments.extend(["--instance", selector])
    result = CliRunner().invoke(cli, [*arguments, *command])
    assert result.exit_code == 1
    assert len(requests) == 1
    if command[0] == "tool":
        assert requests[0].url.path == "/api/custom-tools"
        assert requests[0].url.params.get("instance") == selector
    if output_format == "json":
        assert json.loads(result.stdout) == failure
    else:
        assert "Same@aaa" in result.output and "Same@bbb" in result.output
        assert "not_dispatched" in result.output


def test_tool_inventory_success_retains_json_and_explicit_target(monkeypatch):
    inventory = {"success": True, "project_id": "aaa", "tools": [{"name": "OwnedTool"}]}
    requests = []
    client_type = httpx.AsyncClient

    def respond(request):
        requests.append(request)
        return httpx.Response(200, json=inventory)

    monkeypatch.setattr(
        connection.httpx,
        "AsyncClient",
        lambda **_options: client_type(transport=httpx.MockTransport(respond)),
    )
    monkeypatch.setattr(connection, "_auth_headers", lambda config: {})
    result = CliRunner().invoke(
        cli, ["--no-project-context", "--format", "json", "--instance", "Same@aaa", "tool", "list"]
    )
    assert result.exit_code == 0, result.output
    assert json.loads(result.stdout) == inventory
    assert len(requests) == 1
    assert requests[0].url.path == "/api/custom-tools"
    assert requests[0].url.params.get("instance") == "Same@aaa"


@pytest.mark.parametrize("failure", ["http", "non_json_refusal", "connect", "timeout"])
def test_tool_inventory_transport_errors_remain_failures(monkeypatch, failure):
    requests = []
    client_type = httpx.AsyncClient

    def respond(request):
        requests.append(request)
        if failure == "connect":
            raise httpx.ConnectError("Unavailable", request=request)
        if failure == "timeout":
            raise httpx.ReadTimeout("Too slow", request=request)
        if failure == "non_json_refusal":
            return httpx.Response(409, text="Server unavailable")
        return httpx.Response(503, json={"success": False, "error": "No Unity connected"})

    monkeypatch.setattr(
        connection.httpx,
        "AsyncClient",
        lambda **_options: client_type(transport=httpx.MockTransport(respond)),
    )
    monkeypatch.setattr(connection, "_auth_headers", lambda config: {})
    result = CliRunner().invoke(cli, ["--no-project-context", "--format", "json", "tool", "list"])
    assert result.exit_code == 1
    assert len(requests) == 1
    assert result.stderr == ""
    failure_document = json.loads(result.stdout)
    assert failure_document["success"] is False
    assert failure_document["code"] == "connection_error"
    assert failure_document["error"]


def test_large_batch_failure_keeps_execution_summary_before_bounded_outcomes():
    from cli.utils.output import format_output

    response = {
        "success": False,
        "error": "Partial batch",
        "data": {
            "results": [
                {
                    "index": index,
                    "callSucceeded": False,
                    "result": {"success": False, "error": "Owned failure"},
                }
                for index in range(100)
            ],
            "partialExecution": True,
            "rollbackStatus": "not_attempted",
        },
    }
    rendered = format_output(response)
    assert "partialExecution: True" in rendered
    assert "rollbackStatus: not_attempted" in rendered
    assert "[0]" in rendered
    assert "omitted" in rendered


@pytest.mark.parametrize(
    ("options", "pagination"),
    [
        ([], {"cursor": 0}),
        (["--cursor", "25"], {"cursor": 25}),
        (["--scene-scope", "active"], {"scene_scope": "active"}),
        (
            ["--scene-scope", "all_loaded", "--cursor", "a1" * 16],
            {"scene_scope": "all_loaded", "cursor": "a1" * 16},
        ),
    ],
)
def test_gameobject_find_dispatches_legacy_offsets_and_scoped_tokens(
    command_response, options, pagination
):
    _, requests = command_response
    result = CliRunner().invoke(cli, ["gameobject", "find", "Enemy", "--limit", "12", *options])
    assert result.exit_code == 0, result.output
    assert requests == [
        {
            "type": "find_gameobjects",
            "params": {
                "searchMethod": "by_name",
                "searchTerm": "Enemy",
                "includeInactive": False,
                "pageSize": 12,
                **pagination,
            },
        }
    ]


@pytest.mark.parametrize(
    "options",
    [
        ["--cursor", "not-an-offset"],
        ["--scene-scope", "active", "--cursor", "0"],
        ["--scene-scope", "all_loaded", "--cursor", "g" * 32],
        ["--scene-scope", "active", "--limit", "501"],
    ],
)
def test_gameobject_find_rejects_invalid_pagination_without_dispatch(command_response, options):
    _, requests = command_response
    result = CliRunner().invoke(cli, ["gameobject", "find", "Enemy", *options])
    assert result.exit_code == 2, result.output
    assert requests == []

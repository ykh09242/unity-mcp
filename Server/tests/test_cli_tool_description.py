"""Tool inspection has one additive CLI contract and never invokes a tool."""

import json
from types import SimpleNamespace
from unittest.mock import AsyncMock

from click.testing import CliRunner
import pytest

from tests.test_http_command_outcome import command_hub  # pylint: disable=unused-import


@pytest.mark.parametrize("command", ["describe", "schema"])
def test_tool_inspection_is_advertised_without_connection(command):
    from cli.main import cli

    result = CliRunner().invoke(cli, ["tool", command, "--help"])
    assert result.exit_code == 0, result.output
    assert "--protocol" in result.output
    assert "NAME" in result.output


@pytest.mark.parametrize("command", ["describe", "schema"])
@pytest.mark.parametrize("name", ["", "has space", "has/slash", "bad\nname", "x" * 129])
def test_invalid_name_refuses_before_auth_or_sdk(monkeypatch, command, name):
    from cli.main import cli
    import cli.utils.connection as connection

    monkeypatch.setattr(
        connection, "_auth_headers", lambda *_: pytest.fail("invalid name read auth")
    )
    result = CliRunner().invoke(cli, ["--format", "json", "tool", command, name])
    assert result.exit_code == 2, result.output


def test_schema_output_is_complete_json_even_with_table_preference(monkeypatch):
    from cli.main import cli
    import cli.utils.tool_description as inspection

    enum = [f"choice_{index}" for index in range(80)]
    payload = {
        "schema_version": "unity-mcp/tool-description@1",
        "name": "fixture",
        "exit_code": 0,
        "advertised": True,
        "tool": {
            "name": "fixture",
            "inputSchema": {"type": "object", "properties": {"choice": {"enum": enum}}},
        },
    }
    inspect = AsyncMock(return_value=SimpleNamespace(exit_code=0, model_dump=lambda **_: payload))
    monkeypatch.setattr(inspection, "inspect_tool", inspect)
    result = CliRunner().invoke(
        cli,
        [
            "--format",
            "table",
            "--instance",
            "Fixture@aaaa1111",
            "tool",
            "schema",
            "fixture",
            "--protocol",
            "legacy",
        ],
    )
    assert result.exit_code == 0, result.output
    assert json.loads(result.stdout) == payload
    assert inspect.await_args.args[0].unity_instance == "Fixture@aaaa1111"
    assert inspect.await_args.args[1] == "fixture"
    assert inspect.await_args.kwargs == {"protocol": "legacy"}


@pytest.mark.parametrize("code", [0, 1, 3])
def test_describe_preserves_structured_receipt_and_exit(monkeypatch, code):
    from cli.main import cli
    import cli.utils.tool_description as inspection

    payload = {"name": "fixture", "advertised": None, "exit_code": code, "reason": "unknown"}
    monkeypatch.setattr(
        inspection,
        "inspect_tool",
        AsyncMock(return_value=SimpleNamespace(exit_code=code, model_dump=lambda **_: payload)),
    )
    result = CliRunner().invoke(cli, ["--format", "json", "tool", "describe", "fixture"])
    assert result.exit_code == code
    assert json.loads(result.stdout) == payload


@pytest.mark.parametrize("group", ["tool", "custom_tool"])
def test_existing_custom_list_alias_keeps_endpoint_contract(monkeypatch, group):
    from cli.main import cli
    import cli.commands.tool as command

    payload = {"success": True, "tools": [{"name": "old_custom"}]}
    calls = []
    monkeypatch.setattr(
        command, "run_list_custom_tools", lambda config: calls.append(config) or payload
    )
    result = CliRunner().invoke(cli, ["--format", "json", group, "list"])
    assert result.exit_code == 0, result.output
    assert json.loads(result.stdout) == payload
    assert len(calls) == 1


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "command,case,code,reason",
    [
        ("describe", "match", 0, "advertised"),
        ("schema", "hash", 0, "advertised"),
        ("describe", "mismatch", 1, "project_mismatch"),
        ("schema", "unsupported", 3, "project_guard_unsupported"),
        ("describe", "disconnect", 1, "project_guard_unavailable"),
        ("schema", "replacement", 3, "project_selection_changed"),
    ],
)
async def test_tool_inspection_only_publishes_schema_for_verified_project(
    command_hub, monkeypatch, tmp_path, command, case, code, reason
):
    from copy import copy

    import anyio
    from fastmcp.server.middleware import Middleware
    from starlette.websockets import WebSocketState

    from cli.main import cli
    from tests.http.test_doctor import doctor_server, install_native_replies, observations
    from tests.http.test_project_capabilities import capability_server
    from tests.test_cli_doctor import live_mcp
    from transport.plugin_hub import PluginHub

    # Given two project roots and a server whose explicit selection resolves to B.
    project_a, project_b = (tmp_path / name for name in ("Project A", "Project B"))
    for root in (project_a, project_b):
        (root / "Assets").mkdir(parents=True)
        (root / "ProjectSettings").mkdir()
        (root / "ProjectSettings" / "ProjectVersion.txt").touch()
    target_hash = "bbbbaaaa11112222"
    target = f"Project B@{target_hash}"
    other_hash = "aaaabbbb11112222"
    other = f"Project A@{other_hash}"
    await command_hub.registry.unregister("session")
    await command_hub.registry.register("other-session", "Project A", other_hash, "6000.3")
    other_socket = copy(command_hub.websocket)
    other_socket.state = copy(command_hub.websocket.state)
    other_socket.state.plugin_session_id = "other-session"
    other_socket.state.plugin_generation = "other-generation"
    PluginHub._connections["other-session"] = other_socket
    other_hub = SimpleNamespace(websocket=other_socket, endpoint=command_hub.endpoint, sent=[])
    other_values = observations()
    other_values["get_editor_state"]["unity"]["instance_id"] = other
    other_values["get_project_info"]["projectRoot"] = str(project_a)
    await install_native_replies(other_hub, other_values)
    await command_hub.registry.register("session", "Project B", target_hash, "6000.3")
    values = observations()
    values["get_editor_state"]["unity"]["instance_id"] = target
    values["get_project_info"]["projectRoot"] = str(project_b)
    await install_native_replies(command_hub, values)
    monkeypatch.setenv("UNITY_MCP_LOCAL_AUTH_TOKEN", "disposable-inspection-token")
    monkeypatch.delenv("UNITY_MCP_LOCAL_AUTH_TOKEN_FILE", raising=False)
    server = capability_server() if case == "unsupported" else doctor_server()

    @server.tool(name="guarded_fixture")
    async def fixture_tool() -> str:
        pytest.fail("tool inspection must not call the listed tool")

    class ReplaceSelectedRoute(Middleware):
        async def on_list_tools(self, context, call_next):
            tools = await call_next(context)
            if case == "disconnect":
                command_hub.websocket.client_state = WebSocketState.DISCONNECTED
            else:
                command_hub.websocket.state.plugin_generation = "replacement-generation"
            return tools

    if case in ("disconnect", "replacement"):
        server.add_middleware(ReplaceSelectedRoute())

    # When the public CLI uses a fresh SDK connection with an explicit root guard.
    trace = []
    async with live_mcp(server, trace) as port:
        result = await anyio.to_thread.run_sync(
            CliRunner().invoke,
            cli,
            [
                "--no-project-context",
                "--port",
                str(port),
                "--instance",
                target_hash if case == "hash" else target,
                "--expect-project",
                str(project_a if case == "mismatch" else project_b),
                "--format",
                "json",
                "tool",
                command,
                "guarded_fixture",
                "--protocol",
                "legacy",
            ],
        )

    # Then selection and schema reflect only a successful, stable project proof.
    assert result.exit_code == code, result.output
    receipt = json.loads(result.stdout)
    assert receipt["reason"] == reason
    assert receipt["selection_verified"] is (code == 0)
    assert str(tmp_path) not in result.output
    assert "tools/call" not in trace
    assert not other_hub.sent
    if case in ("mismatch", "unsupported"):
        assert "tools/list" not in trace
    if code == 0:
        assert receipt["advertised"] is True
        assert receipt["tool"]["name"] == "guarded_fixture"
    else:
        assert receipt["advertised"] is None
        assert receipt["tool"] is None
        assert receipt["project_descriptor"] is None

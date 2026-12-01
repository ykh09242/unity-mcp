"""Scene preparation and the registered handler agree on local request validation."""

import importlib
from unittest.mock import AsyncMock

from fastmcp import Client, FastMCP
from jsonschema import Draft202012Validator
import pytest


@pytest.mark.asyncio
@pytest.mark.parametrize("protocol", ["legacy", "2026-07-28"])
async def test_scene_preparation_obeys_the_handler_selector_contract(monkeypatch, protocol):
    from core.config import config
    from services.tools import register_all_tools

    monkeypatch.delenv("UNITY_MCP_TOOL_GROUPS", raising=False)
    monkeypatch.setenv("UNITY_MCP_TOOL_PROFILE", "core")
    monkeypatch.setattr(config, "transport_mode", "stdio")
    server = FastMCP("scene-lifecycle-contract")
    register_all_tools(server, project_scoped_tools=False)
    server.enable(tags={"group:legacy"}, components={"tool"})

    scene = importlib.import_module("services.tools.manage_scene")
    send = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(scene, "send_with_unity_instance", send)
    monkeypatch.setattr(scene, "get_unity_instance_from_context", AsyncMock(return_value="A@a"))
    monkeypatch.setattr(scene, "preflight", AsyncMock(return_value=None))

    cases = [
        ({"action": "load"}, False),
        ({"action": "load", "build_index": " -1 "}, False),
        ({"action": "close_scene"}, False),
        ({"action": "close_scene", "name": "Level", "scene_name": ""}, False),
        ({"action": "set_active_scene", "scene_path": ""}, False),
        ({"action": "move_to_scene", "target": "Root"}, False),
        ({"action": "move_to_scene", "scene_name": "Level", "target": ""}, False),
        ({"action": "create", "name": "Level", "template": "unsupported"}, False),
        ({"action": "create", "template": "empty"}, False),
        ({"action": "save", "path": "  "}, False),
        ({"action": "load", "build_index": " -000 "}, True),
        ({"action": "load", "build_index": 0}, True),
        ({"action": "load", "name": "Level"}, True),
        ({"action": "load", "path": "Assets/Level.unity", "build_index": -1}, True),
        ({"action": "close_scene", "name": "Level", "scene_name": None}, True),
        ({"action": "set_active_scene", "scene_name": "Level"}, True),
        ({"action": "move_to_scene", "target": 0, "scene_path": "Assets/Level.unity"}, True),
        ({"action": "create", "name": "Level", "template": "2D_Basic"}, True),
        ({"action": "create", "name": "Level", "template": ""}, True),
        ({"action": "save"}, True),
    ]
    async with Client(server, mode=protocol) as client:
        schemas = {tool.name: tool.input_schema for tool in await client.list_tools()}
        for tool in ("scene_lifecycle", "manage_scene"):
            validator = Draft202012Validator(schemas[tool])
            for arguments, valid in cases:
                before = send.await_count
                result = await client.call_tool(tool, arguments)
                assert result.structured_content["success"] is valid, (tool, arguments)
                assert send.await_count == before + int(valid), (tool, arguments)
                for draft in (
                    {"arguments": arguments},
                    {
                        "operation": arguments["action"],
                        "arguments": {
                            key: value for key, value in arguments.items() if key != "action"
                        },
                    },
                ):
                    prepared = await client.call_tool(
                        "manage_tools",
                        {"action": "prepare", "tool": tool, **draft},
                    )
                    assert prepared.structured_content["ready"] is valid, (tool, arguments)
                    if valid:
                        assert (
                            prepared.structured_content["prepared_call"]["arguments"] == arguments
                        )
                assert validator.is_valid(arguments) is valid, (tool, arguments)

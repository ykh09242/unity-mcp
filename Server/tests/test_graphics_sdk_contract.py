"""Check graphics failure and optional-value contracts using the real SDK."""

import os
from pathlib import Path
import subprocess
import sys
import textwrap


def test_graphics_sdk_preserves_rejected_bakes_and_optional_values():
    source = """
        import sys
        from unittest.mock import AsyncMock
        import anyio
        sys.path.insert(0, "src")
        from fastmcp import FastMCP, Client
        import services.tools as tools
        import services.tools.manage_graphics as graphics
        from services.registry import get_registered_tools

        async def scenario():
            graphics.get_unity_instance_from_context = AsyncMock(return_value="Selected@hash")
            captured = []
            response = {"success": False, "code": "bake_rejected", "error": "bake rejected"}
            async def send(fn, instance, command, params):
                assert instance == "Selected@hash" and command == "manage_graphics"
                captured.append(params)
                return response
            graphics.send_with_unity_instance = send
            metadata = [item for item in get_registered_tools() if item["name"] == "manage_graphics"]
            tools.discover_modules = lambda *args: []
            tools.get_registered_tools = lambda: metadata
            mcp = FastMCP("graphics-response-contract")
            tools.register_all_tools(mcp)
            mcp.enable(names={'manage_graphics'}, components={"tool"})
            for mode in ("2026-07-28", "legacy"):
                async with Client(mcp, mode=mode) as client:
                    for async_flag in (False, True):
                        result = await client.call_tool("manage_graphics", {"action": "bake_start", "async_bake": async_flag})
                        assert result.data == response, (mode, result)
                        assert captured[-1] == {"action": "bake_start", "async": async_flag}, captured[-1]
                    result = await client.call_tool("manage_graphics", {"action": "volume_create", "weight": 0, "priority": 0, "is_global": False, "profile_path": None})
                    assert captured[-1] == {"action": "volume_create", "weight": 0, "priority": 0, "is_global": False}, captured[-1]
                    result = await client.call_tool("manage_graphics", {"action": "bake_start", "async_bake": None})
                    assert captured[-1] == {"action": "bake_start"}, captured[-1]
                    response = {"success": True, "_mcp_status": "pending", "_mcp_poll_interval": 2.0, "data": {"mode": "async"}}
                    result = await client.call_tool("manage_graphics", {"action": "bake_start"})
                    assert result.data == response, result
                    response = {"success": True, "data": {"mode": "sync", "lightmapCount": 0}}
                    result = await client.call_tool("manage_graphics", {"action": "bake_start", "async_bake": False})
                    assert result.data == response, result
                    response = {"success": False, "code": "bake_rejected", "error": "bake rejected"}
                    before = len(captured)
                    result = await client.call_tool("manage_graphics", {"action": "invalid"})
                    assert result.data["success"] is False and len(captured) == before
        anyio.run(scenario)
    """
    result = subprocess.run(
        [sys.executable, "-c", textwrap.dedent(source)],
        cwd=Path(__file__).resolve().parents[1],
        env={**os.environ, "UNITY_MCP_DISABLE_TELEMETRY": "1"},
        capture_output=True,
        text=True,
        timeout=30,
    )
    assert result.returncode == 0, result.stdout + result.stderr


def test_graphics_sdk_renderer_aliases_and_capability_routes():
    """The real SDK admits snake/camel renderer selectors through narrowed tools."""
    source = """
        import sys
        from unittest.mock import AsyncMock
        import anyio
        sys.path.insert(0, "src")
        from fastmcp import FastMCP, Client
        import services.tools as tools
        import services.tools.manage_graphics as graphics
        import services.tools.capabilities
        from services.registry import get_registered_tools

        async def scenario():
            graphics.get_unity_instance_from_context = AsyncMock(return_value="Selected@hash")
            captured = []
            async def send(fn, instance, command, params):
                captured.append((command, params))
                return {"success": True, "data": {"execution": "unknown"}}
            graphics.send_with_unity_instance = send
            names = {"manage_render_pipeline", "manage_renderer_features", "manage_graphics", "manage_light_baking"}
            metadata = [item for item in get_registered_tools() if item["name"] in names]
            tools.discover_modules = lambda *args: []
            tools.get_registered_tools = lambda: metadata
            mcp = FastMCP("graphics-renderer-route-contract")
            tools.register_all_tools(mcp)
            mcp.enable(names=names, components={"tool"})
            for mode in ("2026-07-28", "legacy"):
                async with Client(mcp, mode=mode) as client:
                    for feature, action, public, native, value, other in (
                        ("manage_light_baking", "bake_start", "async_bake", "async", False, True),
                        ("manage_renderer_features", "feature_add", "feature_type", "type", "A", "B"),
                    ):
                        for tool in ("manage_graphics", feature):
                            result = await client.call_tool(tool, {"action": action, public: value})
                            assert result.data["success"], result
                            assert captured[-1] == (tool, {"action": action, native: value}), captured[-1]
                            for fields in ({public: value, native: other}, {native: other, public: value}):
                                before = len(captured)
                                rejected = await client.call_tool(tool, {"action": action, **fields}, raise_on_error=False)
                                assert rejected.is_error and len(captured) == before, (tool, fields, rejected)
                    for key in ("renderer_index", "rendererIndex"):
                        result = await client.call_tool("manage_render_pipeline", {"action": "pipeline_get_diagnostics", key: 0})
                        assert result.data["success"], result
                        assert captured[-1] == ("manage_render_pipeline", {"action": "pipeline_get_diagnostics", "renderer_index": 0}), captured[-1]
                        result = await client.call_tool("manage_renderer_features", {"action": "feature_list", key: 1, "index": 3})
                        assert result.data["success"], result
                        assert captured[-1] == ("manage_renderer_features", {"action": "feature_list", "renderer_index": 1, "index": 3}), captured[-1]
                        for invalid in (True, "1", -2, 1.5):
                            before = len(captured)
                            rejected = await client.call_tool("manage_render_pipeline", {"action": "pipeline_get_diagnostics", key: invalid}, raise_on_error=False)
                            assert rejected.is_error and len(captured) == before, (key, invalid, rejected)
        anyio.run(scenario)
    """
    result = subprocess.run(
        [sys.executable, "-c", textwrap.dedent(source)],
        cwd=Path(__file__).resolve().parents[1],
        env={**os.environ, "UNITY_MCP_DISABLE_TELEMETRY": "1"},
        capture_output=True,
        text=True,
        timeout=30,
    )
    assert result.returncode == 0, result.stdout + result.stderr


def test_graphics_batch_equal_aliases_reach_one_wire_value_through_both_protocols():
    source = """
        import importlib
        import sys
        from unittest.mock import AsyncMock
        import anyio
        sys.path.insert(0, "src")
        from fastmcp import FastMCP, Client
        import services.tools as tools
        from services.registry import get_registered_tools

        async def scenario():
            batch = importlib.import_module("services.tools.batch_execute")
            batch.get_unity_instance_from_context = AsyncMock(return_value="Selected@hash")
            batch._get_max_commands_from_editor_state = AsyncMock(return_value=100)
            captured = []
            refusal = {"success": False, "error": "Native operation is busy", "code": "operation_busy"}
            async def send(fn, instance, command, params, **options):
                assert instance == "Selected@hash"
                captured.append((command, params))
                return refusal.copy()
            batch.send_with_unity_instance = send
            names = {"batch_execute"}
            metadata = [item for item in get_registered_tools() if item["name"] in names]
            tools.discover_modules = lambda *args: []
            tools.get_registered_tools = lambda: metadata
            mcp = FastMCP("graphics-batch-alias-contract")
            tools.register_all_tools(mcp)
            mcp.enable(names=names, components={"tool"})
            for mode in ("2026-07-28", "legacy"):
                async with Client(mcp, mode=mode) as client:
                    for split, action, snake, camel, native, value, other in (
                        ("manage_light_baking", "bake_start", "async_bake", "asyncBake", "async", False, True),
                        ("manage_renderer_features", "feature_add", "feature_type", "featureType", "type", "A", "B"),
                    ):
                        for tool in ("manage_graphics", split):
                            for route, options, extra in (
                                ("batch_execute", {}, {}),
                                ("batch_validate", {"validate_only": True}, {}),
                                ("batch_validate", {"validate_only": True, "preview_scope": "targets"}, {"previewScope": "targets"}),
                                ("batch_apply_preview", {"preview": {"signature": "unchanged"}}, {"preview": {"signature": "unchanged"}}),
                            ):
                                for fields in ({snake: value, camel: value}, {camel: value, snake: value}):
                                    args = {"commands": [{"tool": tool, "params": {"action": action, **fields}}], **options}
                                    before = len(captured)
                                    result = await client.call_tool("batch_execute", args, raise_on_error=False)
                                    assert len(captured) == before + 1, (mode, tool, fields, result)
                                    assert captured[-1] == (route, {"commands": [{"tool": tool, "params": {"action": action, native: value}}], **extra})
                                for fields in ({snake: value, camel: other}, {camel: other, snake: value}):
                                    args = {"commands": [{"tool": tool, "params": {"action": action, **fields}}], **options}
                                    before = len(captured)
                                    result = await client.call_tool("batch_execute", args, raise_on_error=False)
                                    assert result.is_error and len(captured) == before, (mode, tool, fields, result)
        anyio.run(scenario)
    """
    result = subprocess.run(
        [sys.executable, "-c", textwrap.dedent(source)],
        cwd=Path(__file__).resolve().parents[1],
        env={**os.environ, "UNITY_MCP_DISABLE_TELEMETRY": "1"},
        capture_output=True,
        text=True,
        timeout=30,
    )
    assert result.returncode == 0, result.stdout + result.stderr

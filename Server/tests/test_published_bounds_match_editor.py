"""Published MCP schema bounds match the Editor limits they front."""

import importlib
import pytest
from fastmcp import Client, FastMCP

from fastmcp.tools import Tool


def _schema(module_name, function_name):
    module = importlib.import_module(module_name)
    return Tool.from_function(getattr(module, function_name)).parameters["properties"]


def test_profiler_targets_schema_admits_the_editor_limit_of_256():
    targets = _schema("services.tools.manage_profiler", "manage_profiler")["targets"]
    branches = targets.get("anyOf", [targets])
    array = next(branch for branch in branches if branch.get("type") == "array")
    assert array["minItems"] == 1
    assert array["maxItems"] == 256


@pytest.mark.asyncio
async def test_ui_expected_source_hash_describes_the_8_mib_patch_limit():
    importlib.import_module("services.tools.capabilities")
    from services.registry import get_registered_tools

    server = FastMCP("published-contract")
    for item in get_registered_tools():
        if item["name"] in {"manage_ui", "ui_source"}:
            server.tool(name=item["name"])(item["func"])
    async with Client(server) as client:
        descriptions = {
            tool.name: tool.input_schema["properties"]["expected_source_hash"]["description"]
            for tool in await client.list_tools()
        }
    assert set(descriptions) == {"manage_ui", "ui_source"}
    assert all("<=8 MiB" in description for description in descriptions.values())

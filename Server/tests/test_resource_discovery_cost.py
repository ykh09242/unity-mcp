"""Resource-only agent discovery keeps bindings without building tool descriptors."""

from importlib import import_module

from fastmcp import Client, FastMCP
from fastmcp.exceptions import AuthorizationError
from fastmcp.resources import TextResource
from fastmcp.server.middleware import Middleware
from fastmcp.tools import Tool
import pytest

from services.resource_inventory import register_catalog_observation
from services.tools import register_all_tools
from tests.test_http_command_outcome import command_hub as command_hub
from transport.unity_instance_middleware import UnityInstanceMiddleware


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["legacy", "2026-07-28"])
async def test_resources_only_agent_pages_match_full_tool_inventory(monkeypatch, mode):
    service = import_module("services.tools.manage_tools")
    app = FastMCP("resource directory")
    register_all_tools(app)
    game_view = "mcpforunity://editor/game-view-size"
    concrete = "mcpforunity://fixture/info"
    template = "mcpforunity://fixture/{part}"

    def unread(part=None):
        pytest.fail(f"Discovery executed a resource read: {part}")

    register_catalog_observation(app, game_view, unread)
    register_catalog_observation(app, concrete, unread)
    register_catalog_observation(app, template, unread)
    hidden = set()

    class VisibleTools(Middleware):
        async def on_list_tools(self, context, call_next):
            return [tool for tool in await call_next(context) if tool.name not in hidden]

    app.add_middleware(VisibleTools())
    get_tool = app.get_tool
    revoked = set()

    async def select_tool(name, *args, **kwargs):
        if name in revoked:
            raise AuthorizationError("Reader revoked")
        return await get_tool(name, *args, **kwargs)

    monkeypatch.setattr(app, "get_tool", select_tool)
    catalog_entries = service._catalog_entries
    to_mcp_tool = Tool.to_mcp_tool
    baseline = False
    descriptors = []

    def count(tool, *args, **kwargs):
        descriptors.append(tool.name)
        return to_mcp_tool(tool, *args, **kwargs)

    def observe_catalog(*args, **kwargs):
        if baseline:
            kwargs.pop("include_schemas", None)
        with monkeypatch.context() as probe:
            probe.setattr(Tool, "to_mcp_tool", count)
            return catalog_entries(*args, **kwargs)

    monkeypatch.setattr(service, "_catalog_entries", observe_catalog)

    async with Client(app, mode=mode, cache=False) as client:

        async def compare(tool, arguments):
            nonlocal baseline
            descriptors.clear()
            baseline = True
            expected = (await client.call_tool(tool, arguments)).structured_content
            assert "manage_tools" in descriptors
            descriptors.clear()
            baseline = False
            observed = (await client.call_tool(tool, arguments)).structured_content
            assert descriptors == []
            assert observed == expected
            return observed

        for tool, wrapper in (("search_unity_tools", {}), ("manage_tools", {"action": "search"})):
            query = {**wrapper, "selection": "agent", "route_surfaces": "resources", "limit": 1}
            for host, adapted, preferred in (
                ({}, True, True),
                ({"host_tool_names": []}, False, False),
                ({"host_tool_names": ["read_unity_resource"]}, False, True),
                (
                    {
                        "host_tool_evidence": {
                            "candidates": ["manage_tools"],
                            "present": [],
                            "complete": True,
                        }
                    },
                    False,
                    False,
                ),
            ):
                first = await compare(tool, {**query, **host})
                page, families = first, []
                while True:
                    assert page["offset"] == len(families)
                    (row,) = page["families"]
                    families.append(row["family"])
                    if page["next_offset"] is None:
                        assert "next_call" not in page
                        break
                    follow = page["next_call"]
                    page = await compare(follow["tool"], follow["arguments"])
                assert families == [game_view, concrete, template]
                for family, key in (
                    (concrete, "read_tool"),
                    (template, "read_after_expansion"),
                ):
                    opened = first["open_family"]
                    result = await compare(
                        opened["tool"],
                        {**opened["arguments"], opened["set_argument"]: family},
                    )
                    (binding,) = result["operations"]
                    assert (key in binding) is adapted
                    assert ("preferred_" + key in binding) is preferred

            first = await compare(tool, query)
            hidden.add("manage_editor")
            follow = first["next_call"]
            stale = await compare(follow["tool"], follow["arguments"])
            assert stale["error_code"] == "catalog_changed"
            restart = stale["restart_call"]
            restarted = await compare(restart["tool"], restart["arguments"])
            assert restarted["total"] == 2 and restarted["families"][0]["family"] == concrete
            hidden.clear()

            revoked.add("read_unity_resource")
            page = await compare(tool, {**query, "family": concrete})
            (binding,) = page["operations"]
            assert "read_tool" in binding and "preferred_read_tool" not in binding
            revoked.clear()


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["legacy", "2026-07-28"])
async def test_recommended_agent_page_size_keeps_scope_and_terminal_page(command_hub, mode):
    app = FastMCP("paged directory")
    app.add_middleware(UnityInstanceMiddleware())
    register_all_tools(app)
    resource_ids = [f"mcpforunity://fixture/{index:02d}" for index in range(23)]
    for uri in resource_ids:
        app.add_resource(TextResource(uri=uri, text="resource"))
    project = "Fixture@hash"
    host = ["manage_tools", "read_unity_resource"]

    async with Client(app, mode=mode, cache=False) as client:
        advertised = {tool.name: tool for tool in await client.list_tools()}
        reference = None
        for tool, wrapper in (("search_unity_tools", {}), ("manage_tools", {"action": "search"})):
            descriptor = advertised[tool]
            assert '{"selection": "agent", "limit": 20}' in descriptor.description
            assert descriptor.input_schema["properties"]["limit"]["default"] == 5
            for limit, size in ((None, 5), (20, 20), (2, 2)):
                arguments = {
                    **wrapper,
                    "selection": "agent",
                    "unity_instance": project,
                    "host_tool_names": host,
                    **({"limit": limit} if limit is not None else {}),
                }
                families, pages, fingerprint = [], 0, None
                while True:
                    response = (await client.call_tool(tool, arguments)).structured_content
                    if fingerprint is None:
                        fingerprint = response["catalog_fingerprint"]
                    assert response["catalog_fingerprint"] == fingerprint
                    assert response["offset"] == len(families)
                    assert len(response["families"]) == min(size, response["total"] - len(families))
                    pages += 1
                    families.extend(response["families"])
                    if response["next_offset"] is None:
                        assert "next_call" not in response and len(families) == response["total"]
                        break
                    assert response["next_offset"] == len(families)
                    follow = response["next_call"]
                    assert follow["tool"] == tool
                    arguments = follow["arguments"]
                    assert arguments["unity_instance"] == project
                    assert arguments["host_tool_names"] == host
                    assert arguments["limit"] == size
                assert pages == (len(families) + size - 1) // size
                assert [
                    row["family"] for row in families if row["kind"] == "resource"
                ] == resource_ids
                assert {name for row in families for name in row.get("tools", ())} == set(host)
                if reference is None:
                    reference = (families, fingerprint)
                assert (families, fingerprint) == reference
    assert command_hub.sent == []

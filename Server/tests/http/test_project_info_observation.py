"""Tools-only clients can read the same selected project as native resources/read."""

import json

import pytest
from fastmcp import Client
from fastmcp.exceptions import AuthorizationError, ToolError
from fastmcp.resources import TextResource
from fastmcp.server.middleware import Middleware
from mcp.shared.exceptions import MCPError

from core.config import config
from services.credential_lease import bind_credential_lease
from tests.http.test_local_project_context import A_HASH, Peer
from tests.http.test_plugin_session_targeting_and_eviction import hub_environment  # pylint: disable=unused-import
from tests.http.test_project_capabilities import install_native_replies
from tests.http.test_remote_permissions import permission_service
from tests.test_camera_inventory_tool import inventory_server
from tests.test_http_command_outcome import command_hub  # pylint: disable=unused-import
from transport.remote_auth_middleware import AUTHENTICATED_LEASE_STATE


URI = "mcpforunity://project/info"
SELECTED = {"unity_instance": "Fixture@hash"}
READERS = (
    ("read_tool", "manage_tools", {"action": "read_resource", "uri": URI}),
    ("preferred_read_tool", "read_unity_resource", {"uri": URI}),
)
PROJECT = {
    "projectRoot": "D:/Unity Lab/Fixture",
    "projectName": "Fixture",
    "unityVersion": "6000.3.0f1",
    "assetsPath": "D:/Unity Lab/Fixture/Assets",
}


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["legacy", "2026-07-28"])
async def test_project_info_prepared_reads_match_native_on_the_selected_editor(
    command_hub, monkeypatch, mode
):
    await command_hub.registry.register("second", "Fixture", "other", "6000.3")
    await install_native_replies(command_hub, {"get_project_info": PROJECT})
    async with Client(inventory_server(monkeypatch), mode=mode, cache=False) as client:
        native = json.loads((await client.read_resource(URI, meta=SELECTED))[0].text)
        assert native["success"] and PROJECT.items() <= native["data"].items()
        discovery = await client.call_tool(
            "search_unity_tools", {"selection": "agent", "family": URI, **SELECTED}
        )
        (row,) = discovery.structured_content["operations"]
        for binding, tool, args in READERS:
            prepared = await client.call_tool(
                "manage_tools",
                {"action": "prepare", "tool": tool, "arguments": args, **SELECTED},
            )
            preview = prepared.structured_content
            assert preview["ready"], preview
            call = preview["prepared_call"]
            assert call == row[binding] == {"tool": tool, "arguments": {**args, **SELECTED}}
            reply = await client.call_tool(call["tool"], call["arguments"])
            (content,) = reply.structured_content["contents"]
            assert content["uri"] == URI
            assert json.loads(content["text"]) == native

        # A per-call read must not select either same-name Editor for future calls.
        for target in ({}, {"unity_instance": "Fixture"}, {"unity_instance": "Missing@hash"}):
            refused = await client.call_tool(
                "read_unity_resource", {"uri": URI, **target}, raise_on_error=False
            )
            assert refused.is_error and PROJECT["projectRoot"] not in str(refused.content)
        await command_hub.registry.unregister("session")
        refused = await client.call_tool(
            "read_unity_resource", {"uri": URI, **SELECTED}, raise_on_error=False
        )
        assert refused.is_error and PROJECT["projectRoot"] not in str(refused.content)
    assert [request["name"] for request in command_hub.sent] == ["get_project_info"] * 3


@pytest.mark.asyncio
@pytest.mark.parametrize("policy", ["hidden", "read_denied", "replaced", "retargeted"])
async def test_project_info_tool_reads_obey_the_resource_policy(command_hub, monkeypatch, policy):
    class ResourcePolicy(Middleware):
        async def on_list_resources(self, context, call_next):
            rows = await call_next(context)
            return [row for row in rows if policy != "hidden" or str(row.uri) != URI]

        async def on_read_resource(self, context, call_next):
            if policy == "read_denied" and str(context.message.uri) == URI:
                raise AuthorizationError("Project information denied")
            if policy == "retargeted" and str(context.message.uri) == URI:
                await context.fastmcp_context.set_state(
                    "unity_instance", "Other@other", serializable=False
                )
            return await call_next(context)

    server = inventory_server(monkeypatch)
    server.add_middleware(ResourcePolicy())
    if policy == "replaced":
        server.add_resource(TextResource(uri=URI, text="substitute"))
    async with Client(server, mode="legacy", cache=False) as client:
        for _, tool, args in READERS:
            reply = await client.call_tool(tool, {**args, **SELECTED}, raise_on_error=False)
            assert reply.is_error and "substitute" not in str(reply.content)
    assert command_hub.sent == []


@pytest.mark.asyncio
async def test_hosted_project_info_requires_both_read_grants(command_hub, monkeypatch):
    monkeypatch.setattr(config, "http_remote_hosted", True)
    await command_hub.registry.unregister("session")
    await command_hub.registry.register("session", "Fixture", "hash", "6000", user_id="alice")
    await install_native_replies(command_hub, {"get_project_info": PROJECT})
    grants = {key: {"unity_mcp_permissions": [key]} for key in ("read", "edit")}
    async with permission_service(monkeypatch, grants) as fixture:
        reader = (await fixture.service.validate("read")).lease
        editor = (await fixture.service.validate("edit")).lease
        command_hub.websocket.state.user_id = "alice"
        async with Client(inventory_server(monkeypatch), mode="legacy", cache=False) as client:
            for _, tool, args in READERS:
                selected = {**args, **SELECTED}
                setattr(command_hub.websocket.state, AUTHENTICATED_LEASE_STATE, reader)
                with bind_credential_lease(editor), pytest.raises((MCPError, ToolError)):
                    await client.call_tool(tool, selected)
                with bind_credential_lease(reader):
                    reply = await client.call_tool(tool, selected)
                    payload = json.loads(reply.structured_content["contents"][0]["text"])
                    assert payload["success"] and PROJECT.items() <= payload["data"].items()
                    setattr(command_hub.websocket.state, AUTHENTICATED_LEASE_STATE, editor)
                    with pytest.raises((MCPError, ToolError)):
                        await client.call_tool(tool, selected)
    assert [request["name"] for request in command_hub.sent] == ["get_project_info"] * 2


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["legacy", "2026-07-28"])
@pytest.mark.parametrize(
    "reader,replace_at",
    [
        ("resources/read", "resource"),
        ("read_unity_resource", "resource"),
        ("manage_tools", "resource"),
        ("read_unity_resource", "tool"),
        ("manage_tools", "tool"),
    ],
)
async def test_project_info_does_not_follow_replacement_after_selection(
    hub_environment, monkeypatch, tmp_path, mode, reader, replace_at
):
    hub, registry = hub_environment
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setenv("UNITY_MCP_SESSION_READY_WAIT_SECONDS", "0")
    monkeypatch.setenv("UNITY_MCP_SESSION_RESOLVE_MAX_WAIT_S", "0")
    hub.configure(registry)
    selected = {"unity_instance": f"Same@{A_HASH}"}

    def peer(root):
        data = {"projectRoot": str(root), "projectName": "Same", "unityVersion": "6000.0"}
        return Peer(hub, root, reply={"success": True, "data": data})

    first, second = peer(tmp_path / "one/Same"), peer(tmp_path / "two/Same")

    class ReplaceEditor(Middleware):
        replace = False

        async def swap(self, phase):
            if self.replace and replace_at == phase:
                self.replace = False
                await first.endpoint.on_disconnect(first.websocket, 1000)
                await second.register()

        async def on_call_tool(self, context, call_next):
            if context.message.name == reader:
                await self.swap("tool")
            return await call_next(context)

        async def on_read_resource(self, context, call_next):
            if str(context.message.uri) == URI:
                await self.swap("resource")
            return await call_next(context)

    async def read(client):
        if reader == "resources/read":
            return json.loads((await client.read_resource(URI, meta=selected))[0].text)
        args = {"action": "read_resource"} if reader == "manage_tools" else {}
        result = await client.call_tool(reader, {"uri": URI, **args, **selected})
        return json.loads(result.structured_content["contents"][0]["text"])

    try:
        await first.register()
        server = inventory_server(monkeypatch)
        replacement = ReplaceEditor()
        server.add_middleware(replacement)
        async with Client(server, mode=mode, cache=False) as client:
            assert (await read(client))["data"]["projectRoot"] == first.root
            replacement.replace = True
            if replace_at == "tool":
                # The nested resource has not been admitted when its target disappears.
                with pytest.raises(ToolError, match="^explicit_unity_target_unavailable$"):
                    await read(client)
            else:
                refused = await read(client)
                assert refused["success"] is False and second.root not in str(refused)
            assert not second.executes
            assert (await read(client))["data"]["projectRoot"] == second.root
            assert len(first.executes) == len(second.executes) == 1
    finally:
        await hub.shutdown()

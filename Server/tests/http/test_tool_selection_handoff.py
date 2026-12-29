"""Local MCP tool admission retains the Editor selected by the request middleware."""

from fastmcp import Client
from fastmcp.server.middleware import Middleware
import pytest

from core.config import config
from models.models import ToolDefinitionModel
from services.custom_tool_service import CustomToolService
from services.operation_policy import OperationMode
from services.registry.operation_invocation import admission_for, operation_session
from services.registry.operation_target import capture_http_target
from tests.http.test_local_project_context import A_HASH, Peer
from tests.http.test_plugin_session_targeting_and_eviction import hub_environment  # pylint: disable=unused-import
from tests.test_camera_inventory_tool import inventory_server


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["legacy", "2026-07-28"])
@pytest.mark.parametrize("change", ["replacement", "resolved_again", "disconnected"])
@pytest.mark.parametrize(
    "tool,params",
    [
        ("gameobject_create", {"action": "create", "name": "Fixture"}),
        ("scene_inspect", {"action": "get_active"}),
    ],
)
async def test_replacement_after_middleware_selection_cannot_receive_preflight_or_tool(
    hub_environment, monkeypatch, tmp_path, mode, change, tool, params
):
    hub, registry = hub_environment
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setenv("UNITY_MCP_SESSION_READY_WAIT_SECONDS", "0")
    monkeypatch.setenv("UNITY_MCP_SESSION_RESOLVE_MAX_WAIT_S", "0")
    monkeypatch.setattr("services.tools.preflight._in_pytest", lambda: False)
    hub.configure(registry)
    reply = {"success": True, "data": {"advice": {"ready_for_tools": True}}}
    first = Peer(hub, tmp_path / "one/Same", reply=reply)
    second = Peer(hub, tmp_path / "two/Same", reply=reply)
    request = {"unity_instance": "Same@" + A_HASH, **params}

    class ReplaceEditor(Middleware):
        replace = True

        async def on_call_tool(self, context, call_next):
            if self.replace:
                self.replace = False
                await first.endpoint.on_disconnect(first.websocket, 1000)
                if change != "disconnected":
                    await second.register()
                if change == "resolved_again":
                    # A second resolution can observe a newer session than the inventory.
                    await context.fastmcp_context.set_state(
                        "unity_session_id",
                        second.websocket.state.plugin_session_id,
                        serializable=False,
                    )
            return await call_next(context)

    try:
        await first.register()
        server = inventory_server(monkeypatch)
        replacement = ReplaceEditor()
        server.add_middleware(replacement)
        async with Client(server, mode=mode, cache=False) as client:
            refused = await client.call_tool(tool, request)
            assert first.executes == [] and [p["name"] for p in second.executes] == []
            assert refused.structured_content["success"] is False
            assert refused.structured_content["data"]["dispatch"] == "not_dispatched"
            assert refused.structured_content["data"]["reason"] == "operation_target_changed"
            if change == "disconnected":
                await second.register()
            retried = await client.call_tool(tool, request)
            assert retried.structured_content["success"] is True
            sent = [frame["name"] for frame in second.executes]
            assert sent.count(tool) == 1
            if tool == "gameobject_create":
                assert sent == ["get_editor_state", tool]
    finally:
        await hub.shutdown()


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["legacy", "2026-07-28"])
@pytest.mark.parametrize(
    "tool,replacement",
    [
        ("get_tests", "other"),
        ("get_tests", "same"),
        ("get_tests", "missing"),
        ("inspect_editor_state", "other"),
        ("execute_custom_tool", "other"),
    ],
)
async def test_server_wrappers_retain_selected_editor_until_native_dispatch(
    hub_environment, monkeypatch, tmp_path, mode, tool, replacement
):
    hub, registry = hub_environment
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setenv("UNITY_MCP_SESSION_READY_WAIT_SECONDS", "0")
    monkeypatch.setenv("UNITY_MCP_SESSION_RESOLVE_MAX_WAIT_S", "0")
    monkeypatch.setattr(CustomToolService, "_instance", None)
    server = inventory_server(monkeypatch, profile="full")
    service = CustomToolService(server)
    hub.configure(registry, mcp=server)
    first = Peer(hub, tmp_path / "one/Same")
    data = {
        "get_tests": {"items": [], "cursor": 0, "totalCount": 0, "pageSize": 50, "hasMore": False},
        "inspect_editor_state": {"sequence": 42},
        "execute_custom_tool": {"created": True},
    }
    root = {"same": first.root, "other": tmp_path / "two/Same"}.get(replacement)
    second = Peer(hub, root, reply={"success": True, "data": data[tool]})
    request = {"unity_instance": "Same@" + A_HASH}
    if tool == "execute_custom_tool":
        request["tool_name"] = "mutate_fixture"

    async def register(peer):
        await peer.register()
        service._register_project_tools(
            A_HASH, [ToolDefinitionModel(name="mutate_fixture")], replace=True
        )

    class ReplaceEditor(Middleware):
        replace = True

        async def on_call_tool(self, context, call_next):
            if self.replace:
                self.replace = False
                await first.endpoint.on_disconnect(first.websocket, 1000)
                await register(second)
            return await call_next(context)

    try:
        await register(first)
        server.add_middleware(ReplaceEditor())
        async with Client(server, mode=mode, cache=False) as client:
            result = await client.call_tool(tool, request, raise_on_error=False)
            assert first.executes == []
            if replacement != "same":
                assert [p["name"] for p in second.executes] == []
                assert result.is_error or result.structured_content["success"] is False
                result = await client.call_tool(tool, request)
            assert result.structured_content["success"] is True
            expected = {
                "inspect_editor_state": "get_editor_state",
                "execute_custom_tool": "mutate_fixture",
            }
            assert [p["name"] for p in second.executes] == [expected.get(tool, tool)]
    finally:
        await hub.shutdown()


@pytest.mark.asyncio
@pytest.mark.parametrize("replacement", ["same", "other", "missing"])
async def test_nested_editor_state_observation_rebinds_only_the_original_local_root(
    hub_environment, monkeypatch, tmp_path, replacement
):
    hub, registry = hub_environment
    monkeypatch.setattr(config, "transport_mode", "http")
    hub.configure(registry)
    try:
        first = await Peer(hub, tmp_path / "one/Same").register()
        target = await capture_http_target(first.websocket.state.plugin_session_id)
        admission = admission_for(target, OperationMode.EXCLUSIVE, expires_at=None)
        async with operation_session(admission):
            await first.endpoint.on_disconnect(first.websocket, 1000)
            root = {"same": first.root, "other": tmp_path / "two/Same"}.get(replacement)
            second = await Peer(hub, root).register()
            result = await hub.send_command_for_instance("Same@" + A_HASH, "get_editor_state", {})
            if replacement == "same":
                assert result["success"] is True and len(second.executes) == 1
            else:
                assert second.executes == []
                assert result["data"]["reason"] == "operation_target_changed"
                assert result["data"]["dispatch"] == "not_dispatched"
    finally:
        await hub.shutdown()

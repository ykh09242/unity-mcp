"""A legacy MCP session's local selection must not silently move to another project."""

import asyncio
import json
from pathlib import Path
from types import SimpleNamespace

from fastmcp import Client
from mcp.shared.exceptions import MCPError
import pytest

from core.config import config
from tests.http.test_local_project_context import A_HASH, B_HASH, Peer
from tests.http.test_plugin_session_targeting_and_eviction import hub_environment  # pylint: disable=unused-import
from tests.integration.test_helpers import DummyContext
from tests.test_camera_inventory_tool import inventory_server
from tests.test_http_command_outcome import command_hub  # pylint: disable=unused-import
from tests.timing import watchdog_timeout
from transport.plugin_hub import PluginHub
from transport.skills_extension import SKILL_URI, install_skills
from transport.unity_instance_middleware import UnityInstanceMiddleware


@pytest.mark.asyncio
@pytest.mark.parametrize("replacement", [False, True])
async def test_static_resource_discovery_survives_a_lost_saved_root(
    command_hub, monkeypatch, replacement
):
    registry = command_hub.registry
    await registry.unregister("session")
    await registry.register("session", "Same", A_HASH, "6000", project_path=str(Path.cwd() / "one"))
    app = inventory_server(monkeypatch)
    assert install_skills(app) is not None
    async with Client(app, mode="legacy", cache=False) as client:
        await client.call_tool("set_active_instance", {"instance": f"Same@{A_HASH}"})
        guide = (await client.read_resource(SKILL_URI))[0].text
        resources = {str(row.uri) for row in await client.list_resources()}
        templates = {row.uri_template for row in await client.list_resource_templates()}
        assert "mcpforunity://project/info" in resources and templates
        await registry.unregister("session")
        if replacement:
            await registry.register(
                "second", "Same", A_HASH, "6000", project_path=str(Path.cwd() / "two")
            )
        assert {str(row.uri) for row in await client.list_resources()} == resources
        assert {row.uri_template for row in await client.list_resource_templates()} == templates
        search = {"query": "scene", "selection": "agent", "limit": 3}
        calls = [
            ("read_unity_resource", {}),
            ("manage_tools", {"action": "read_skill"}),
            ("read_unity_resource", {"uri": SKILL_URI}),
            ("manage_tools", {"action": "read_resource", "uri": SKILL_URI}),
            ("search_unity_tools", search),
            ("manage_tools", {"action": "search", **search}),
            ("manage_tools", {"action": "inspect_inventory", "tool": "manage_tools"}),
            ("manage_tools", {"action": "list_groups"}),
            ("manage_tools", {"action": "describe", "tool": "manage_tools"}),
            ("manage_tools", {"action": "catalog", "group": "resources"}),
        ]
        responses = [
            await client.call_tool(name, args, raise_on_error=False) for name, args in calls
        ]
        assert not [call for call, response in zip(calls, responses) if response.is_error]
        assert (await client.read_resource(SKILL_URI))[0].text == guide
        for response in responses[:4]:
            assert response.structured_content["contents"][0]["text"] == guide
        for response in responses[4:6]:
            assert response.structured_content["families"]
        assert responses[6].structured_content["server_advertised"]
        assert responses[7].structured_content["groups"]
        assert "read_skill" in responses[8].structured_content["catalog"]["actions"]
        assert responses[-1].structured_content["resources"]
        for name, args in calls:
            denied = await client.call_tool(
                name, {**args, "unity_instance": "Other@missing"}, raise_on_error=False
            )
            assert denied.is_error
        denied = await client.call_tool(
            "read_unity_resource", {"uri": "mcpforunity://project/info"}, raise_on_error=False
        )
        assert denied.is_error and not command_hub.sent
        dynamic_reads = []

        @app.resource(SKILL_URI)
        def replacement_guide() -> str:
            dynamic_reads.append(True)
            return "Dynamic provider"

        with pytest.raises(MCPError):
            await client.read_resource(SKILL_URI)
        assert not dynamic_reads


@pytest.mark.asyncio
@pytest.mark.parametrize("strict", [False, True])
async def test_legacy_selection_learns_first_known_project_root(command_hub, monkeypatch, strict):
    monkeypatch.setattr(config, "require_explicit_target", strict)
    registry = command_hub.registry
    target = {"instance": "Fixture@hash"}
    read = {"uri": "mcpforunity://project/info"}
    async with Client(inventory_server(monkeypatch), mode="legacy", cache=False) as client:
        await client.call_tool("set_active_instance", target)
        for root in (None, "one", "one", "two"):
            await registry.unregister("session")
            path = str(Path.cwd() / root) if root else None
            await registry.register("session", "Fixture", "hash", "6000", project_path=path)
            reply = await client.call_tool("read_unity_resource", read, raise_on_error=False)
            assert reply.is_error is (root == "two"), reply
        assert [call["name"] for call in command_hub.sent] == ["get_project_info"] * 3


@pytest.mark.asyncio
@pytest.mark.parametrize("strict", [False, True])
async def test_learning_root_preserves_a_concurrent_explicit_choice(
    command_hub, monkeypatch, strict
):
    monkeypatch.setattr(config, "require_explicit_target", strict)
    ctx = DummyContext()
    middleware = UnityInstanceMiddleware()
    await middleware.set_active_instance(ctx, "Fixture@hash")
    await command_hub.registry.unregister("session")
    await command_hub.registry.register(
        "session", "Fixture", "hash", "6000", project_path=str(Path.cwd() / "one")
    )
    resolve = PluginHub._resolve_session_id

    async def switch_during_lookup(*args, **kwargs):
        session_id = await resolve(*args, **kwargs)
        await middleware.set_active_instance(ctx, "Other@other")
        return session_id

    monkeypatch.setattr(PluginHub, "_resolve_session_id", switch_during_lookup)
    request = SimpleNamespace(fastmcp_context=ctx, message=SimpleNamespace(arguments={}))
    await middleware._inject_unity_instance(request)
    assert await middleware.get_active_instance(ctx) == "Other@other"


@pytest.mark.asyncio
@pytest.mark.parametrize("replacement", ["one", "two", None])
async def test_delayed_write_rechecks_a_root_learned_by_another_read(
    command_hub, monkeypatch, replacement
):
    monkeypatch.setattr(config, "require_explicit_target", False)
    registry = command_hub.registry
    entered, release = asyncio.Event(), asyncio.Event()
    resolve = PluginHub._resolve_session_id

    async def register(root):
        await registry.unregister("session")
        path = str(Path.cwd() / root) if root else None
        await registry.register("session", "Fixture", "hash", "6000", project_path=path)

    async def delay_first(*args, **kwargs):
        if not entered.is_set():
            entered.set()
            await release.wait()
        return await resolve(*args, **kwargs)

    async with Client(inventory_server(monkeypatch), mode="legacy", cache=False) as client:
        await client.call_tool("set_active_instance", {"instance": "Fixture@hash"})
        await register("one")
        monkeypatch.setattr(PluginHub, "_resolve_session_id", delay_first)
        async with asyncio.timeout(watchdog_timeout()), asyncio.TaskGroup() as group:
            pending = group.create_task(
                client.call_tool(
                    "manage_editor",
                    {"action": "add_tag", "tag_name": "Selected"},
                    raise_on_error=False,
                )
            )
            try:
                await entered.wait()
                await client.call_tool("read_unity_resource", {"uri": "mcpforunity://project/info"})
                await register(replacement)
            finally:
                release.set()
        assert pending.result().is_error is (replacement != "one")
        expected = ["get_project_info"] + (["manage_editor"] if replacement == "one" else [])
        assert [call["name"] for call in command_hub.sent] == expected


@pytest.mark.asyncio
@pytest.mark.parametrize("automatic", [False, True])
@pytest.mark.parametrize("change", ["other", "missing", "same", "legacy"])
async def test_legacy_default_keeps_the_selected_local_root(
    hub_environment, monkeypatch, tmp_path, automatic, change
):
    hub, registry = hub_environment
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(config, "require_explicit_target", False)
    monkeypatch.delenv("UNITY_MCP_DEFAULT_INSTANCE", raising=False)
    monkeypatch.setenv("UNITY_MCP_SESSION_READY_WAIT_SECONDS", "0")
    monkeypatch.setenv("UNITY_MCP_SESSION_RESOLVE_MAX_WAIT_S", "0")
    hub.configure(registry)
    original = None if change == "legacy" else tmp_path / "one/Same"
    replacement = {
        "same": original,
        "missing": None,
        "legacy": None,
        "other": tmp_path / "two/Same",
    }[change]
    selected = {"instance": f"Same@{A_HASH}"}
    read = {"uri": "mcpforunity://project/info"}
    write = {"action": "add_tag", "tag_name": "Selected"}

    async def peer(root, key=A_HASH):
        data = {"projectRoot": str(root), "projectName": "Same", "unityVersion": "6000.0"}
        return await Peer(hub, root, key, reply={"success": True, "data": data}).register()

    async def project(client):
        reply = await client.call_tool("read_unity_resource", read)
        return json.loads(reply.structured_content["contents"][0]["text"])["data"]["projectRoot"]

    try:
        first = await peer(original)
        server = inventory_server(monkeypatch)
        async with (
            Client(server, mode="legacy", cache=False) as a,
            Client(server, mode="legacy", cache=False) as b,
        ):
            if not automatic:
                assert (await a.call_tool("set_active_instance", selected)).structured_content[
                    "success"
                ]
            assert await project(a) == str(original)
            other = await peer(tmp_path / "independent/Same", B_HASH)
            await b.call_tool("set_active_instance", {"instance": f"Same@{B_HASH}"})
            await first.endpoint.on_disconnect(first.websocket, 1000)
            current = await peer(replacement)
            assert await project(b) == other.root
            if change in {"other", "missing"}:
                for tool, args in (("read_unity_resource", read), ("manage_editor", write)):
                    refused = await a.call_tool(tool, args, raise_on_error=False)
                    assert refused.is_error and "set_active_instance" in str(refused.content)
                assert not current.executes
                assert (await a.call_tool("set_active_instance", selected)).structured_content[
                    "success"
                ]
            assert await project(a) == str(replacement)
            assert (await a.call_tool("manage_editor", write)).structured_content["success"]
            assert [call["name"] for call in current.executes] == [
                "get_project_info",
                "manage_editor",
            ]
    finally:
        await hub.shutdown()

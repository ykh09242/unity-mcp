import asyncio
from types import SimpleNamespace
from unittest.mock import AsyncMock, Mock

from fastmcp import Client, FastMCP
import pytest

from core.config import config
from models.models import ToolDefinitionModel
import services.custom_tool_service as custom
from services.custom_tool_service import CustomToolService
from tests.test_http_command_outcome import command_hub  # noqa: F401
from tests.test_stdio_launch_change import B, INSTANCE, editor, reconnecting_editor  # noqa: F401
from transport.models import TOOL_SETTINGS_CAPABILITY
from transport.plugin_hub import PluginHub
from transport.plugin_registry import PluginRegistry
import services.tools as tools
from services.tools.manage_tools import manage_tools


@pytest.mark.asyncio
async def test_manage_tools_sync_uses_the_request_selected_editor(monkeypatch):
    ctx = Mock()
    ctx.get_state = AsyncMock(return_value="EditorB@hash-b")
    ctx.info = AsyncMock(side_effect=AssertionError("Sync must not require client logging"))
    sync = AsyncMock(return_value={"synced": True})
    monkeypatch.setattr(tools, "sync_tool_visibility_from_unity", sync)

    result = await manage_tools(ctx, "sync")

    assert result["synced"] is True
    sync.assert_awaited_once_with(instance_id="EditorB@hash-b", notify=True)
    ctx.info.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["stdio", "http"])
async def test_tool_sync_uses_the_configured_unity_transport(monkeypatch, mode):
    monkeypatch.setattr(config, "transport_mode", mode)
    monkeypatch.setattr(config, "http_remote_hosted", False)
    registry = PluginRegistry()
    await registry.register("selected", "EditorB", "hash-b", "6000")
    monkeypatch.setattr(PluginHub, "_registry", registry)
    monkeypatch.setattr(PluginHub, "_lock", asyncio.Lock())
    monkeypatch.setattr(PluginHub, "_connections", {"selected": object()})
    monkeypatch.setattr(PluginHub, "_mcp", None)
    monkeypatch.setattr(CustomToolService, "_instance", None)
    monkeypatch.setattr(tools, "get_registered_tools", lambda: [{"unity_target": "read_console"}])
    send = AsyncMock(
        return_value={
            "success": True,
            "data": {
                "tools": [
                    {"name": "read_console", "enabled": True},
                ]
            },
        }
    )
    legacy = AsyncMock(return_value={"success": False, "error": "TCP is unavailable"})
    monkeypatch.setattr("transport.unity_transport.send_with_unity_instance", send)
    monkeypatch.setattr("transport.legacy.unity_connection.async_send_command_with_retry", legacy)
    publish_catalog = PluginHub._publish_session_catalog

    def publish(current, prepared, sessions, **options):
        assert PluginHub._lock.locked() and registry._lock.locked()
        assert current.tools == {}, "Publication must precede the registry commit"
        return publish_catalog(current, prepared, sessions, **options)

    publication = Mock(side_effect=publish)
    monkeypatch.setattr(PluginHub, "_publish_session_catalog", publication)

    result = await tools.sync_tool_visibility_from_unity("EditorB@hash-b", notify=False)

    assert result["synced"] is True
    options = {"retry_on_reload": False}
    if mode == "stdio":
        options["_catalog_capture"] = []
    send.assert_awaited_once_with(legacy, "EditorB@hash-b", "get_tool_states", {}, **options)
    legacy.assert_not_awaited()
    session = await registry.get_session("selected")
    if mode == "http":
        publication.assert_called_once()
        assert session.tools == {"read_console": ToolDefinitionModel(name="read_console")}
        assert session.tools_known and session.tools_revision == 1
    else:
        publication.assert_not_called()
        assert session.tools == {} and not session.tools_known and session.tools_revision == 0


@pytest.mark.asyncio
async def test_http_sync_revision_tracks_json_types_without_global_provider(monkeypatch):
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(config, "http_remote_hosted", False)
    registry = PluginRegistry()
    await registry.register("selected", "EditorB", "hash-b", "6000")
    monkeypatch.setattr(PluginHub, "_registry", registry)
    monkeypatch.setattr(PluginHub, "_lock", asyncio.Lock())
    monkeypatch.setattr(PluginHub, "_connections", {"selected": object()})
    monkeypatch.setattr(PluginHub, "_mcp", None)
    monkeypatch.setattr(CustomToolService, "_instance", None)
    notification = AsyncMock()
    monkeypatch.setattr(PluginHub, "_notify_mcp_tool_list_changed", notification)
    send = AsyncMock()
    monkeypatch.setattr("transport.unity_transport.send_with_unity_instance", send)
    for revision, value in ((1, 0), (2, False), (2, False), (3, 0)):
        tool = {
            "name": "rich_sync",
            "is_built_in": False,
            "schema_version": 1,
            "input_schema": {"type": "object", "properties": {"value": {"default": value}}},
        }
        data = {"tools": [tool], "settings_epoch": "1" * 32, "desired_revision": revision}
        send.return_value = {"success": True, "data": data}
        result = await tools.sync_tool_visibility_from_unity("EditorB@hash-b", notify=True)
        assert result["synced"], result
        assert result["settings_sync"]["catalog_revision"] == revision
        assert notification.await_count == revision
        assert notification.await_args.kwargs["catalog_revision"] == revision
        _, stored, _, catalog = await registry.get_catalog_snapshot("hash-b")
        assert stored == revision
        assert type(catalog["rich_sync"].input_schema["properties"]["value"]["default"]) is type(
            value
        )


@pytest.mark.asyncio
@pytest.mark.parametrize("missing", ["lock", "connection"])
async def test_http_tool_sync_refuses_unowned_catalog_without_mutation(monkeypatch, missing):
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(config, "http_remote_hosted", False)
    registry = PluginRegistry()
    await registry.register("selected", "EditorB", "hash-b", "6000")
    monkeypatch.setattr(PluginHub, "_registry", registry)
    monkeypatch.setattr(PluginHub, "_lock", None if missing == "lock" else asyncio.Lock())
    monkeypatch.setattr(
        PluginHub, "_connections", {} if missing == "connection" else {"selected": object()}
    )
    monkeypatch.setattr(CustomToolService, "_instance", None)
    session = await registry.get_session("selected")
    original_tools = session.tools
    send = AsyncMock(
        return_value={
            "success": True,
            "data": {"tools": [{"name": "read_console", "enabled": True}]},
        }
    )
    monkeypatch.setattr("transport.unity_transport.send_with_unity_instance", send)
    publication = Mock(side_effect=AssertionError("An unowned catalog must not publish"))
    monkeypatch.setattr(PluginHub, "_publish_session_catalog", publication)

    result = await tools.sync_tool_visibility_from_unity("EditorB@hash-b", notify=False)

    assert result == {
        "error": "Unity catalog owner unavailable"
        if missing == "lock"
        else "Unity catalog generation changed"
    }
    publication.assert_not_called()
    assert session.tools is original_tools and not session.tools_known
    assert session.tools_revision == 0


def rich_catalog(revision, default, *, epoch="1", empty=False):
    tool = {
        "name": "rich_sync",
        "is_built_in": False,
        "schema_version": 1,
        "input_schema": {"type": "object", "properties": {"value": {"default": default}}},
    }
    return {
        "settings_epoch": epoch * 32,
        "desired_revision": revision,
        "tools": [] if empty else [tool],
    }


@pytest.fixture(params=["http", "stdio"])
def catalog_peer(monkeypatch, request, command_hub):
    transport = request.param
    http = transport == "http"
    peer = None if http else request.getfixturevalue("editor")
    instance = "Fixture@hash" if http else INSTANCE
    project = instance.split("@")[1]
    monkeypatch.setattr(config, "transport_mode", transport)
    app = FastMCP("catalog-sync")
    monkeypatch.setattr(PluginHub, "_mcp", app)
    monkeypatch.setattr(CustomToolService, "_instance", None)
    service = CustomToolService(app)
    notices = AsyncMock()
    monkeypatch.setattr(PluginHub, "_notify_mcp_tool_list_changed", notices)
    monkeypatch.setattr(custom, "get_unity_instance_from_context", AsyncMock(return_value=instance))
    monkeypatch.setattr(custom, "resolve_project_id_for_unity_instance", lambda _: project)
    sent = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(custom, "send_with_unity_instance", sent)
    ctx = Mock(fastmcp=app, get_state=AsyncMock(return_value=instance))
    socket = command_hub.websocket
    socket.state.plugin_features |= {TOOL_SETTINGS_CAPABILITY}
    reply = AsyncMock()
    monkeypatch.setattr(PluginHub, "send_command_for_instance", reply)

    async def pull(data, *, handler=None, envelope=None):
        body = {"success": True, "data": data, **(handler or {})}
        if http:
            reply.return_value = {"status": "success", "result": body, **(envelope or {})}
        else:
            peer.replies["get_tool_states"] = body
            peer.envelopes["get_tool_states"] = envelope or {}
        return await manage_tools(ctx, "sync")

    async def push(data):
        before = len(command_hub.sent)
        await command_hub.endpoint.on_receive(socket, {"type": "register_tools", **data})
        (receipt,) = command_hub.sent[before:]
        assert receipt["type"] == "tool_settings_result"
        return receipt

    async def check(client, expected, revision, desired, *, epoch="1"):
        source = service._sources[(transport, None, project)]
        assert source.revision == revision == notices.await_count
        if http:
            session = await command_hub.registry.get_session(socket.state.plugin_session_id)
            assert session.tools == source.tools and session.tools_revision == (
                revision if epoch == "1" else 1
            )
            assert (session.settings_epoch, session.desired_revision) == (epoch * 32, desired)
        else:
            assert (source.settings.epoch, source.settings.revision) == (epoch * 32, desired)
        (tool,) = await client.list_tools()
        actual = tool.input_schema["properties"]["value"]["default"]
        assert type(actual) is type(expected) and actual == expected
        before = sent.await_count
        result = await client.call_tool("rich_sync", {})
        assert result.structured_content["success"] is True and sent.await_count == before + 1
        assert sent.await_args.args[1:3] == (instance, "rich_sync")
        actual = sent.await_args.args[3]["value"]
        assert type(actual) is type(expected) and actual == expected

    async def reconnect():
        if http:
            socket.state.plugin_session_id = socket.state.plugin_generation = "second"
            await command_hub.registry.register("second", "Fixture", project, "6000")
            PluginHub._connections.pop("session")
            PluginHub._connections["second"] = socket
        else:
            peer.launch(B)

    return SimpleNamespace(
        http=http,
        app=app,
        pull=pull,
        push=push,
        check=check,
        notices=notices,
        initial=push if http else pull,
        reconnect=reconnect,
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["legacy", "2026-07-28"])
async def test_sync_and_push_order_the_same_callable_catalog(catalog_peer, mode):
    p = catalog_peer
    async with Client(p.app, mode=mode, cache=False) as client:
        await p.initial(rich_catalog(1, 1))
        await p.check(client, 1, 1, 1)
        result = await p.pull(rich_catalog(3, True))
        assert result["settings_sync"]["status"] == "applied"
        assert result["settings_sync"]["desired_revision"] == 3
        for data, reason in (
            (rich_catalog(2, 1), "stale_revision"),
            (rich_catalog(3, 1), "revision_conflict"),
            (rich_catalog(4, 1, epoch="2"), "epoch_mismatch"),
        ):
            if p.http:
                assert (await p.push(data))["reason"] == reason
            rejected = await p.pull(data)
            assert rejected["success"] is False and reason in rejected["error"]
            await p.check(client, True, 2, 3)
        assert (await p.pull({"tools": rich_catalog(4, 1)["tools"]}))["success"] is False
        for revision in (3, 5, 5):
            same = await p.pull(rich_catalog(revision, True))
            assert same["settings_sync"]["catalog_revision"] == 2
            assert same["notification_status"] == "not_needed"
            if p.http:
                assert (await p.push(rich_catalog(revision, True)))["status"] == "applied"
            await p.check(client, True, 2, revision)
        assert (await p.pull(rich_catalog(4, 1)))["success"] is False
        await p.initial(rich_catalog(6, 1))
        assert (await p.pull(rich_catalog(5, True)))["success"] is False
        await p.check(client, 1, 3, 6)
        assert (await p.pull(rich_catalog(7, 0, empty=True)))["synced"]
        assert await client.list_tools() == [] and p.notices.await_count == 4


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["legacy", "2026-07-28"])
async def test_failed_catalog_read_retains_last_callable_and_settings(catalog_peer, mode):
    p = catalog_peer
    async with Client(p.app, mode=mode, cache=False) as client:
        await p.initial(rich_catalog(1, 1))
        await p.check(client, 1, 1, 1)
        for refusal in (
            {"success": False},
            {"status": "error"},
            {"_mcp_status": "pending"},
            {"dispatch": "not_dispatched"},
            {"execution": "unknown"},
            {"execution_receipt": {"status": "not_dispatched"}},
        ):
            for layer in ("handler", "envelope"):
                failed = await p.pull(rich_catalog(2, True), **{layer: refusal})
                assert failed["success"] is False and "settings_sync" not in failed
                await p.check(client, 1, 1, 1)
        lost = await p.pull({**rich_catalog(2, True), "reason": "outcome_unknown"})
        assert lost["success"] is False
        await p.check(client, 1, 1, 1)
        assert (await p.pull(rich_catalog(2, True)))["synced"]
        await p.check(client, True, 2, 2)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "field,value",
    [
        ("success", False),
        ("status", "error"),
        ("_mcp_status", "pending"),
        ("settings_epoch", "2" * 32),
        ("desired_revision", 3),
    ],
)
async def test_catalog_data_and_wrapper_cannot_contradict_publication(catalog_peer, field, value):
    peer = catalog_peer
    await peer.initial(rich_catalog(1, 1))
    data = rich_catalog(2, True)
    metadata = {"settings_epoch": "1" * 32, "desired_revision": 2}
    if field in metadata:
        conflict = {**metadata, field: value}
        cases = [(data, conflict), (data, {"data": conflict})]
    else:
        cases = [({**data, field: value}, {}), (data, {"data": {field: value}})]
    async with Client(peer.app, cache=False) as client:
        for body, envelope in cases:
            result = await peer.pull(body, envelope=envelope)
            assert result.get("success") is False and "settings_sync" not in result, result
            await peer.check(client, 1, 1, 1)
        result = await peer.pull(data, envelope={**metadata, "data": metadata})
        assert result["settings_sync"]["desired_revision"] == 2
        await peer.check(client, True, 2, 2)


@pytest.mark.asyncio
@pytest.mark.parametrize("race", ["newer", "older", "equal", "conflict", "reconnect"])
async def test_inflight_sync_compares_at_publication(catalog_peer, monkeypatch, race):
    from transport import unity_transport

    p = catalog_peer
    await p.initial(rich_catalog(1, 1))
    original = unity_transport.send_with_unity_instance

    async def interleave(*args, **kwargs):
        response = await original(*args, **kwargs)
        monkeypatch.setattr(unity_transport, "send_with_unity_instance", original)
        if race == "reconnect":
            await p.reconnect()
            await p.initial(rich_catalog(1, True, epoch="2"))
        else:
            await p.initial(rich_catalog(3, True))
        return response

    monkeypatch.setattr(unity_transport, "send_with_unity_instance", interleave)
    incoming = {"newer": 4, "older": 2, "equal": 3, "conflict": 3, "reconnect": 4}[race]
    result = await p.pull(rich_catalog(incoming, True if race == "equal" else 1))
    if race in {"newer", "equal"}:
        assert result["settings_sync"]["desired_revision"] == incoming
    else:
        assert result["success"] is False
    async with Client(p.app, cache=False) as client:
        if race == "newer":
            await p.check(client, 1, 3, 4)
        elif race == "reconnect":
            await p.check(client, True, 2, 1, epoch="2")
        else:
            await p.check(client, True, 2, 3)


@pytest.mark.asyncio
async def test_order_is_not_committed_by_failed_sdk_publication(catalog_peer, monkeypatch):
    p = catalog_peer
    await p.initial(rich_catalog(1, 1))
    add = p.app.add_tool

    def broken_add(tool):
        add(tool)
        raise ValueError("interrupted publication")

    async with Client(p.app, cache=False) as client:
        with monkeypatch.context() as state:
            state.setattr(p.app, "add_tool", broken_add)
            assert (await p.pull(rich_catalog(3, True)))["success"] is False
        await p.check(client, 1, 1, 1)
        await p.initial(rich_catalog(2, True))
        await p.check(client, True, 2, 2)


@pytest.mark.asyncio
async def test_normalized_catalog_requires_success_and_consistent_settings(
    catalog_peer, monkeypatch
):
    from transport import unity_transport

    p = catalog_peer
    await p.initial(rich_catalog(1, 1))
    original = unity_transport.send_with_unity_instance

    async def delivered(*args, **kwargs):
        # Keep the authenticated source capture. Vary only the public adapter result.
        await original(*args, **kwargs)
        return response

    monkeypatch.setattr(unity_transport, "send_with_unity_instance", delivered)
    data = rich_catalog(2, True)
    metadata = {"settings_epoch": "1" * 32, "desired_revision": 2}
    async with Client(p.app, cache=False) as client:
        for response in (
            {"data": data},
            {"success": False, "data": data},
            {"success": True, "data": data, "desired_revision": 2},
            {"success": True, "data": data, **metadata, "desired_revision": 3},
            {"success": True, "data": data, "tools": []},
            {"success": True, "data": {**metadata, "tools": [{"name": "rich_sync"}]}},
        ):
            assert (await p.pull(data))["success"] is False
            await p.check(client, 1, 1, 1)
        for response in (
            {"success": True, "data": data, **metadata},
            {"success": True, **data},
            {"success": True, "data": data["tools"], **metadata},
        ):
            assert (await p.pull(data))["settings_sync"]["desired_revision"] == 2
            await p.check(client, True, 2, 2)

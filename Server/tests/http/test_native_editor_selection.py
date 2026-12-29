"""Native resource reads must retain the local Editor selected before middleware yields."""

import json

from fastmcp import Client
from fastmcp.server.middleware import Middleware
import pytest

from core.config import config
from tests.http.test_local_project_context import A_HASH, B_HASH, Peer
from tests.http.test_plugin_session_targeting_and_eviction import hub_environment  # pylint: disable=unused-import
from tests.test_camera_inventory_tool import inventory_server
from tests.test_editor_state_store import message
from transport.editor_state_store import EditorStateStore


URI = "mcpforunity://editor/state"


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["legacy", "2026-07-28"])
@pytest.mark.parametrize("cache", ["miss", "fresh", "stale"])
async def test_native_state_keeps_selected_editor_across_cache_and_rpc(
    hub_environment, monkeypatch, tmp_path, mode, cache
):
    hub, registry = hub_environment
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.delenv("UNITY_MCP_DEFAULT_INSTANCE", raising=False)
    monkeypatch.setenv("UNITY_MCP_SESSION_READY_WAIT_SECONDS", "0")
    monkeypatch.setenv("UNITY_MCP_SESSION_RESOLVE_MAX_WAIT_S", "0")
    hub.configure(registry)
    store = EditorStateStore(monotonic=lambda: 1.0, wall_time=lambda: 100.0)
    monkeypatch.setattr(hub, "_editor_states", store)
    selected = {"unity_instance": f"Same@{A_HASH}"}

    def peer(root, sequence):
        data = message(sequence=sequence)["state"]
        return Peer(hub, tmp_path / root / "Same", reply={"success": True, "data": data})

    first, second = peer("one", 11), peer("two", 22)

    class ReplaceEditor(Middleware):
        replace = False

        async def on_read_resource(self, context, call_next):
            if self.replace and str(context.message.uri) == URI:
                self.replace = False
                await first.endpoint.on_disconnect(first.websocket, 1000)
                await second.register()
                if cache != "miss":
                    state = second.websocket.state
                    state.plugin_features = frozenset({"editor_state_v1"})
                    assert store.register_session(state.plugin_session_id, None)
                    observed = 100_000 if cache == "fresh" else 50_000
                    assert store.accept(
                        state.plugin_session_id, message(sequence=33, observed=observed)
                    )
            return await call_next(context)

    async def read(client, target):
        return json.loads((await client.read_resource(URI, meta=target))[0].text)

    try:
        await first.register()
        other = await Peer(hub, tmp_path / "other/Same", B_HASH).register()
        server = inventory_server(monkeypatch)
        replacement = ReplaceEditor()
        server.add_middleware(replacement)
        async with Client(server, mode=mode, cache=False) as client:
            assert (await read(client, {}))["success"] is False
            assert (await read(client, selected))["data"]["sequence"] == 11
            replacement.replace = True
            refused = await read(client, selected)
            assert not refused["success"] and "sequence" not in refused["data"]
            assert not second.executes and not other.executes
            fresh = await read(client, selected)
            assert fresh["data"]["sequence"] == (33 if cache == "fresh" else 22)
            assert len(second.executes) == (0 if cache == "fresh" else 1)
    finally:
        await hub.shutdown()

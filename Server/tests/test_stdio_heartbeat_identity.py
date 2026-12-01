"""The native heartbeat identity survives both discovery paths and protected MCP calls."""

import base64
from datetime import datetime, timezone
import hashlib
import json

from fastmcp import Client, Context, FastMCP
from fastmcp.tools import ToolResult
from mcp_types import TextContent
import pytest

from core.config import config
from services.execution_receipt_context import owned_to_thread
from services.tools.read_response import read_response
from tests.integration.test_stdio_async_admission import ResponseSocket
from transport.execution_receipts import install_execution_receipts
from transport.legacy.port_discovery import PortDiscovery
from transport.legacy.stdio_auth import StdioAuthenticatedSession
from transport.legacy.stdio_port_registry import StdioPortRegistry
import transport.legacy.unity_connection as uc
from transport.response_delivery import MAX_MCP_RESPONSE_BYTES
from transport.response_limit_middleware import ResponseLimitMiddleware
from transport.unity_instance_middleware import UnityInstanceMiddleware


@pytest.fixture
def native_status(tmp_path, monkeypatch):
    monkeypatch.setenv("UNITY_MCP_STATUS_DIR", str(tmp_path))
    monkeypatch.delenv("UNITY_MCP_DEFAULT_INSTANCE", raising=False)
    monkeypatch.setattr(config, "transport_mode", "stdio")
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(uc, "_unity_connection_pool", uc.UnityConnectionPool())
    launches = {}
    monkeypatch.setattr(PortDiscovery, "_try_probe_unity_mcp", launches.get)

    def publish(path, port, width=16):
        full = hashlib.sha1(path.encode("utf-8")).hexdigest()[:16]
        launches[port] = f"{port:032x}"
        name = path.rsplit("/", 2)[1]
        status = {
            "unity_port": port,
            "listener_generation": launches[port],
            "reloading": False,
            "reason": "ready",
            "seq": 5,
            "project_path": path,
            "project_name": name,
            "unity_version": "2022.3.62f1",
            "last_heartbeat": datetime.now(timezone.utc).isoformat(),
            "project_scoped_tools": False,
        }
        (tmp_path / f"unity-mcp-status-{full[:width]}.json").write_text(
            json.dumps(status, ensure_ascii=False), encoding="utf-8"
        )
        return full, status

    return publish


@pytest.mark.parametrize("path", ["/Users/Owned/마법성/Assets", "E:/Projects/CaseSensitive/Assets"])
def test_old_and_new_heartbeats_converge_on_one_native_identity(native_status, path):
    full, status = native_status(path, 6400, width=8)
    name = status["project_name"]
    canonical = f"{name}@{full}"
    legacy = canonical[:-8]
    pool = uc.get_unity_connection_pool()
    for width in (8, 16):
        if width == 16:
            native_status(path, 6400)
        assert [i.id for i in pool.discover_all_instances(force_refresh=True)] == [canonical]
        assert pool.resolve_instance(legacy, force_refresh=True).id == canonical
        assert pool.resolve_instance(canonical, force_refresh=True).id == canonical
        assert pool.resolve_instance(full[:8]).id == canonical
        assert StdioPortRegistry().get_port(legacy) == 6400
        assert uc.read_status_file(full)["project_path"] == path


def test_matching_old_selector_requires_one_project_root(native_status):
    # These different actual paths have the same native eight-character prefix.
    first, _ = native_status("/78192/Shared/Assets", 6400)
    second, _ = native_status("/79766/Shared/Assets", 6401)
    assert first != second and first[:8] == second[:8]
    pool = uc.get_unity_connection_pool()
    for selector in (f"Shared@{first[:8]}", first[:8]):
        with pytest.raises(ConnectionError, match="Multiple|ambiguous"):
            pool.resolve_instance(selector)
    assert pool.resolve_instance(f"Shared@{first}").port == 6400
    assert pool.resolve_instance(f"Shared@{second}").port == 6401


@pytest.mark.asyncio
async def test_stdio_heartbeat_routes_protected_execution_and_large_response(
    native_status, tmp_path
):
    full, status = native_status("E:/Projects/Owned/Assets", 6400, width=8)
    selector = f"Owned@{full[:8]}"
    server = FastMCP("stdio-heartbeat")
    runtime = install_execution_receipts(server, tmp_path / "receipts", private_root=True)
    server.add_middleware(ResponseLimitMiddleware())
    server.add_middleware(UnityInstanceMiddleware())
    server.tool(read_response)
    selections = []
    target = uc.get_unity_connection_pool().resolve_instance(selector)
    wire = ResponseSocket()
    wire.release.set()
    connection = uc.UnityConnection(
        port=target.port, instance_id=target.id, selected_target=target, sock=wire, use_framing=True
    )
    connection.authenticated_session = StdioAuthenticatedSession(
        status["listener_generation"], "a" * 32, frozenset()
    )
    connection.session_generation = connection.authenticated_session.session_generation

    @server.tool
    async def selected(ctx: Context, large: bool = False) -> ToolResult:
        instance = await ctx.get_state("unity_instance")
        selections.append(instance)
        if not large:
            assert await owned_to_thread(connection.send_command, "ping", {}) == {"message": "pong"}
        return ToolResult(
            content=[TextContent(text="x" * (MAX_MCP_RESPONSE_BYTES + 1) if large else instance)]
        )

    await runtime.start()
    try:
        async with Client(server) as client:
            [row] = PortDiscovery.discover_all_unity_instances()
            assert row.hash == full
            scope = {"store_id": runtime.store.store_id, "project_hash": row.hash}
            prepared = (
                await client.call_tool("get_execution_receipt", {"action": "prepare", **scope})
            ).structured_content
            result = await client.call_tool(
                "selected", {"unity_instance": selector}, meta=prepared["request_meta"]
            )
            assert result.content[0].text == f"Owned@{full}"
            lookup = prepared["lookup"]["params"]
            found = await client.call_tool(lookup["name"], lookup["arguments"])
            assert found.structured_content["status"] == "completed"
            assert found.structured_content["evidence"]["native_dispatch"] == "observed"
            assert found.structured_content["evidence"]["native_reply"] == "observed"
            assert wire.tags == ["ping"]

            oversized = await client.call_tool(
                "selected", {"unity_instance": selector, "large": True}
            )
            handle = oversized.structured_content["delivery"]
            assert handle["state"] == "retained"
            page = await client.call_tool(
                "read_response", {"response_id": handle["response_id"], "unity_instance": row.id}
            )
            assert base64.b64decode(page.structured_content["data"]["data_base64"]).startswith(
                b'{"content":[{"type":"text","text":"xxx'
            )
            assert selections == [row.id, row.id]
    finally:
        runtime.close()

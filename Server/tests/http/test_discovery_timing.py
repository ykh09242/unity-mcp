"""The server can distinguish MCP setup from later catalog requests without logging payloads."""

import asyncio
import threading

import httpx
import pytest
from fastmcp import Client, FastMCP
from fastmcp.server.middleware import Middleware

from core import phase_diagnostics
from core.config import config
from tests.http.test_mcp_protocol_wire import _body, _headers, _message
from tests.timing import watchdog_timeout
from transport.inventory_ordering import InventoryOrderingMiddleware
from transport.protocol import internal_catalog


@pytest.fixture
def events(monkeypatch):
    rows = []
    monkeypatch.setattr(config, "phase_diagnostics", True)
    monkeypatch.setattr(phase_diagnostics, "offer", rows.append)
    return rows


def check_event(row, method, outcome="returned"):
    assert row == {
        "event": "mcp_discovery_timing",
        "method": method,
        "outcome": outcome,
        "elapsed_ms": row["elapsed_ms"],
    }
    assert row["elapsed_ms"] >= 0


@pytest.mark.asyncio
async def test_sessionless_discovery_times_the_public_request(events):
    server = FastMCP("private-server")
    server.add_middleware(InventoryOrderingMiddleware())
    app = server.http_app(path="/mcp", stateless_http=True, json_response=True)
    async with app.router.lifespan_context(app):
        async with httpx.AsyncClient(
            transport=httpx.ASGITransport(app=app), base_url="http://fixture"
        ) as client:
            response = await client.post(
                "/mcp", headers=_headers("server/discover"), json=_body("server/discover")
            )
            assert "result" in _message(response)
    (row,) = events
    check_event(row, "server/discover")


@pytest.mark.asyncio
@pytest.mark.parametrize("enabled", [True, False])
async def test_connection_and_later_tool_search_are_distinct(events, monkeypatch, enabled):
    monkeypatch.setattr(config, "phase_diagnostics", enabled)
    server = FastMCP("private-server")
    server.add_middleware(InventoryOrderingMiddleware())

    @server.tool
    def private_tool() -> str:
        return "private-result"

    async with Client(server, mode="legacy", cache=False) as client:
        for _ in range(2):
            assert [t.name for t in await client.list_tools()] == ["private_tool"]
        await client.call_tool("private_tool", {})
    if not enabled:
        assert not events
        return
    assert len(events) == 3, events
    for row, method in zip(events, ("initialize", "tools/list", "tools/list"), strict=True):
        check_event(row, method)


@pytest.mark.asyncio
async def test_discovery_failure_is_not_a_success_and_never_logs_input(events):
    server = FastMCP("private-server")
    server.add_middleware(InventoryOrderingMiddleware())

    class Failure(Middleware):
        async def on_list_tools(self, context, call_next):
            raise ValueError("private-payload")

    server.add_middleware(Failure())
    with pytest.raises(ValueError, match="private-payload"):
        await server.list_tools()
    (row,) = events
    check_event(row, "tools/list", "failed")


@pytest.mark.asyncio
async def test_discovery_cancellation_and_internal_catalog(events):
    server = FastMCP("private-server")
    server.add_middleware(InventoryOrderingMiddleware())
    with internal_catalog(server, "tools/list"):
        assert not await server.list_tools()
    assert not events

    class Stop(Middleware):
        async def on_list_tools(self, context, call_next):
            raise asyncio.CancelledError()

    server.add_middleware(Stop())
    with pytest.raises(asyncio.CancelledError):
        await server.list_tools()
    (row,) = events
    check_event(row, "tools/list", "cancelled")


@pytest.mark.asyncio
async def test_diagnostics_failure_preserves_the_response(events, monkeypatch):
    def broken_sink(row):
        events.append(row)
        raise OSError("unavailable")

    monkeypatch.setattr(phase_diagnostics, "offer", broken_sink)
    server = FastMCP("private-server")
    server.add_middleware(InventoryOrderingMiddleware())
    assert not await server.list_tools()
    (row,) = events
    check_event(row, "tools/list")


@pytest.mark.asyncio
async def test_blocked_diagnostic_writer_does_not_hold_tool_list_or_cancellation(monkeypatch):
    entered = threading.Event()
    release = threading.Event()
    expired = threading.Event()

    def hold_write(_row):
        entered.set()
        if not release.wait(watchdog_timeout(30)):
            expired.set()

    sink = phase_diagnostics.BufferedSink(emit=hold_write)
    monkeypatch.setattr(config, "phase_diagnostics", True)
    monkeypatch.setattr(phase_diagnostics, "offer", sink.offer)
    server = FastMCP("private-server")
    server.add_middleware(InventoryOrderingMiddleware())

    class Stop(Middleware):
        async def on_list_tools(self, context, call_next):
            raise asyncio.CancelledError()

    try:
        assert not await server.list_tools()
        assert await asyncio.to_thread(entered.wait, watchdog_timeout())
        assert not await server.list_tools()
        server.add_middleware(Stop())
        with pytest.raises(asyncio.CancelledError):
            await server.list_tools()
        assert sink.capture_snapshot()["offered"] == 3
        assert not expired.is_set()
    finally:
        release.set()
        sink.close()

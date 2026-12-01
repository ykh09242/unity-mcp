"""Startup's original budget bounds actual legacy locks and wire I/O."""

import asyncio
import json
import socket
import threading
import time
from unittest.mock import AsyncMock, Mock

import pytest

import main
from core.config import config
from fastmcp import FastMCP
from models.models import UnityInstanceInfo
from transport.legacy import unity_connection as uc
from transport.legacy.port_discovery import PortDiscovery


@pytest.fixture
def over_budget_discovery(monkeypatch):
    clock = Mock(wraps=time)
    clock.monotonic.return_value = 100.0
    monkeypatch.setattr(main, "time", clock)
    monkeypatch.setattr(uc, "time", clock)

    def discover():
        clock.monotonic.return_value += main.STARTUP_CONNECT_TIMEOUT + 1.0
        return []

    return clock.monotonic, discover


@pytest.mark.parametrize("transport,skip", [("http", "0"), ("stdio", "1"), ("stdio", "0")])
def test_cli_default_discovery_shares_startup_budget(
    monkeypatch, tmp_path, transport, skip, over_budget_discovery
):
    from contextlib import nullcontext

    monkeypatch.setattr(config, "transport_mode", config.transport_mode)
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setenv("UNITY_MCP_SKIP_STARTUP_CONNECT", skip)
    monkeypatch.setenv("UNITY_MCP_TOOL_PROFILE", "core")
    monkeypatch.setenv("UNITY_MCP_HTTP_REMOTE_HOSTED", "false")
    monkeypatch.setenv("UNITY_MCP_HTTP_HOST", "127.0.0.1")
    monkeypatch.setenv("UNITY_MCP_HTTP_PORT", "8080")
    monkeypatch.setattr(main.sys, "argv", ["main", "--transport", transport])
    monkeypatch.setattr(main, "local_http_sockets", lambda *_: nullcontext([]))
    monkeypatch.setattr(main, "local_auth_token", lambda *_: nullcontext("owned-fixture"))
    monkeypatch.setattr(main, "local_auth_token_path", lambda _: tmp_path / "token")
    monkeypatch.setattr(main, "STARTUP_CONNECT_TIMEOUT", 0.05)
    monotonic, discover = over_budget_discovery
    pool = Mock()
    pool.discover_all_instances.side_effect = discover
    monkeypatch.setattr(uc, "get_unity_connection_pool", Mock(return_value=pool))
    bounded_discovery = Mock(wraps=main.run_with_connection_deadline)
    monkeypatch.setattr(main, "run_with_connection_deadline", bounded_discovery)
    server = Mock()
    monkeypatch.setattr(main, "create_mcp_server", Mock(return_value=server))
    expected_deadline = monotonic() + main.STARTUP_CONNECT_TIMEOUT
    main.main()
    if transport == "stdio" and skip == "0":
        pool.discover_all_instances.assert_called_once()
        bounded_discovery.assert_called_once()
        assert bounded_discovery.call_args.args[1] == expected_deadline
        assert server._unity_startup_deadline == expected_deadline
        assert expected_deadline < monotonic()
    else:
        pool.discover_all_instances.assert_not_called()
        bounded_discovery.assert_not_called()


def test_cli_expired_default_discovery_does_not_restart_lifespan_budget(
    monkeypatch, over_budget_discovery
):
    monkeypatch.setattr(config, "transport_mode", config.transport_mode)
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setenv("UNITY_MCP_SKIP_STARTUP_CONNECT", "0")
    monkeypatch.setenv("UNITY_MCP_HTTP_REMOTE_HOSTED", "false")
    monkeypatch.setenv("UNITY_MCP_TOOL_PROFILE", "core")
    monkeypatch.setattr(main.sys, "argv", ["main", "--transport", "stdio"])
    monkeypatch.setattr(main, "STARTUP_CONNECT_TIMEOUT", 0.02)
    monkeypatch.setattr(main.threading, "Timer", Mock())
    monkeypatch.setattr(main, "_unity_connection_pool", None)
    monkeypatch.setattr(main, "_plugin_registry", None)
    monkeypatch.setattr(uc, "_unity_connection_pool", None)
    _, discover = over_budget_discovery
    pool = Mock(aclose=AsyncMock())
    pool.discover_all_instances.side_effect = discover
    monkeypatch.setattr(uc, "get_unity_connection_pool", Mock(return_value=pool))
    lifespan_factory = Mock(return_value=pool)
    monkeypatch.setattr(main, "get_unity_connection_pool", lifespan_factory)
    server = FastMCP("cli-budget")
    yielded = []

    async def lifespan():
        async with main.server_lifespan(server):
            yielded.append(True)

    monkeypatch.setattr(server, "run", lambda **_: asyncio.run(lifespan()))
    monkeypatch.setattr(main, "create_mcp_server", Mock(return_value=server))
    main.main()
    assert yielded == [True]
    pool.discover_all_instances.assert_called_once()
    lifespan_factory.assert_not_called()


@pytest.mark.asyncio
@pytest.mark.parametrize("stage", ["pool_init", "scan", "pool", "connection"])
async def test_startup_original_deadline_bounds_lock_waits(monkeypatch, stage):
    pool = uc.UnityConnectionPool()
    target = UnityInstanceInfo(
        id="Fixture@deadbeef",
        name="Fixture",
        hash="deadbeef",
        path="/Fixture/Assets",
        port=1,
        status="running",
    )
    connection = uc.UnityConnection(port=1, instance_id=target.id, selected_target=target)
    pool._connections[target.id] = connection
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(pool, "resolve_instance", lambda _: target)
    monkeypatch.setattr(uc, "_unity_connection_pool", None)
    lock, function = {
        "pool_init": (uc._pool_init_lock, uc.get_unity_connection_pool),
        "scan": (pool._scan_lock, pool.discover_all_instances),
        "pool": (pool._pool_lock, pool.get_connection),
        "connection": (connection._conn_lock, connection.connect),
    }[stage]
    held, release = threading.Event(), threading.Event()

    def hold():
        with lock:
            held.set()
            release.wait(2)

    holder = threading.Thread(target=hold)
    holder.start()
    assert held.wait(1)
    began = time.monotonic()
    try:
        with pytest.raises(TimeoutError):
            await main._startup_worker(function, asyncio.get_running_loop().time() + 0.08)
        assert time.monotonic() - began < 0.8
    finally:
        release.set()
        holder.join(2)


@pytest.mark.asyncio
@pytest.mark.parametrize("phase", ["discovery", "handshake"])
async def test_startup_silent_listener_consumes_original_remaining_budget(
    monkeypatch, tmp_path, phase
):
    monkeypatch.setattr(config, "http_remote_hosted", False)
    full_budget = 5.0
    prior_work = 4.0
    monkeypatch.setattr(config, "connection_timeout", full_budget)
    monkeypatch.setattr(config, "handshake_timeout", full_budget)
    monkeypatch.setattr(PortDiscovery, "CONNECT_TIMEOUT", full_budget)
    monkeypatch.setenv("UNITY_MCP_STATUS_DIR", str(tmp_path))
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        listener.listen()
        listener.settimeout(1)
        port = listener.getsockname()[1]
        (tmp_path / "unity-mcp-status-deadbeef.json").write_text(
            json.dumps({"project_path": "/Fixture/Assets", "unity_port": port})
        )
        pool = uc.UnityConnectionPool()
        target = UnityInstanceInfo(
            id="Fixture@deadbeef",
            name="Fixture",
            hash="deadbeef",
            path="/Fixture/Assets",
            port=port,
            status="running",
        )
        if phase == "handshake":
            monkeypatch.setattr(pool, "resolve_instance", lambda _: target)
        function = pool.discover_all_instances if phase == "discovery" else pool.get_connection
        # Model elapsed startup work without making thread scheduling part of the fixture.
        started = asyncio.get_running_loop().time() - prior_work
        deadline = started + full_budget
        began = time.monotonic()
        try:
            with pytest.raises(TimeoutError):
                await main._startup_worker(function, deadline)
            assert time.monotonic() - began < full_budget - 1
            # The kernel accepts the TCP handshake while user space stays silent.
            peer, _ = listener.accept()
            peer.close()
            assert not pool._connections
        finally:
            pool.disconnect_all()


@pytest.mark.parametrize("phase", ["dial", "handshake"])
@pytest.mark.parametrize("caller_limited", [True, False])
def test_socket_timeout_retains_the_budget_that_limited_io(monkeypatch, phase, caller_limited):
    clock = Mock(wraps=time)
    clock.monotonic.return_value = 10.0
    monkeypatch.setattr(uc, "time", clock)
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(config, "connection_timeout", 5.0)
    monkeypatch.setattr(config, "handshake_timeout", 5.0)
    budget = 1.0 if caller_limited else 8.0
    target = UnityInstanceInfo(
        id="Fixture@deadbeef",
        name="Fixture",
        hash="deadbeef",
        path="/Fixture/Assets",
        port=6411,
        status="running",
    )
    pool = uc.UnityConnectionPool()
    monkeypatch.setattr(pool, "resolve_instance", lambda _: target)
    peer = Mock(spec=socket.socket)
    timeout_error = TimeoutError("socket wait expired")

    def expire(timeout):
        assert timeout == min(5.0, budget)
        # OS socket waits and monotonic deadline checks need not tick together.
        clock.monotonic.return_value += timeout - 0.0001
        raise timeout_error

    def dial(endpoint, timeout):
        if phase == "dial":
            expire(timeout)
        return peer

    peer.gettimeout.side_effect = lambda: peer.settimeout.call_args.args[0]
    peer.recv.side_effect = lambda _: expire(peer.gettimeout())
    monkeypatch.setattr(uc.socket, "create_connection", dial)
    expected = TimeoutError if caller_limited else uc._StdioTargetUnavailable
    with pytest.raises(expected) as caught:
        uc.run_with_connection_deadline(pool.get_connection, clock.monotonic() + budget)
    if caller_limited:
        assert caught.value is timeout_error
    assert not pool._connections
    if phase == "handshake":
        peer.close.assert_called_once()

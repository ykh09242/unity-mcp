"""A launch mismatch cannot renew a retired pool's discovery ownership."""

import asyncio
import json
from threading import Event
import time
from types import SimpleNamespace
from unittest.mock import Mock

import pytest

from core.config import config
from models.models import UnityInstanceInfo
from services.registry.operation_target import capture_stdio_target
from tests.timing import await_completion, watchdog_timeout
import transport.legacy.unity_connection as uc


@pytest.fixture
def launches(monkeypatch):
    monkeypatch.setattr(config, "http_remote_hosted", False)
    pool = uc.UnityConnectionPool()
    monkeypatch.setattr(uc, "_unity_connection_pool", pool)
    original = UnityInstanceInfo(
        id="Main@deadbeef",
        name="Main",
        hash="deadbeef",
        path="/Main/Assets",
        port=6400,
        status="running",
        listener_generation="old",
    )
    replacement = original.model_copy(update={"port": 6401, "listener_generation": "new"})
    discovery = Mock(side_effect=[original, replacement])
    monkeypatch.setattr(uc.PortDiscovery, "discover_unity_instance", discovery)
    monkeypatch.setattr(uc.UnityConnection, "_ensure_live_connection", lambda self: None)
    monkeypatch.setattr(uc.UnityConnection, "_reload_blocks_dispatch", lambda *args: False)
    yield pool, original, replacement, discovery
    uc.get_unity_connection_pool().disconnect_all()


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["direct", "sync", "async", "command"])
@pytest.mark.parametrize("close", ["disconnect_all", "aclose"])
async def test_late_launch_retry_cannot_restore_inventory(launches, monkeypatch, route, close):
    pool, original, replacement, discovery = launches
    entered, release, clearing = Event(), Event(), Event()
    wire = Mock()
    registry = Mock(return_value=[])
    monkeypatch.setattr(uc.stdio_port_registry, "get_instances", registry)
    attempts = []

    def connect(connection, *args, **kwargs):
        attempts.append(connection.selected_target)
        if connection.selected_target is original:
            entered.set()
            assert release.wait(watchdog_timeout(5))
            connection._handshake_failure = uc.StdioLaunchMismatch("listener replaced")
            return False
        connection.sock = wire
        return True

    if route == "command":
        monkeypatch.setattr(uc.UnityConnection, "connect", lambda self: True)
        connection = pool.get_connection(original.id)
        disconnect = connection.disconnect

        def disposing():
            # disconnect_all has already cleared metadata and released both locks.
            clearing.set()
            disconnect()

        monkeypatch.setattr(connection, "disconnect", disposing)
        request = asyncio.to_thread(connection.send_command, "ping", {}, max_attempts=1)
    elif route == "direct":
        request = asyncio.to_thread(pool.get_connection, original.id)
    elif route == "sync":
        request = asyncio.to_thread(uc._select_stdio_sync, original.id, None, None)
    else:
        request = uc._select_connection(original.id, None, pool)

    monkeypatch.setattr(uc.UnityConnection, "connect", connect)
    worker = asyncio.create_task(request)
    try:
        assert await asyncio.to_thread(entered.wait, watchdog_timeout(5))
        shutdown = asyncio.create_task(
            pool.aclose() if close == "aclose" else asyncio.to_thread(pool.disconnect_all)
        )
        if route == "command":
            assert await asyncio.to_thread(clearing.wait, watchdog_timeout(5))
        elif close == "aclose":
            # aclose retires immediately, then drains outstanding acquisitions.
            await asyncio.sleep(0)
            assert pool._retired
        else:
            await await_completion(shutdown, "reset during initial connection")
    finally:
        release.set()
    await await_completion(shutdown, "pool shutdown")
    result = (await asyncio.gather(worker, return_exceptions=True))[0]
    assert pool._known_instances == {}
    assert pool._target_refreshes == {}
    assert pool._exact_inventory is pool._complete_inventory is pool._last_full_scan is None
    assert pool._connections == {}
    assert discovery.call_count == 1
    assert attempts == [original]
    registry.assert_not_called()
    wire.sendall.assert_not_called()
    assert isinstance(result, ConnectionError)
    current = uc.get_unity_connection_pool()
    assert (current is pool) == (close == "disconnect_all")
    assert current.get_connection(original.id).selected_target is replacement
    assert discovery.call_count == 2


def test_active_command_follows_replacement_once(launches, monkeypatch):
    pool, original, replacement, discovery = launches
    monkeypatch.setattr(uc.UnityConnection, "connect", lambda self: True)
    connection = pool.get_connection(original.id)
    wire = Mock()
    wire.gettimeout.return_value = 1.0

    def reconnect(*args, **kwargs):
        if connection.selected_target is original:
            connection._handshake_failure = uc.StdioLaunchMismatch("listener replaced")
            return False
        connection.sock = wire
        return True

    monkeypatch.setattr(connection, "connect", reconnect)
    monkeypatch.setattr(
        connection,
        "receive_full_response",
        lambda *a, **kw: b'{"status":"success","result":{"message":"pong"}}',
    )
    assert connection.send_command("ping", {}, max_attempts=0) == {"message": "pong"}
    assert connection.selected_target is replacement
    assert discovery.call_count == 2
    assert [args[0] for args, _ in wire.sendall.call_args_list].count(b"ping") == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["sync", "async"])
@pytest.mark.parametrize("close", ["disconnect_all", "aclose", None])
async def test_resume_retries_only_in_its_admitted_pool(launches, monkeypatch, route, close):
    pool, original, replacement, discovery = launches
    pool._scan_interval = 0
    entered, release = Event(), Event()
    attempts = []
    owner = uc.CommandResumeOwner(time.monotonic() + watchdog_timeout(10))
    session = "a" * 32
    owner.bind(session)
    owner.stdio_project = (original.id, original.path)
    previous = capture_stdio_target(uc.UnityConnection(port=original.port, instance_id=original.id))

    def connect(connection, **kwargs):
        attempts.append(connection.port)
        if connection.port == original.port:
            entered.set()
            assert release.wait(watchdog_timeout(5))
            if close:
                connection._handshake_failure = uc.StdioLaunchMismatch("listener replaced")
            return False
        connection.sock = Mock()
        connection.authenticated_session = SimpleNamespace(
            capabilities={uc.RESUME_CAPABILITY},
            resume_generation=session,
            arbitration_generation=None,
        )
        return True

    monkeypatch.setattr(uc.UnityConnection, "connect", connect)
    worker = asyncio.create_task(
        asyncio.to_thread(uc._resume_stdio_sync, original.id, owner)
        if route == "sync"
        else uc._resume_stdio_connection(original.id, previous, owner, None)
    )
    shutdown = None
    try:
        assert await asyncio.to_thread(entered.wait, watchdog_timeout(5))
        if close == "disconnect_all":
            await asyncio.to_thread(pool.disconnect_all)
        elif close == "aclose":
            shutdown = asyncio.create_task(pool.aclose())
            await asyncio.sleep(0)
            assert pool._retired
    finally:
        release.set()
    if shutdown is not None:
        await await_completion(shutdown, "close during resume")
    if close:
        result = (await asyncio.gather(worker, return_exceptions=True))[0]
        assert attempts == [original.port]
        assert uc._unity_connection_pool is (pool if close == "disconnect_all" else None)
        assert isinstance(result, uc._StdioTargetUnavailable)
        assert result.reason == "stale_connection"
        assert pool._connections == pool._known_instances == pool._target_refreshes == {}
        assert discovery.call_count == 1
        assert (
            uc.get_unity_connection_pool().get_connection(original.id).selected_target
            is replacement
        )
    else:
        result = await await_completion(worker, "retry in the original pool")
        connection = result if route == "sync" else result[0]
        assert connection.selected_target is replacement
        assert attempts == [original.port, replacement.port]


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["sync", "async"])
@pytest.mark.parametrize("close", ["disconnect_all", "aclose", None])
async def test_lost_command_cannot_resume_across_shutdown(launches, monkeypatch, route, close):
    pool, original, replacement, discovery = launches
    entered, release, cleared = Event(), Event(), Event()
    attempts, bodies = [], []
    disconnect = uc.UnityConnection.disconnect

    def disposing(connection):
        if connection._retired:
            cleared.set()
        disconnect(connection)

    def connect(connection, **kwargs):
        attempts.append(connection.port)
        if len(attempts) == 2:
            entered.set()
            assert release.wait(watchdog_timeout(5))
            connection._handshake_failure = uc.StdioLaunchMismatch("listener replaced")
            return False
        connection.sock = Mock()
        connection.use_framing = False
        connection.sock.gettimeout.return_value = 1.0
        connection.sock.sendall.side_effect = lambda data: bodies.append(json.loads(data))
        connection.session_generation = f"{len(attempts):032x}"
        connection.authenticated_session = SimpleNamespace(
            capabilities={uc.RESUME_CAPABILITY},
            resume_generation="a" * 32,
            arbitration_generation=None,
            resume_clock=None,
        )
        return True

    def receive(*args, **kwargs):
        if len(bodies) == 1:
            raise ConnectionResetError("reply lost after dispatch")
        resume = bodies[-1]["resume"]
        return json.dumps(
            {
                "command_resume": {
                    "version": 1,
                    "invocation_id": resume["invocation_id"],
                    "editor_session_id": resume["editor_session_id"],
                    "state": "completed",
                },
                "payload": {"status": "success", "result": {"saved": True}},
            }
        ).encode()

    monkeypatch.setattr(uc.UnityConnection, "disconnect", disposing)
    monkeypatch.setattr(uc.UnityConnection, "connect", connect)
    monkeypatch.setattr(uc.UnityConnection, "receive_full_response", receive)
    deadline = time.monotonic() + watchdog_timeout(10)
    args = ("manage_scene", {"action": "save"})
    worker = asyncio.create_task(
        asyncio.to_thread(
            uc.send_command_with_retry, *args, instance_id=original.id, deadline=deadline
        )
        if route == "sync"
        else uc.async_send_command_with_retry(*args, instance_id=original.id, _deadline=deadline)
    )
    shutdown = None
    try:
        assert await asyncio.to_thread(entered.wait, watchdog_timeout(5))
        if close == "disconnect_all":
            shutdown = asyncio.create_task(asyncio.to_thread(pool.disconnect_all))
            assert await asyncio.to_thread(cleared.wait, watchdog_timeout(5))
        elif close == "aclose":
            shutdown = asyncio.create_task(pool.aclose())
            await asyncio.sleep(0)
            assert pool._retired
    finally:
        release.set()
    if shutdown is not None:
        await await_completion(shutdown, "retire while resuming a dispatched command")
    result = await await_completion(worker, "resolve the original command")
    if close:
        assert result.data["reason"] == "outcome_unknown"
        assert uc._unity_connection_pool is (pool if close == "disconnect_all" else None)
        assert pool._connections == pool._known_instances == pool._target_refreshes == {}
        assert discovery.call_count == 1
        assert attempts == [original.port, original.port]
        assert [entry["resume"]["action"] for entry in bodies] == ["new"]
    else:
        assert result == {"saved": True}
        assert attempts == [original.port, original.port, replacement.port]
        assert [entry["resume"]["action"] for entry in bodies] == ["new", "resume"]
        assert bodies[0]["resume"]["invocation_id"] == bodies[1]["resume"]["invocation_id"]

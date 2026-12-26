"""Local discovery must not stall unrelated MCP requests or persist cancelled choices."""

from tests.timing import await_signal, watchdog_timeout

import asyncio
import json
import threading
from datetime import datetime, timezone
from pathlib import Path
from types import SimpleNamespace

import pytest

from core.config import config
from transport.legacy.port_discovery import PortDiscovery
import transport.legacy.unity_connection as uc
from transport.unity_instance_middleware import PluginHub, UnityInstanceMiddleware


class SessionContext:
    def __init__(self):
        self.request_context = SimpleNamespace(protocol_version="2025-11-25")
        self.state = {}
        self.request_state = {}
        self.thread_ids = []

    async def set_state(self, key, value, *, serializable=True):
        self.thread_ids.append(threading.get_ident())
        if serializable:
            self.request_state.pop(key, None)
            self.state[key] = value
        else:
            self.request_state[key] = value

    async def get_state(self, key):
        return self.request_state.get(key, self.state.get(key))


@pytest.fixture
def local_discovery(monkeypatch):
    monkeypatch.setattr(config, "transport_mode", "stdio")
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(PluginHub, "is_configured", lambda: False)
    monkeypatch.delenv("UNITY_MCP_DEFAULT_INSTANCE", raising=False)
    pool = uc.UnityConnectionPool()
    monkeypatch.setattr(uc, "get_unity_connection_pool", lambda: pool)
    target = SimpleNamespace(
        id="Main@deadbeef", hash="deadbeef", name="Main", port=6400, path="/Owned/Main/Assets"
    )
    return pool, target, UnityInstanceMiddleware(), SessionContext()


def gated_discovery(monkeypatch, target):
    loop = asyncio.get_running_loop()
    loop_thread = threading.get_ident()
    started = asyncio.Event()
    completed = asyncio.Event()
    release = threading.Event()
    threads = []

    def scan(*_args):
        thread = threading.get_ident()
        threads.append(thread)
        loop.call_soon_threadsafe(started.set)
        try:
            # A baseline main-thread call returns immediately, so a failing test
            # never deadlocks its own event loop waiting for the release task.
            if thread != loop_thread:
                assert release.wait(watchdog_timeout()), "Discovery worker was not released"
            return target
        finally:
            loop.call_soon_threadsafe(completed.set)

    monkeypatch.setattr(PortDiscovery, "discover_unity_instance", scan)
    monkeypatch.setattr(PortDiscovery, "discover_all_unity_instances", lambda: [scan()])
    return started, completed, release, threads


@pytest.mark.asyncio
@pytest.mark.parametrize("outcome", ["recover", "offline", "different_launch", "reload_only"])
async def test_known_exact_selector_rechecks_empty_inventory_without_sending_commands(
    local_discovery, tmp_path, monkeypatch, outcome
):
    pool, target, middleware, ctx = local_discovery
    monkeypatch.setenv("UNITY_MCP_STATUS_DIR", str(tmp_path))
    generation = "a" * 32
    received = []
    probes = 0
    peers = set()
    status = tmp_path / "unity-mcp-status-deadbeef.json"

    async def greet(reader, writer):
        nonlocal probes
        peers.add(asyncio.current_task())
        probes += 1
        try:
            if probes == 3 and outcome == "reload_only":
                heartbeat = json.loads(status.read_text(encoding="utf-8"))
                heartbeat["reloading"] = True
                status.write_text(json.dumps(heartbeat), encoding="utf-8")
            if probes == 1 or (probes == 4 and outcome in {"recover", "different_launch"}):
                launch = "b" * 32 if probes == 4 and outcome == "different_launch" else generation
                writer.write(
                    f"WELCOME UNITY-MCP 2 FRAMING=1 AUTH=HMAC-SHA256 SERVER={launch} "
                    f"CHALLENGE={'c' * 64}\n".encode("ascii")
                )
                await writer.drain()
                received.append(await reader.read())
        finally:
            writer.close()
            await writer.wait_closed()

    server = await asyncio.start_server(greet, "127.0.0.1", 0)
    async with server:
        status.write_text(
            json.dumps(
                {
                    "project_path": target.path,
                    "unity_port": server.sockets[0].getsockname()[1],
                    "listener_generation": generation,
                }
            ),
            encoding="utf-8",
        )
        # The implicit inventory and a later explicit selector see the same Editor.
        assert [row.id for row in await uc.run_discovery(pool.discover_all_instances)] == [
            target.id
        ]
        if outcome == "recover":
            assert await middleware._resolve_instance_value(target.id, ctx) == target.id
            assert pool._known_instances[target.id].listener_generation == generation
        else:
            with pytest.raises(ValueError, match="Available: none"):
                await middleware._resolve_instance_value(target.id, ctx)
            assert target.id not in pool._known_instances
        await asyncio.wait_for(asyncio.gather(*peers), watchdog_timeout())
    assert probes == 4
    assert received and all(payload == b"" for payload in received)
    assert pool._connections == {} and ctx.state == {}


@pytest.mark.asyncio
@pytest.mark.parametrize("outcome", ["recover", "missing", "other_root", "displaced"])
async def test_known_exact_selector_rechecks_its_own_project_with_a_remaining_neighbor(
    local_discovery, monkeypatch, outcome
):
    pool, target, middleware, ctx = local_discovery
    target.status, target.listener_generation = "running", "a" * 32
    other = SimpleNamespace(
        id="Other@cafebabe", port=target.port if outcome == "displaced" else 6401
    )
    replacement = SimpleNamespace(**vars(target))
    if outcome == "other_root":
        replacement.path = "/Another/Main/Assets"
    observations = [target, None]
    if outcome != "displaced":
        observations.append(None if outcome == "missing" else replacement)
    observed = iter(observations)
    monkeypatch.setattr(PortDiscovery, "discover_unity_instance", lambda _: next(observed))
    monkeypatch.setattr(
        PortDiscovery,
        "discover_target_candidates",
        lambda _, previous_port: [other] if previous_port == other.port else [],
    )
    monkeypatch.setattr(
        PortDiscovery, "discover_all_unity_instances", lambda: pytest.fail("full scan")
    )
    assert await middleware._resolve_instance_value(target.id, ctx) == target.id
    if outcome != "displaced":
        pool._known_instances[other.id] = other
    if outcome == "recover":
        assert await middleware._resolve_instance_value(target.id, ctx) == target.id
        assert set(pool._known_instances) == {target.id, other.id}
    else:
        with pytest.raises(ValueError, match="Instance 'Main@deadbeef' not found"):
            await middleware._resolve_instance_value(target.id, ctx)
        assert set(pool._known_instances) == ({other.id} if outcome != "displaced" else set())
    assert list(observed) == []
    assert pool._connections == {} and ctx.state == {}


@pytest.mark.asyncio
@pytest.mark.parametrize("stop", ["cancel", "deadline"])
async def test_empty_recheck_keeps_selection_owner_cancellation_and_deadline(
    local_discovery, monkeypatch, stop
):
    from transport.command_timeout import stdio_request_deadline

    pool, target, middleware, ctx = local_discovery
    target.status, target.listener_generation = "running", "a" * 32
    rechecking = asyncio.Event()
    loop = asyncio.get_running_loop()
    lookups = []

    def lookup(identifier):
        lookups.append(identifier)
        if len(lookups) == 2:
            return None
        if len(lookups) == 3:
            loop.call_soon_threadsafe(rechecking.set)
            assert uc._connection_selection.get().cancelled.wait(watchdog_timeout())
        return target

    monkeypatch.setattr(PortDiscovery, "discover_unity_instance", lookup)
    monkeypatch.setattr(PortDiscovery, "discover_target_candidates", lambda *_: [])
    assert await middleware._resolve_instance_value(target.id, ctx) == target.id
    token = stdio_request_deadline.set(loop.time() + watchdog_timeout(1))
    try:
        request = asyncio.create_task(middleware._resolve_instance_value(target.id, ctx))
    finally:
        stdio_request_deadline.reset(token)
    try:
        await await_signal(rechecking, "fresh target recheck", producers=[request])
        if stop == "cancel":
            request.cancel()
        with pytest.raises(asyncio.CancelledError if stop == "cancel" else TimeoutError):
            await request
    finally:
        await asyncio.gather(*pool._resync_workers, return_exceptions=True)
    assert lookups == [target.id] * 3
    assert not pool._known_instances and not ctx.state


@pytest.mark.asyncio
@pytest.mark.parametrize("abandon", ["leader", "follower", "deadline"])
async def test_concurrent_full_inventory_preserves_each_selector_and_deadline(
    local_discovery, public_selection, monkeypatch, abandon
):
    from transport.command_timeout import stdio_request_deadline

    pool, target, middleware, ctx = local_discovery
    other = SimpleNamespace(id="Other@cafebabe", hash="cafebabe", name="Other", port=6401)
    rows = [target, other]
    pool._default_instance_id = "Other"
    scans = []
    loop = asyncio.get_running_loop()
    started, release = asyncio.Event(), threading.Event()

    def scan():
        scans.append(1)
        loop.call_soon_threadsafe(started.set)
        assert release.wait(watchdog_timeout())
        return list(rows)

    monkeypatch.setattr(PortDiscovery, "discover_all_unity_instances", scan)
    deadline = loop.time() + watchdog_timeout(0.25) if abandon == "deadline" else None
    token = stdio_request_deadline.set(deadline)
    try:
        first = asyncio.create_task(middleware._resolve_instance_value("dead", ctx))
    finally:
        stdio_request_deadline.reset(token)
    requests = [first]
    expected = [target.id]
    try:
        await await_signal(started, "full inventory probe", producers=[first])
        for selector, answer in [("dead", target.id), ("Other", other.id), (6401, other.id)] * 4:
            requests.append(asyncio.create_task(middleware._resolve_instance_value(selector, ctx)))
            expected.append(answer)
        requests.append(asyncio.create_task(middleware._maybe_autoselect_instance(ctx)))
        expected.append(other.id)
        selected_ctx = SessionContext()
        public = asyncio.create_task(public_selection(selected_ctx, target.name))
        await asyncio.sleep(0)
        cancelled = requests[1] if abandon == "follower" else first
        if abandon != "deadline":
            cancelled.cancel()
        # Middleware retains its existing no-observation error on an elapsed discovery budget.
        with pytest.raises(ValueError if abandon == "deadline" else asyncio.CancelledError):
            await cancelled
    finally:
        release.set()
        results = await asyncio.gather(*requests, return_exceptions=True)
    assert (await public)["data"]["instance"] == target.id
    assert await middleware.get_active_instance(selected_ctx) == target.id
    assert [value for request, value in zip(requests, results) if request is not cancelled] == [
        value for request, value in zip(requests, expected) if request is not cancelled
    ]
    assert len(scans) == 1
    replacement = SimpleNamespace(id="Third@12345678", hash="12345678", name="Third", port=6401)
    rows[1] = replacement
    assert await middleware._resolve_instance_value(6401, ctx) == replacement.id
    assert len(scans) == 2 and not ctx.state and not pool._connections


@pytest.mark.asyncio
@pytest.mark.parametrize("abandon", ["cancel_first", "cancel_follower", "deadline"])
async def test_overlapping_exact_selection_shares_only_the_current_listener_observation(
    local_discovery, monkeypatch, abandon
):
    from transport.command_timeout import stdio_request_deadline

    pool, target, middleware, ctx = local_discovery
    loop = asyncio.get_running_loop()
    entered, release = asyncio.Event(), threading.Event()
    port, generation = 6400, "a" * 32
    probes = []

    def entries():
        return [
            (
                Path("unity-mcp-status-deadbeef.json"),
                {
                    "project_path": target.path,
                    "unity_port": port,
                    "listener_generation": generation,
                },
                datetime.now(timezone.utc),
            )
        ]

    def probe(observed_port):
        probes.append(observed_port)
        if len(probes) == 1:
            loop.call_soon_threadsafe(entered.set)
            assert release.wait(watchdog_timeout())
        return generation

    monkeypatch.setattr(PortDiscovery, "_read_status_entries", entries)
    monkeypatch.setattr(PortDiscovery, "_try_probe_unity_mcp", probe)
    deadline = loop.time() + watchdog_timeout(0.25) if abandon == "deadline" else None
    token = stdio_request_deadline.set(deadline)
    try:
        first = asyncio.create_task(middleware._resolve_instance_value(target.id, ctx))
    finally:
        stdio_request_deadline.reset(token)
    requests = [first]
    try:
        await await_signal(entered, "first exact target probe", producers=[first])
        requests.extend(
            asyncio.create_task(middleware._resolve_instance_value(f" {target.id} ", ctx))
            for _ in range(8)
        )
        await asyncio.sleep(0)
        abandoned = requests[1] if abandon == "cancel_follower" else first
        if abandon != "deadline":
            abandoned.cancel()
        with pytest.raises(TimeoutError if abandon == "deadline" else asyncio.CancelledError):
            await abandoned
    finally:
        release.set()
        results = await asyncio.gather(*requests, return_exceptions=True)
    assert all(
        result == target.id
        for request, result in zip(requests, results)
        if request is not abandoned
    )
    assert probes == [6400]
    assert pool._known_instances[target.id].listener_generation == generation
    port, generation = 6402, "b" * 32
    assert await middleware._resolve_instance_value(target.id, ctx) == target.id
    assert probes == [6400, 6402]
    assert pool._known_instances[target.id].listener_generation == generation
    assert pool._connections == {} and ctx.state == {}


@pytest.mark.asyncio
async def test_contended_exact_selectors_keep_separate_bounded_fallback_observations(
    local_discovery, monkeypatch
):
    pool, target, middleware, ctx = local_discovery
    pool.MAX_CONNECTIONS = 2
    loop = asyncio.get_running_loop()
    entered, release = asyncio.Event(), threading.Event()
    lookups, inventories = [], []

    def discover(selector):
        lookups.append(selector)
        if selector == target.id:
            loop.call_soon_threadsafe(entered.set)
            assert release.wait(watchdog_timeout())
            return target
        return None

    def candidates(selector, previous_port):
        inventories.append((selector, previous_port))
        return []

    monkeypatch.setattr(PortDiscovery, "discover_unity_instance", discover)
    monkeypatch.setattr(PortDiscovery, "discover_target_candidates", candidates)
    requests = [asyncio.create_task(middleware._resolve_instance_value(target.id, ctx))]
    try:
        await await_signal(entered, "exact target probe", producers=requests)
        requests.extend(
            asyncio.create_task(middleware._resolve_instance_value("Missing@cafebabe", ctx))
            for _ in range(6)
        )
        await asyncio.sleep(0)
        with pytest.raises(ConnectionError, match="selection capacity"):
            await middleware._resolve_instance_value("Extra@12345678", ctx)
    finally:
        release.set()
        first, *missing = await asyncio.gather(*requests, return_exceptions=True)
    assert first == target.id
    assert all(
        isinstance(error, ValueError) and "Missing@cafebabe" in str(error) for error in missing
    )
    assert lookups == [target.id, "Missing@cafebabe"]
    assert inventories == [("Missing@cafebabe", None)]


@pytest.mark.asyncio
@pytest.mark.parametrize("reset", [False, True])
@pytest.mark.parametrize("exact", [False, True])
async def test_completed_observation_cannot_satisfy_request_while_delivery_is_pending(
    local_discovery, monkeypatch, reset, exact
):
    pool, target, middleware, ctx = local_discovery
    selector = target.id if exact else target.hash[:4]
    inventory = [target]
    observed, deliver = asyncio.Event(), threading.Event()
    submitted = []
    submit = uc.submit_owned_executor

    def delay_first_result(loop, executor, function, *args):
        submitted.append(args[-1])
        if len(submitted) != 1:
            return submit(loop, executor, function, *args)

        def delayed(*worker_args):
            result = function(*worker_args)
            loop.call_soon_threadsafe(observed.set)
            assert deliver.wait(watchdog_timeout())
            return result

        return submit(loop, executor, delayed, *args)

    monkeypatch.setattr(uc, "submit_owned_executor", delay_first_result)
    monkeypatch.setattr(PortDiscovery, "discover_all_unity_instances", lambda: list(inventory))
    monkeypatch.setattr(
        PortDiscovery,
        "discover_unity_instance",
        lambda value: next((candidate for candidate in inventory if candidate.id == value), None),
    )
    first = asyncio.create_task(middleware._resolve_instance_value(selector, ctx))
    try:
        await await_signal(observed, "completed metadata worker", producers=[first])
        replacement = SimpleNamespace(**vars(target))
        replacement.port += 1
        inventory[0] = replacement
        second = asyncio.create_task(middleware._resolve_instance_value(selector, ctx))
        await asyncio.sleep(0)
        if reset:
            pool.disconnect_all()
    finally:
        deliver.set()
    results = await asyncio.gather(first, second, return_exceptions=True)
    if reset:
        error_type, detail = (
            (ConnectionError, "retired") if exact else (ValueError, "Available: none")
        )
        assert all(isinstance(error, error_type) and detail in str(error) for error in results)
        assert pool._known_instances == {}
        assert await middleware._resolve_instance_value(selector, ctx) == target.id
    else:
        assert results == [target.id, target.id]
    assert submitted == [target.id if exact else None] * 2
    assert pool._known_instances[target.id] is replacement


@pytest.mark.asyncio
@pytest.mark.parametrize("selector", ["Main@deadbeef", "dead", "6400", None])
async def test_local_selection_allows_other_requests_while_discovery_waits(
    local_discovery,
    monkeypatch,
    selector,
):
    pool, target, middleware, ctx = local_discovery
    started, _, release, threads = gated_discovery(monkeypatch, target)
    operation = (
        middleware._maybe_autoselect_instance(ctx)
        if selector is None
        else middleware._resolve_instance_value(selector, ctx)
    )
    request = asyncio.create_task(operation)
    try:
        await await_signal(started, "started")
        assert len(threads) == 1 and threads[0] != threading.get_ident(), (
            "Local discovery ran on the MCP event loop"
        )
        assert not request.done(), "Other requests cannot run until discovery completes"
        assert not ctx.state, "Selection was persisted before discovery completed"
    finally:
        release.set()
        result = await request
    assert result == target.id
    assert pool._connections == {}, "Metadata lookup opened a command connection"
    assert await ctx.get_state("unity_discovered_endpoint") is target
    assert set(ctx.thread_ids) == {threading.get_ident()}
    if selector is None:
        assert ctx.state == {middleware._ACTIVE_INSTANCE_STATE_KEY: target.id}
    else:
        assert not ctx.state, "Per-call selection changed session state"


@pytest.mark.asyncio
async def test_cancelled_autoselect_does_not_persist_late_discovery(
    local_discovery,
    monkeypatch,
):
    _, target, middleware, ctx = local_discovery
    started, completed, release, _ = gated_discovery(monkeypatch, target)
    request = asyncio.create_task(middleware._maybe_autoselect_instance(ctx))
    try:
        await await_signal(started, "started")
        assert not request.done(), "Discovery blocked the caller until after selection"
        request.cancel()
        with pytest.raises(asyncio.CancelledError):
            await request
    finally:
        release.set()
        await await_signal(completed, "completed")
        if not request.done():
            await request
    assert ctx.state == {}, "Cancelled discovery persisted a session selection"


@pytest.mark.asyncio
@pytest.mark.parametrize("abandon", ["cancel", "deadline"])
async def test_abandoned_scan_releases_next_waiter_without_probing_more_ports(
    local_discovery, public_selection, monkeypatch, abandon
):
    from transport.command_timeout import stdio_request_deadline

    pool, _, _, ctx = local_discovery
    loop = asyncio.get_running_loop()
    started, waiting = asyncio.Event(), asyncio.Event()
    release = threading.Event()
    owners = []
    probes = []
    ports = list(range(6401, 6412))  # More than one bounded batch.

    def entries():
        owners.append(uc._connection_selection.get())
        return [
            (
                Path(f"unity-mcp-status-{port:08x}.json"),
                {"project_path": f"/Project{port}/Assets", "unity_port": port},
                datetime.now(timezone.utc),
            )
            for port in ports
        ]

    def probe(port):
        selection = uc._connection_selection.get()
        probes.append((selection, port))
        if len(probes) == 1:
            loop.call_soon_threadsafe(started.set)
            assert release.wait(watchdog_timeout())
        return True

    def waiting_discovery():
        loop.call_soon_threadsafe(waiting.set)
        return pool.discover_all_instances()

    monkeypatch.setattr(PortDiscovery, "_read_status_entries", entries)
    monkeypatch.setattr(PortDiscovery, "_try_probe_unity_mcp", probe)
    # The next caller should perform a full scan if the first one is abandoned.
    assert pool._last_full_scan is None
    deadline = loop.time() + watchdog_timeout(0.25) if abandon == "deadline" else None
    token = stdio_request_deadline.set(deadline)
    try:
        first = asyncio.create_task(public_selection(ctx, "6401"))
    finally:
        stdio_request_deadline.reset(token)
    second = None
    try:
        await await_signal(started, "first probe")
        second = asyncio.create_task(uc.run_discovery(waiting_discovery))
        await await_signal(waiting, "second selection")
        if abandon == "cancel":
            first.cancel()
        with pytest.raises(asyncio.CancelledError if abandon == "cancel" else TimeoutError):
            await first
        assert not second.done()
        if deadline is not None:
            assert owners[0].deadline == deadline
    finally:
        release.set()
        await asyncio.gather(first, return_exceptions=True)
        if second is not None:
            result = await second
    assert sorted(instance.port for instance in result) == ports
    assert len(owners) == 2 and owners[0] is not owners[1]
    initial = [port for owner, port in probes if owner is owners[0]]
    # Already started peers may finish, but cancellation must prevent the next wave.
    assert ports[0] in initial and set(initial).issubset(ports[:8])
    assert sorted(port for owner, port in probes if owner is owners[1]) == ports
    assert ctx.state == {}


@pytest.fixture
def public_selection(local_discovery, monkeypatch):
    import services.tools.set_active_instance as selection_tool

    pool, _, middleware, _ = local_discovery
    monkeypatch.setattr(selection_tool, "get_unity_connection_pool", lambda: pool)
    monkeypatch.setattr(selection_tool, "get_unity_instance_middleware", lambda: middleware)
    monkeypatch.setattr(selection_tool, "is_sessionless", lambda _: False)
    return selection_tool.set_active_instance


@pytest.mark.asyncio
@pytest.mark.parametrize("transport,button", [("http", "Connect"), ("stdio", "Start Session")])
async def test_empty_inventory_names_the_transport_button(
    local_discovery, public_selection, monkeypatch, transport, button
):
    pool, _, _, ctx = local_discovery
    monkeypatch.setattr(config, "transport_mode", transport)

    async def no_sessions(**kwargs):
        return SimpleNamespace(sessions={})

    async def no_editors():
        return []

    monkeypatch.setattr(PluginHub, "get_sessions", no_sessions)
    monkeypatch.setattr(pool, "discover_fresh_inventory", no_editors)
    result = await public_selection(ctx, "Main")
    assert not result["success"]
    assert f"press '{button}'" in result["error"]


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "selector,expected_scans", [("Main@deadbeef", ["Main@deadbeef"]), ("dead", ["all"])]
)
async def test_selection_tool_only_discovers_its_destination(
    local_discovery, public_selection, monkeypatch, selector, expected_scans
):
    from fastmcp import Client, FastMCP

    _, target, middleware, _ = local_discovery
    scans = []

    def discover_one(value):
        scans.append(value)
        return target

    def discover_all():
        scans.append("all")
        return [target]

    monkeypatch.setattr(PortDiscovery, "discover_unity_instance", discover_one)
    monkeypatch.setattr(PortDiscovery, "discover_all_unity_instances", discover_all)
    server = FastMCP("stdio selection")
    server.add_middleware(middleware)
    server.tool(public_selection)
    async with Client(server, mode="legacy", cache=False) as client:
        result = await client.call_tool("set_active_instance", {"instance": selector})
    assert result.data["data"]["instance"] == target.id
    assert scans == expected_scans


@pytest.mark.asyncio
@pytest.mark.parametrize("selector", ["Main@deadbeef", "dead", "6400"])
async def test_public_selection_keeps_event_loop_responsive(
    local_discovery, public_selection, monkeypatch, selector
):
    pool, target, middleware, ctx = local_discovery
    started, _, release, threads = gated_discovery(monkeypatch, target)
    request = asyncio.create_task(public_selection(ctx, selector))
    try:
        await await_signal(started, "started")
        assert len(threads) == 1 and threads[0] != threading.get_ident()
        assert not request.done()
        assert ctx.state == {}
    finally:
        release.set()
        result = await request

    assert result["success"] is True
    assert result["data"]["instance"] == target.id
    assert await middleware.get_active_instance(ctx) == target.id
    assert ctx.thread_ids == [threading.get_ident()]
    assert pool._connections == {}


@pytest.mark.asyncio
@pytest.mark.parametrize("stale", [False, True])
async def test_missing_public_exact_selector_never_probes_running_neighbor(
    local_discovery, public_selection, monkeypatch, tmp_path, stale
):
    from fastmcp import Client, FastMCP

    pool, target, middleware, _ = local_discovery
    monkeypatch.setenv("UNITY_MCP_STATUS_DIR", str(tmp_path))
    neighbor = 6401
    live = {target.port, neighbor}
    probes = []
    monkeypatch.setattr(
        PortDiscovery, "_try_probe_unity_mcp", lambda port: probes.append(port) or port in live
    )
    server = FastMCP("missing stdio target")
    server.add_middleware(middleware)
    server.tool(public_selection)
    async with Client(server, mode="legacy", cache=False) as client:
        # Warm the SDK's result-schema cache. Its separate tools/list request
        # deliberately observes every Editor and is independent of the selector.
        await client.list_tools()
        (tmp_path / "unity-mcp-status-cafebabe.json").write_text(
            json.dumps({"project_path": "/Owned/Other/Assets", "unity_port": neighbor}),
            encoding="utf-8",
        )
        if stale:
            (tmp_path / "unity-mcp-status-deadbeef.json").write_text(
                json.dumps({"project_path": target.path, "unity_port": target.port}),
                encoding="utf-8",
            )
            selected = await client.call_tool_mcp("set_active_instance", {"instance": target.id})
            assert selected.structured_content["success"] and target.id in pool._known_instances
            live.remove(target.port)
        result = await client.call_tool_mcp("set_active_instance", {"instance": target.id})
    assert not result.structured_content["success"]
    assert target.id in result.structured_content["error"]
    assert "No Unity instances" not in result.structured_content["error"]
    assert neighbor not in probes
    assert target.id not in pool._known_instances and not pool._connections


@pytest.mark.asyncio
@pytest.mark.parametrize("selector", ["Main@deadbeef", "dead", "6400"])
async def test_cancelled_public_selection_does_not_persist_late_discovery(
    local_discovery, public_selection, monkeypatch, selector
):
    _, target, _, ctx = local_discovery
    started, completed, release, _ = gated_discovery(monkeypatch, target)
    request = asyncio.create_task(public_selection(ctx, selector))
    try:
        await await_signal(started, "started")
        assert not request.done(), "Public discovery blocked the MCP event loop"
        request.cancel()
        with pytest.raises(asyncio.CancelledError):
            await request
    finally:
        release.set()
        await await_signal(completed, "completed")
        if not request.done():
            await request

    assert ctx.state == {}


@pytest.mark.asyncio
async def test_missing_exact_selection_recheck_stays_off_event_loop(
    local_discovery,
    monkeypatch,
):
    _, target, middleware, ctx = local_discovery
    threads = []

    def absent(_identifier):
        threads.append(threading.get_ident())
        return None

    def targeted_scan(*_):
        threads.append(threading.get_ident())
        return [target]

    monkeypatch.setattr(PortDiscovery, "discover_unity_instance", absent)
    monkeypatch.setattr(PortDiscovery, "discover_target_candidates", targeted_scan)
    with pytest.raises(ValueError, match="Instance 'Missing@cafebabe' not found"):
        await middleware._resolve_instance_value("Missing@cafebabe", ctx)
    assert len(threads) == 2
    assert all(thread != threading.get_ident() for thread in threads)
    assert ctx.state == {}


@pytest.mark.asyncio
async def test_late_autoselect_preserves_explicit_public_tool_selection(
    local_discovery, monkeypatch
):
    import services.tools.set_active_instance as selection_tool

    pool, target, middleware, ctx = local_discovery
    other = SimpleNamespace(id="Other@cafebabe", hash="cafebabe", name="Other", port=6401)
    original_select = middleware._select_if_unset
    observed, explicit_selected = asyncio.Event(), asyncio.Event()
    inventory = [target]

    async def select_after_explicit_write(context, candidate):
        # Delay the state write after the singleton observation is complete.
        observed.set()
        await explicit_selected.wait()
        return await original_select(context, candidate)

    monkeypatch.setattr(PortDiscovery, "discover_all_unity_instances", lambda: list(inventory))
    monkeypatch.setattr(middleware, "_select_if_unset", select_after_explicit_write)
    monkeypatch.setattr(
        PortDiscovery,
        "discover_unity_instance",
        lambda value: next((row for row in inventory if row.id == value), None),
    )
    monkeypatch.setattr(selection_tool, "get_unity_connection_pool", lambda: pool)
    monkeypatch.setattr(selection_tool, "get_unity_instance_middleware", lambda: middleware)
    monkeypatch.setattr(selection_tool, "is_sessionless", lambda _: False)
    automatic = asyncio.create_task(middleware._maybe_autoselect_instance(ctx))
    try:
        await await_signal(observed, "automatic singleton selection", producers=[automatic])
        inventory.append(other)
        result = await selection_tool.set_active_instance(ctx, other.id)
        explicit_selected.set()
        assert result["success"] and result["data"]["instance"] == other.id
        assert await middleware.get_active_instance(ctx) == other.id
    finally:
        explicit_selected.set()
        automatic_result = await automatic
    assert automatic_result == other.id
    assert await middleware.get_active_instance(ctx) == other.id


@pytest.mark.asyncio
@pytest.mark.parametrize("explicit_action", ["set", "clear"])
async def test_auto_selection_state_read_and_write_cannot_overwrite_explicit_writer(
    local_discovery,
    monkeypatch,
    explicit_action,
):
    _, target, middleware, _ = local_discovery
    reading = asyncio.Event()
    release_read = asyncio.Event()

    class DelayedStateContext(SessionContext):
        async def get_state(self, key):
            value = await super().get_state(key)
            reading.set()
            await release_read.wait()
            return value

    ctx = DelayedStateContext()
    monkeypatch.setattr(PortDiscovery, "discover_all_unity_instances", lambda: [target])
    automatic = asyncio.create_task(middleware._maybe_autoselect_instance(ctx))
    explicit = None
    try:
        await await_signal(reading, "reading")
        operation = (
            middleware.set_active_instance(ctx, "Other@cafebabe")
            if explicit_action == "set"
            else middleware.clear_active_instance(ctx)
        )
        explicit = asyncio.create_task(operation)
        await asyncio.sleep(0)
        assert not explicit.done(), "An explicit writer interleaved automatic state read/write"
    finally:
        release_read.set()
        await automatic
        if explicit is not None:
            await explicit
    expected = "Other@cafebabe" if explicit_action == "set" else None
    assert ctx.state[middleware._ACTIVE_INSTANCE_STATE_KEY] == expected


@pytest.mark.asyncio
async def test_cancelled_state_read_releases_selection_lock(local_discovery, monkeypatch):
    _, target, middleware, _ = local_discovery
    reading = asyncio.Event()

    class CancelledReadContext(SessionContext):
        async def get_state(self, key):
            reading.set()
            await asyncio.Event().wait()

    ctx = CancelledReadContext()
    monkeypatch.setattr(PortDiscovery, "discover_all_unity_instances", lambda: [target])
    automatic = asyncio.create_task(middleware._maybe_autoselect_instance(ctx))
    try:
        await await_signal(reading, "reading")
    finally:
        automatic.cancel()
        with pytest.raises(asyncio.CancelledError):
            await automatic
    await asyncio.wait_for(
        middleware.set_active_instance(ctx, "Other@cafebabe"), watchdog_timeout()
    )
    assert ctx.state[middleware._ACTIVE_INSTANCE_STATE_KEY] == "Other@cafebabe"


@pytest.mark.asyncio
@pytest.mark.parametrize("resource", ["instances", "editor_state", "custom_tools"])
@pytest.mark.parametrize("cancelled", [False, True])
async def test_resource_reads_allow_other_requests_while_discovery_waits(
    local_discovery, monkeypatch, resource, cancelled
):
    from services.resources import custom_tools, editor_state, unity_instances
    import services.custom_tool_service as custom_tool_service

    pool, target, _, ctx = local_discovery
    target.to_dict = lambda: {"id": target.id}
    monkeypatch.setattr(unity_instances, "get_unity_connection_pool", lambda: pool)
    monkeypatch.setattr(custom_tool_service, "get_unity_connection_pool", lambda: pool)
    started, completed, release, threads = gated_discovery(monkeypatch, target)
    listed = []

    async def selected(_ctx):
        return target.id

    async def principal(_ctx):
        return "owned-user"

    async def list_tools(project_id, *, user_id):
        listed.append((project_id, user_id, threading.get_ident()))
        return []

    monkeypatch.setattr(custom_tools, "get_unity_instance_from_context", selected)
    monkeypatch.setattr(custom_tools, "get_user_id_from_context", principal)
    monkeypatch.setattr(
        custom_tools.CustomToolService,
        "get_instance",
        lambda: SimpleNamespace(list_registered_tools=list_tools),
    )
    operations = {
        "instances": unity_instances.unity_instances,
        "editor_state": editor_state.infer_single_instance_id,
        "custom_tools": custom_tools.get_custom_tools,
    }
    request = asyncio.create_task(operations[resource](ctx))
    try:
        await await_signal(started, "started")
        assert len(threads) == 1 and threads[0] != threading.get_ident(), (
            "Resource discovery ran on the MCP event loop"
        )
        assert not request.done(), "Other requests cannot run until resource discovery completes"
        assert listed == [], "Custom tool listing ran before project resolution completed"
        if cancelled:
            request.cancel()
            with pytest.raises(asyncio.CancelledError):
                await request
    finally:
        release.set()
        result = (await asyncio.gather(request, return_exceptions=True))[0]
        await await_signal(completed, "completed")
    if cancelled:
        assert isinstance(result, asyncio.CancelledError)
        assert listed == [], "Cancelled resource read listed tools after project resolution"
    elif resource == "instances":
        assert result["success"] and result["instances"] == [{"id": target.id}]
    elif resource == "editor_state":
        assert result == target.id
    else:
        assert result.success and result.data.project_id == target.hash
        assert result.data.tool_count == 0
        assert listed == [(target.hash, "owned-user", threading.get_ident())]
    assert ctx.state == {}, "Resource metadata lookup changed session selection"
    assert pool._connections == {}, "Resource metadata lookup opened a command connection"


@pytest.mark.asyncio
@pytest.mark.parametrize("resource", ["instances", "editor_state"])
async def test_resource_discovery_errors_keep_existing_response_contract(
    local_discovery, monkeypatch, resource
):
    from services.resources import editor_state, unity_instances

    pool, _, _, ctx = local_discovery
    threads = []

    def unavailable():
        threads.append(threading.get_ident())
        raise OSError("fixture discovery unavailable")

    monkeypatch.setattr(PortDiscovery, "discover_all_unity_instances", unavailable)
    monkeypatch.setattr(unity_instances, "get_unity_connection_pool", lambda: pool)
    if resource == "instances":
        result = await unity_instances.unity_instances(ctx)
        assert result == {
            "success": False,
            "error": "Failed to list Unity instances: fixture discovery unavailable",
            "instance_count": 0,
            "instances": [],
        }
    else:
        assert await editor_state.infer_single_instance_id(ctx) is None
    assert len(threads) == 1 and threads[0] != threading.get_ident()
    assert ctx.state == {}


@pytest.mark.asyncio
@pytest.mark.parametrize("entrypoint", ["generic", "global", "rest_execute", "rest_list"])
async def test_custom_tool_entrypoints_allow_other_requests_while_discovery_waits(
    local_discovery, monkeypatch, entrypoint
):
    import httpx
    from fastmcp import FastMCP
    import main
    from models.models import MCPResponse, ToolDefinitionModel
    import services.custom_tool_service as custom_tool_service
    import services.tools.execute_custom_tool as execution_tool
    from transport.models import SessionDetails, SessionList

    pool, target, _, ctx = local_discovery
    monkeypatch.setattr(custom_tool_service, "get_unity_connection_pool", lambda: pool)
    monkeypatch.setattr(custom_tool_service.CustomToolService, "_instance", None)
    monkeypatch.setattr(main, "custom_tool_service", None)
    monkeypatch.setattr(config, "local_auth_token", "discovery-fixture-token")
    started, completed, release, threads = gated_discovery(monkeypatch, target)
    dispatched = []

    async def selected(_ctx):
        return target.id

    async def principal(_ctx):
        return "owned-user"

    async def execute(project_id, tool_name, instance, params, **options):
        dispatched.append((project_id, tool_name, instance, params, options, threading.get_ident()))
        return MCPResponse(success=True, data={"resolved": project_id})

    async def listing(project_id):
        dispatched.append((project_id, threading.get_ident()))
        return []

    async def sessions():
        return SessionList(
            sessions={
                "fixture-session": SessionDetails(
                    project=target.name, hash=target.hash, unity_version="6000", connected_at="now"
                )
            }
        )

    for module in (custom_tool_service, execution_tool):
        monkeypatch.setattr(module, "get_unity_instance_from_context", selected)
        monkeypatch.setattr(module, "get_user_id_from_context", principal)
    monkeypatch.setattr(PluginHub, "get_sessions", sessions)
    server = main.create_mcp_server(False) if entrypoint.startswith("rest_") else FastMCP("fixture")
    service = (
        custom_tool_service.CustomToolService.get_instance()
        if entrypoint.startswith("rest_")
        else custom_tool_service.CustomToolService(server)
    )
    monkeypatch.setattr(service, "execute_tool", execute)
    monkeypatch.setattr(service, "list_registered_tools", listing)

    async def invoke():
        if entrypoint == "generic":
            return await execution_tool.execute_custom_tool(ctx, "fixture_tool", {"value": 3})
        if entrypoint == "global":
            handler = service._build_global_tool_handler(ToolDefinitionModel(name="fixture_tool"))
            return await handler(ctx, value=3)
        async with httpx.AsyncClient(
            transport=httpx.ASGITransport(app=server.http_app()),
            base_url="http://fixture",
            headers={"X-Unity-MCP-Token": "discovery-fixture-token"},
        ) as client:
            if entrypoint == "rest_execute":
                response = await client.post(
                    "/api/command",
                    json={
                        "type": "execute_custom_tool",
                        "unity_instance": target.id,
                        "params": {"tool_name": "fixture_tool", "parameters": {"value": 3}},
                    },
                )
            else:
                response = await client.get("/api/custom-tools", params={"instance": target.id})
            assert response.status_code == 200, response.text
            return MCPResponse(**response.json())

    request = asyncio.create_task(invoke())
    try:
        await await_signal(started, "started")
        assert len(threads) == 1 and threads[0] != threading.get_ident(), (
            "Custom tool entrypoint discovery ran on the MCP event loop"
        )
        assert not request.done(), "Other requests cannot run until project discovery completes"
        assert dispatched == [], "Custom tool was dispatched before project discovery completed"
    finally:
        release.set()
        result = await request
        await await_signal(completed, "completed")
    assert result.success
    if entrypoint == "rest_list":
        assert dispatched == [(target.hash, threading.get_ident())]
    else:
        options = {"user_id": "owned-user"} if entrypoint in ("generic", "global") else {}
        if entrypoint == "global":
            options["omit_nulls"] = True
            options["_expected_contract"] = '{"parameters":[],"structured_output":true}'
        instance = target.hash if entrypoint == "rest_execute" else target.id
        assert dispatched == [
            (target.hash, "fixture_tool", instance, {"value": 3}, options, threading.get_ident())
        ]
    assert ctx.state == {}, "Custom tool project resolution changed session selection"
    assert pool._connections == {}, "Project resolution opened a legacy command connection"

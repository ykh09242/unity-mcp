"""Authenticated generation, stdio read counts, TTL and retained-copy bounds."""

from tests.timing import await_completion, await_signal, watchdog_timeout

import asyncio
import importlib
import socket
import threading
from contextlib import asynccontextmanager
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from models.response_limits import ResponseOwner, response_owner, response_size
from services.tools.shared_read_budget import SharedReadBudget
from services.tools.shared_tool_reads import SharedReadCapacityError, SharedToolReads
import services.tools.shared_tool_reads as sharing
import services.tools.test_job_wait as job_waits
import transport.legacy.unity_connection as connections


@pytest.fixture
def budget(monkeypatch):
    value = SharedReadBudget()
    monkeypatch.setattr(sharing, "shared_read_budget", value)
    yield value
    assert value.retained_bytes == 0


@pytest.mark.asyncio
async def test_retained_snapshot_and_detached_delivery_copies_have_separate_lifetimes(budget):
    reads = SharedToolReads(freshness_s=0.02, retention_s=0.02)
    source = {"data": "owned"}
    charge = response_size(source)
    owners = [ResponseOwner(), ResponseOwner()]

    async def fetch():
        return source

    for owner in owners:
        token = response_owner.set(owner)
        try:
            async with reads.session("generation") as read:
                assert await read.fetch(fetch) == source
        finally:
            response_owner.reset(token)
    try:
        assert budget.retained_bytes == 3 * charge
        await asyncio.wait_for(asyncio.shield(read.expiry_task), timeout=watchdog_timeout())
        assert budget.retained_bytes == 2 * charge
        owners[0].release()
        assert budget.retained_bytes == charge
    finally:
        for owner in owners:
            owner.release()
        await reads.invalidate("generation")


@pytest.mark.asyncio
async def test_copy_capacity_denial_does_not_repeat_rpc_or_return_uncharged_copy(budget):
    source = {"data": "owned"}
    budget.max_bytes = 2 * response_size(source)
    calls = 0

    async def fetch():
        nonlocal calls
        calls += 1
        return source

    first, second = ResponseOwner(), ResponseOwner()
    reads = SharedToolReads(freshness_s=1)
    async with reads.session("generation") as read:
        token = response_owner.set(first)
        try:
            await read.fetch(fetch)
        finally:
            response_owner.reset(token)
        token = response_owner.set(second)
        try:
            with pytest.raises(SharedReadCapacityError):
                await read.fetch(fetch)
        finally:
            response_owner.reset(token)
        assert calls == 1 and not second.entries
    assert budget.retained_bytes > 0
    first.release()
    second.release()


@pytest.mark.asyncio
async def test_cancel_during_cache_expiry_join_cannot_orphan_snapshot(budget):
    reads = SharedToolReads(freshness_s=1, retention_s=0.01)

    async def fetch():
        return {"data": "owned"}

    async with reads.session("generation") as read:
        await read.fetch(fetch)
    read.expiry_task.cancel()
    await asyncio.gather(read.expiry_task, return_exceptions=True)
    entered, drain = asyncio.Event(), asyncio.Event()

    async def parked_expiry():
        try:
            await asyncio.Future()
        finally:
            entered.set()
            await drain.wait()

    expiry = asyncio.create_task(parked_expiry())
    read.expiry_task = expiry
    await asyncio.sleep(0)

    async def join():
        async with reads.session("generation"):
            pytest.fail("cancelled join must not enter lease body")

    waiter = asyncio.create_task(join())
    try:
        await await_signal(entered, "expiry cancellation entered", producers=(waiter,))
        waiter.cancel()
        drain.set()
        with pytest.raises(asyncio.CancelledError):
            await waiter
        await asyncio.sleep(0.03)
        assert not reads._loops[asyncio.get_running_loop()]
    finally:
        drain.set()
        waiter.cancel()
        expiry.cancel()
        await asyncio.gather(waiter, expiry, return_exceptions=True)
        await reads.invalidate("generation")


@pytest.mark.asyncio
async def test_expiry_join_fault_preserves_original_error_and_drains_owned_tasks(
    budget, monkeypatch
):
    original_session = SharedToolReads.session
    calls = 0
    pools = []
    fault = RuntimeError("second session entry failed before expiry cancellation")

    @asynccontextmanager
    async def session(pool, key):
        nonlocal calls
        calls += 1
        if calls == 2:
            raise fault
        pools.append(pool)
        async with original_session(pool, key) as read:
            yield read

    monkeypatch.setattr(SharedToolReads, "session", session)
    before = asyncio.all_tasks()
    owner = asyncio.create_task(test_cancel_during_cache_expiry_join_cannot_orphan_snapshot(budget))
    try:
        with pytest.raises(RuntimeError, match="second session entry failed") as observed:
            await await_completion(owner, "early expiry-join failure teardown")
        assert observed.value is fault
        assert calls == 2
    finally:
        owner.cancel()
        await asyncio.gather(owner, return_exceptions=True)
        for pool in pools:
            await pool.invalidate("generation")
    assert asyncio.all_tasks() == before


@pytest.mark.asyncio
async def test_socket_fin_invalidates_authenticated_generation_without_sending_command(monkeypatch):
    left, right = socket.socketpair()
    conn = connections.UnityConnection(port=1111, auth_token_provider=lambda _: "x" * 64)
    conn.sock = left
    conn.session_generation = "owned-server:owned-session"
    pool = connections.UnityConnectionPool()
    pool._known_instances = {"Owned@synthetic": SimpleNamespace(id="Owned@synthetic")}
    pool._connections = {"Owned@synthetic": conn}
    monkeypatch.setattr(connections, "_unity_connection_pool", pool)
    monkeypatch.setattr(connections.config, "http_remote_hosted", False)
    try:
        assert (
            await connections.get_authenticated_stdio_generation("Owned@synthetic")
            == conn.session_generation
        )
        right.close()
        assert await connections.get_authenticated_stdio_generation("Owned@synthetic") is None
        assert conn.sock is None and conn.session_generation is None
    finally:
        left.close()
        right.close()


@pytest.mark.asyncio
@pytest.mark.parametrize("wait_timeout,replace", [(5, False), (5, True), (0, False)])
async def test_wait_for_operation_observes_only_the_original_busy_socket(
    monkeypatch, wait_timeout, replace
):
    from services.tools import wait_for_operation as waiting

    instance = "Owned@synthetic"
    pool = connections.UnityConnectionPool()
    conn = connections.UnityConnection(port=1111)
    pool._known_instances[instance] = SimpleNamespace(id=instance)
    pool._connections[instance] = conn
    monkeypatch.setattr(connections, "_unity_connection_pool", pool)
    monkeypatch.setattr(connections.config, "transport_mode", "stdio")
    monkeypatch.setattr(connections.config, "http_remote_hosted", False)
    monkeypatch.setattr(
        waiting, "get_unity_instance_from_context", AsyncMock(return_value=instance)
    )
    poll = AsyncMock(
        return_value={"success": True, "data": {"job_id": "job", "status": "succeeded"}}
    )
    monkeypatch.setattr(waiting, "async_send_command_with_retry", poll)
    submit = connections.submit_owned_executor
    probes = []
    probe_times = []
    inspected = asyncio.Event()

    def submit_probe(*args):
        probe_times.append(asyncio.get_running_loop().time())
        future = submit(*args)
        probes.append(future)
        future.add_done_callback(lambda _: inspected.set())
        return future

    monkeypatch.setattr(connections, "submit_owned_executor", submit_probe)
    left, peer = socket.socketpair()
    replacement, second_peer = socket.socketpair()
    with left, peer, replacement, second_peer:
        conn.sock = left
        conn.session_generation = "original"
        loop = asyncio.get_running_loop()
        started = loop.time()
        with conn._io_lock:
            observation = asyncio.create_task(
                waiting.wait_for_operation(context(), "package", "job", wait_timeout)
            )
            await await_signal(inspected, "first socket inspection", producers=[observation])
            if wait_timeout:
                await asyncio.sleep(0.15)
                if replace:
                    conn.sock = replacement
                    conn.session_generation = "replacement"
        result = await observation
    if wait_timeout and not replace:
        assert result["data"]["terminal"] is True
        deadline = poll.await_args.kwargs["_deadline"]
        assert started + wait_timeout <= deadline <= probe_times[0] + wait_timeout
        poll.assert_awaited_once_with(
            "manage_packages",
            {"action": "status", "job_id": "job"},
            instance_id=instance,
            retry_on_reload=False,
            _expected_generation="original",
            _deadline=deadline,
        )
    else:
        assert result["error"] == "observation_connection_unavailable_or_changed"
        poll.assert_not_awaited()
    if not wait_timeout:
        assert len(probes) == 1


@pytest.mark.asyncio
async def test_generation_probe_never_discovers_or_connects_and_rejects_ambiguous_alias(
    monkeypatch,
):
    def deny(*_, **__):
        pytest.fail("optional cache identity must never discover/connect")

    pool = connections.UnityConnectionPool()
    pool._known_instances = {
        "Owned@one": SimpleNamespace(
            id="Owned@one", name="Owned", hash="one", port=1111, path="owned-one"
        ),
        "Owned@two": SimpleNamespace(
            id="Owned@two", name="Owned", hash="two", port=2222, path="owned-two"
        ),
    }
    monkeypatch.setattr(connections.config, "http_remote_hosted", False)
    monkeypatch.setattr(connections, "get_unity_connection", deny)
    monkeypatch.setattr(connections.PortDiscovery, "discover_all_unity_instances", deny)
    monkeypatch.setattr(connections.UnityConnection, "connect", deny)
    monkeypatch.setattr(connections, "_unity_connection_pool", None)
    assert await connections.get_authenticated_stdio_generation("Owned@one") is None
    monkeypatch.setattr(connections, "_unity_connection_pool", pool)
    assert await connections.get_authenticated_stdio_generation("Owned@one") is None
    assert await connections.get_authenticated_stdio_generation("Owned") is None
    assert await connections.get_authenticated_stdio_generation("missing") is None


def context():
    return SimpleNamespace(get_state=AsyncMock(return_value=None))


def test_retained_snapshot_releases_on_loop_shutdown(budget):
    reads = SharedToolReads(freshness_s=1, retention_s=1)

    async def run():
        async with reads.session("generation") as read:

            async def fetch():
                return {"data": "owned"}

            await read.fetch(fetch)
        assert budget.retained_bytes > 0

    asyncio.run(run())
    assert budget.retained_bytes == 0


def test_fallback_aggregate_budget_is_strict_across_worker_threads():
    bounded = SharedReadBudget(max_bytes=100, max_entries=10)
    owners = [ResponseOwner() for _ in range(32)]
    barrier = threading.Barrier(32)
    results = []

    def reserve(owner):
        barrier.wait()
        results.append(bounded.reserve(owner, 10))

    threads = [threading.Thread(target=reserve, args=(owner,)) for owner in owners]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join(timeout=watchdog_timeout())
        assert not thread.is_alive()
    assert sum(results) == 10 and bounded.retained_bytes == 100
    for owner in owners:
        owner.release()
    assert bounded.retained_bytes == 0 and not bounded.entries


@pytest.mark.asyncio
async def test_stdio_twenty_batches_share_one_settings_read_and_preserve_dispatch_order(
    monkeypatch, budget
):
    from tests.batch_fixtures import successful_batch

    batch = importlib.import_module("services.tools.batch_execute")
    batch.invalidate_cached_max_commands()
    monkeypatch.setattr(batch.config, "transport_mode", "stdio")
    monkeypatch.setattr(batch.config, "http_remote_hosted", False)
    monkeypatch.setattr(
        batch, "get_unity_instance_from_context", AsyncMock(return_value="Owned@synthetic")
    )
    generation = "authenticated-one"
    monkeypatch.setattr(
        batch, "get_authenticated_stdio_generation", AsyncMock(side_effect=lambda _: generation)
    )
    settings, dispatches = [], []

    async def send(_sender, instance, command, params):
        if command == "get_editor_state":
            settings.append(instance)
            await asyncio.sleep(0.02)
            return {"success": True, "data": {"settings": {"batch_execute_max_commands": 25}}}
        dispatches.append(params)
        return successful_batch(params["commands"])

    monkeypatch.setattr(batch, "send_with_unity_instance", send)
    commands = [{"tool": "read_console", "params": {"count": count}} for count in (1, 2)]
    replies = await asyncio.gather(*(batch.batch_execute(context(), commands) for _ in range(20)))
    assert all(reply["success"] for reply in replies)
    assert len(settings) == 1 and len(dispatches) == 20
    assert all(item["commands"] == commands for item in dispatches)
    generation = "authenticated-replacement"
    await batch.batch_execute(context(), commands)
    assert len(settings) == 2
    batch.invalidate_cached_max_commands()


@pytest.mark.asyncio
async def test_stdio_job_waiters_share_status_but_replacement_and_legacy_stay_private(
    monkeypatch, budget
):
    jobs = importlib.import_module("services.tools.run_tests")
    monkeypatch.setattr(jobs.config, "transport_mode", "stdio")
    monkeypatch.setattr(jobs.config, "http_remote_hosted", False)
    monkeypatch.setattr(
        jobs, "get_unity_instance_from_context", AsyncMock(return_value="Owned@synthetic")
    )
    monkeypatch.setattr(jobs, "_update_job_nudge", AsyncMock())
    generation = "authenticated-one"
    monkeypatch.setattr(
        job_waits, "get_authenticated_stdio_generation", AsyncMock(side_effect=lambda _: generation)
    )
    original_fetch = sharing.SharedRead.fetch
    expected_waiters = {"authenticated-one": 20, "authenticated-replacement": 2}
    flights = {key: [] for key in expected_waiters}
    joined = {key: asyncio.Event() for key in expected_waiters}

    async def observed_fetch(read, factory, *, on_flight=None):
        key = generation

        def observe(flight):
            if on_flight is not None:
                on_flight(flight)
            if key in expected_waiters:
                flights[key].append(flight)
                if len(flights[key]) == expected_waiters[key]:
                    joined[key].set()

        return await original_fetch(read, factory, on_flight=observe)

    async def send(*args, **kwargs):
        if generation in joined:
            await await_signal(
                joined[generation], "all waiters joined the generation's status read"
            )
        return {"success": True, "data": {"job_id": "job", "status": "succeeded"}}

    monkeypatch.setattr(sharing.SharedRead, "fetch", observed_fetch)
    sender = AsyncMock(side_effect=send)
    monkeypatch.setattr(jobs.unity_transport, "send_with_unity_instance", sender)
    wait_timeout = max(1, int(watchdog_timeout()))

    async def wait_for_jobs(count):
        replies = await asyncio.gather(
            *(jobs.get_test_job(context(), "job", wait_timeout=wait_timeout) for _ in range(count))
        )
        for reply in replies:
            assert reply.success, reply
            assert reply.data.status == "succeeded"

    await wait_for_jobs(20)
    assert len(set(flights[generation])) == 1
    assert sender.await_count == 1
    generation = None
    await wait_for_jobs(2)
    assert sender.await_count == 3
    generation = "authenticated-replacement"
    await wait_for_jobs(2)
    assert len(set(flights[generation])) == 1
    assert flights[generation][0] is not flights["authenticated-one"][0]
    assert sender.await_count == 4


@pytest.mark.asyncio
async def test_replacement_discards_old_response_and_shares_current_stdio_job(monkeypatch, budget):
    jobs = importlib.import_module("services.tools.run_tests")
    monkeypatch.setattr(jobs.config, "transport_mode", "stdio")
    monkeypatch.setattr(jobs.config, "http_remote_hosted", False)
    monkeypatch.setattr(
        jobs, "get_unity_instance_from_context", AsyncMock(return_value="Owned@synthetic")
    )
    monkeypatch.setattr(jobs, "_update_job_nudge", AsyncMock())
    generation = "authenticated-old"
    monkeypatch.setattr(
        job_waits, "get_authenticated_stdio_generation", AsyncMock(side_effect=lambda _: generation)
    )
    entered, release = asyncio.Event(), asyncio.Event()
    replacement_entered, release_replacement = asyncio.Event(), asyncio.Event()
    replacement_joined = asyncio.Event()
    replacement_flights = []
    original_fetch = sharing.SharedRead.fetch

    async def observed_fetch(read, factory, *, on_flight=None):
        def observe(flight):
            if on_flight is not None:
                on_flight(flight)
            if generation == "authenticated-replacement":
                replacement_flights.append(flight)
                if len(replacement_flights) == 2:
                    replacement_joined.set()

        return await original_fetch(read, factory, on_flight=observe)

    monkeypatch.setattr(sharing.SharedRead, "fetch", observed_fetch)
    calls = []

    async def send(*_):
        calls.append(generation)
        if generation == "authenticated-old":
            entered.set()
            await release.wait()
            return {"success": True, "data": {"job_id": "job", "status": "succeeded"}}
        replacement_entered.set()
        await release_replacement.wait()
        return {"success": False, "error": "Job not found in replacement"}

    monkeypatch.setattr(jobs.unity_transport, "send_with_unity_instance", send)
    # This checks generation isolation, not the one-second product deadline.
    # Phase watchdogs bound a broken join without coupling old completion to
    # how long replacement response delivery takes on a busy runner.
    wait_timeout = max(1, int(watchdog_timeout()))
    old = asyncio.create_task(jobs.get_test_job(context(), "job", wait_timeout=wait_timeout))
    fresh = None
    try:
        await await_signal(entered, "old-generation status fetch")
        generation = "authenticated-replacement"
        fresh = asyncio.create_task(jobs.get_test_job(context(), "job", wait_timeout=wait_timeout))
        await await_signal(replacement_entered, "independent replacement-generation status fetch")
        assert not old.done() and not fresh.done()
        release.set()
        await await_signal(replacement_joined, "both callers joined the replacement flight")
        assert replacement_flights[0] is replacement_flights[1]
        release_replacement.set()
        old_response = await await_completion(old, "old-generation status completion")
        fresh_response = await await_completion(fresh, "replacement-generation status completion")
        # The late old-generation success cannot become a current observation.
        # Both callers follow the replacement without starting the tests again.
        assert old_response.success is False and "replacement" in old_response.error
        assert fresh_response.success is False and "replacement" in fresh_response.error
    finally:
        release.set()
        release_replacement.set()
        for task in (old, fresh):
            if task is not None and not task.done():
                task.cancel()
        await asyncio.gather(
            *(task for task in (old, fresh) if task is not None), return_exceptions=True
        )
    assert calls == ["authenticated-old", "authenticated-replacement"]


@pytest.mark.asyncio
async def test_stdio_resource_ttl_generation_and_authoritative_bypass(monkeypatch, budget):
    state = importlib.import_module("services.resources.editor_state")
    reads = SharedToolReads(freshness_s=0.03, retention_s=0.03, max_entries=128)
    loop = asyncio.get_running_loop()
    now = loop.time()
    expiry_waits = []

    async def controlled_sleep(delay):
        future = loop.create_future()
        if delay == 0.03:
            expiry_waits.append(future)
        else:
            loop.call_soon(future.set_result, None)
        await future

    async def expire_snapshots():
        tasks = [
            read.expiry_task
            for read in reads._loops.get(loop, {}).values()
            if read.expiry_task is not None
        ]
        # Start each expiry waiter before releasing its explicit timer barrier.
        future = loop.create_future()
        loop.call_soon(future.set_result, None)
        await future
        for waiting in expiry_waits:
            if not waiting.done():
                waiting.set_result(None)
        await asyncio.gather(*tasks)

    # Keep response enrichment independent of the intended cache age; advance
    # the same clock used by freshness and release expiry at its exact boundary.
    monkeypatch.setattr(loop, "time", lambda: now)
    monkeypatch.setattr(asyncio, "sleep", controlled_sleep)
    monkeypatch.setattr(state, "_stdio_state_reads", reads)
    monkeypatch.setattr(state.config, "transport_mode", "stdio")
    monkeypatch.setattr(state.config, "http_remote_hosted", False)
    monkeypatch.setattr(
        state, "get_unity_instance_from_context", AsyncMock(return_value="Owned@synthetic")
    )
    monkeypatch.setattr(state, "_local_project_root", AsyncMock(return_value=None))
    monkeypatch.setattr(
        state.external_changes_scanner, "update_and_get_async", AsyncMock(return_value={})
    )
    generation = "authenticated-one"
    monkeypatch.setattr(
        state, "get_authenticated_stdio_generation", AsyncMock(side_effect=lambda _: generation)
    )

    async def send(*_):
        await asyncio.sleep(0.005)
        return {"success": True, "data": {"sequence": 1}}

    sender = AsyncMock(side_effect=send)
    monkeypatch.setattr(state.unity_transport, "send_with_unity_instance", sender)
    callers = [asyncio.create_task(state.get_editor_state(context())) for _ in range(20)]
    try:
        replies = await asyncio.gather(*callers)
        assert all(reply.success for reply in replies) and sender.await_count == 1
        assert all(reply.data["advice"]["ready_for_tools"] is True for reply in replies)
        assert all(reply.data["staleness"]["is_stale"] is True for reply in replies)
        cached = await state.get_editor_state(context())
        assert cached.data["advice"]["ready_for_tools"] is False
        assert sender.await_count == 1
        await state.get_editor_state_authoritative(context())
        assert sender.await_count == 2
        await state.get_editor_state(context())
        assert sender.await_count == 3
        now += 0.04
        await expire_snapshots()
        await state.get_editor_state(context())
        assert sender.await_count == 4
        generation = "authenticated-replacement"
        await state.get_editor_state(context())
        assert sender.await_count == 5
        now += 0.04
        await expire_snapshots()
    finally:
        for caller in callers:
            caller.cancel()
        await asyncio.gather(*callers, return_exceptions=True)
        for key in tuple(reads._loops.get(loop, {})):
            await reads.invalidate(key)


@pytest.mark.asyncio
@pytest.mark.parametrize("completion", ["complete", "cancel", "timeout", "replacement"])
async def test_job_polling_releases_superseded_copies_and_keeps_final_delivery(
    monkeypatch, budget, completion
):
    jobs = importlib.import_module("services.tools.run_tests")
    monkeypatch.setattr(jobs.config, "transport_mode", "stdio")
    monkeypatch.setattr(jobs.config, "http_remote_hosted", False)
    monkeypatch.setattr(
        jobs, "get_unity_instance_from_context", AsyncMock(return_value="Owned@synthetic")
    )
    monkeypatch.setattr(
        job_waits,
        "get_authenticated_stdio_generation",
        AsyncMock(
            side_effect=lambda _: (
                "authenticated-replacement"
                if completion == "replacement" and polls > 0
                else "authenticated-one"
            )
        ),
    )
    monkeypatch.setattr(jobs, "_update_job_nudge", AsyncMock())
    monkeypatch.setattr(jobs, "_job_status_reads", SharedToolReads(freshness_s=0))
    budget.max_entries = 3
    entered = asyncio.Event()
    polls = 0
    original_sleep = asyncio.sleep
    deadline = None
    fetch = job_waits.ResponsePollLifetime.fetch

    async def controlled_fetch(self, operation, timeout):
        # Expire the waiting consumer only after its second producer has started.
        nonlocal deadline
        async with asyncio.timeout(None) as deadline:
            return await fetch(self, operation, timeout)

    if completion == "timeout":
        monkeypatch.setattr(job_waits.ResponsePollLifetime, "fetch", controlled_fetch)

    async def next_poll(delay):
        await original_sleep(0)

    async def send(*args):
        nonlocal polls
        polls += 1
        if completion in ("cancel", "timeout") and polls == 2:
            if completion == "timeout":
                assert deadline is not None
                deadline.reschedule(asyncio.get_running_loop().time())
            entered.set()
            await asyncio.Event().wait()
        return {
            "success": True,
            "data": {"job_id": "job", "status": "succeeded" if polls == 5 else "running"},
        }

    monkeypatch.setattr(asyncio, "sleep", next_poll)
    monkeypatch.setattr(jobs.unity_transport, "send_with_unity_instance", send)
    owner = ResponseOwner()
    token = response_owner.set(owner)
    caller = asyncio.create_task(jobs.get_test_job(context(), "job", wait_timeout=30))
    try:
        if completion == "cancel":
            await await_signal(entered, "entered")
            caller.cancel()
            with pytest.raises(asyncio.CancelledError):
                await caller
            assert owner.entries == []
            assert budget.retained_bytes == 0
        else:
            reply = await caller
            assert reply.success
            assert reply.data.status == ("running" if completion == "timeout" else "succeeded")
            assert polls == (2 if completion == "timeout" else 5)
            if completion == "timeout":
                assert deadline is not None and deadline.expired()
                assert reply.data.observation["last_known_status"] is True
            assert len(owner.entries) == 1
            assert budget.retained_bytes > 0
    finally:
        caller.cancel()
        await asyncio.gather(caller, return_exceptions=True)
        response_owner.reset(token)
        owner.release()


@pytest.mark.asyncio
async def test_catalog_probe_discards_authenticated_session_after_real_fin(monkeypatch):
    left, right = socket.socketpair()
    connection = connections.UnityConnection(port=1111, auth_token_provider=lambda _: "x" * 64)
    connection.sock = left
    connection.session_generation = "socket-one"
    connection.authenticated_session = SimpleNamespace(session_generation="socket-one")
    pool = connections.UnityConnectionPool()
    instance = "Owned@synthetic"
    pool._known_instances = {instance: SimpleNamespace(id=instance)}
    pool._connections = {instance: connection}
    monkeypatch.setattr(connections, "_unity_connection_pool", pool)
    monkeypatch.setattr(connections.config, "http_remote_hosted", False)
    try:
        assert await connections.get_stdio_catalog_generation(instance) == "socket-one"
        right.close()
        assert await connections.get_stdio_catalog_generation(instance) is None
        assert connection.authenticated_session is None
    finally:
        left.close()
        right.close()


@pytest.mark.asyncio
@pytest.mark.parametrize("change", ["detach", "pool", "retire", "session", "socket", "generation"])
async def test_catalog_fallback_rejects_connection_changes_during_probe(monkeypatch, change):
    connection = connections.UnityConnection(port=1111, auth_token_provider=lambda _: "x" * 64)
    connection.sock = object()
    connection.session_generation = "socket-one"
    connection.authenticated_session = SimpleNamespace(session_generation="socket-one")
    pool = connections.UnityConnectionPool()
    instance = "Owned@synthetic"
    pool._known_instances = {instance: SimpleNamespace(id=instance)}
    pool._connections = {instance: connection}
    monkeypatch.setattr(connections, "_unity_connection_pool", pool)
    monkeypatch.setattr(connections.config, "http_remote_hosted", False)

    async def inconclusive_probe(_instance):
        if change == "detach":
            pool._connections.clear()
        elif change == "pool":
            monkeypatch.setattr(connections, "_unity_connection_pool", None)
        elif change == "retire":
            connection._retired = True
        elif change == "session":
            connection.authenticated_session = None
        elif change == "socket":
            connection.sock = object()
        else:
            connection.session_generation = "socket-two"
        return None

    monkeypatch.setattr(connections, "get_authenticated_stdio_generation", inconclusive_probe)
    assert await connections.get_stdio_catalog_generation(instance) is None

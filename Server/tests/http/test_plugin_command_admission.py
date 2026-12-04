"""Command capacity is enforced before a Unity payload or task is retained."""

from tests.timing import await_completion, await_signal, watchdog_timeout

import asyncio  # noqa: ANYIO_OK -- exercise the hub's asyncio transport contract.
import json
import sys
import time
import threading
from collections.abc import AsyncIterator
from contextlib import contextmanager
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest
import pytest_asyncio
import anyio
import transport.plugin_hub as hub_module
import transport.payload_processing as payload_module
from fastmcp import Client
from starlette.websockets import WebSocketState
import httpx

from core.config import config
from transport.plugin_hub import PluginHub
from transport.plugin_registry import PluginRegistry
from transport.remote_auth_middleware import AUTHENTICATED_LEASE_STATE
from tests.remote_credentials import remote_credentials


@pytest_asyncio.fixture
async def admission_hub(monkeypatch: pytest.MonkeyPatch) -> AsyncIterator[PluginRegistry]:
    monkeypatch.setattr(config, "http_remote_hosted", True)
    for name in ("_connections", "_pending", "_ping_tasks", "_last_pong"):
        monkeypatch.setattr(PluginHub, name, {})
    for name in ("_registry", "_lock", "_loop", "_mcp"):
        monkeypatch.setattr(PluginHub, name, None)
    for name, value in (
        ("MAX_PENDING_COMMANDS", 4),
        ("MAX_PENDING_PER_USER", 2),
        ("MAX_PENDING_PER_SESSION", 1),
        ("MAX_PENDING_PAYLOAD_BYTES", 100_000),
        ("MAX_PENDING_PAYLOAD_BYTES_PER_USER", 50_000),
        ("MAX_PENDING_PAYLOAD_BYTES_PER_SESSION", 25_000),
        ("MAX_COMMAND_PAYLOAD_BYTES", 25_000),
    ):
        # raising=False lets the same regression execute against the scan baseline.
        monkeypatch.setattr(PluginHub, name, value, raising=False)
    registry = PluginRegistry()
    PluginHub.configure(registry)
    users = ("alice", "bob", "a", "b", "c", "d", "e")
    keys = {f"{role}:{user}": user for user in users for role in ("requester", "plugin")}
    async with remote_credentials(keys) as auth:
        registry._test_credentials = auth
        try:
            yield registry
        finally:
            await PluginHub.shutdown()


async def register_socket(
    registry: PluginRegistry, session: str, user: str, *, editor_generation: str | None = None
) -> AsyncMock:
    await registry.register(
        session, session, session, "test", user_id=user, editor_generation=editor_generation
    )
    socket = AsyncMock()

    async def send_text(text):
        await socket.send_json(json.loads(text))

    socket.send_text = send_text
    socket.state = SimpleNamespace(
        user_id=user, plugin_registered=True, plugin_session_id=session, plugin_generation=session
    )
    if config.http_remote_hosted:
        await registry._test_credentials.attach_socket(socket, f"plugin:{user}")
    socket.client_state = WebSocketState.CONNECTED
    socket.application_state = WebSocketState.CONNECTED
    PluginHub._connections[session] = socket
    PluginHub._last_pong[session] = time.monotonic()
    return socket


async def _send_command(session, command, params, *, user="alice"):
    if not config.http_remote_hosted:
        return await PluginHub.send_command(session, command, params)
    return await PluginHub._registry._test_credentials.call(
        f"requester:{user}", PluginHub.send_command, session, command, params
    )


async def start_command(session: str, params: dict | None = None, *, user="alice") -> asyncio.Task:
    task = asyncio.create_task(_send_command(session, "run_tests", params or {}, user=user))
    admitted = False
    try:
        for _ in range(20):
            if task.done():
                raise AssertionError(f"Command exited before pending admission: {task.result()!r}")
            if (
                any(entry["session_id"] == session for entry in PluginHub._pending.values())
                and PluginHub._connections[session].send_json.await_count
            ):
                admitted = True
                return task
            await asyncio.sleep(0)
        assert False, "Command never entered pending transport state"
    finally:
        if not admitted:
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)


@contextmanager
def observe_command_futures():
    loop = asyncio.get_running_loop()
    create_future = loop.create_future
    observed = SimpleNamespace(count=0)

    def counted_create_future():
        if sys._getframe(1).f_code is PluginHub._send_command.__func__.__code__:
            observed.count += 1
        return create_future()

    loop.create_future = counted_create_future
    try:
        yield observed
    finally:
        loop.create_future = create_future


async def reject_without_send(
    session: str, socket: AsyncMock, params: dict, *, user="alice"
) -> dict:
    before_pending = len(PluginHub._pending)
    before_sends = socket.send_json.await_count
    with observe_command_futures() as observed:
        task = asyncio.create_task(_send_command(session, "run_tests", params, user=user))
        try:
            # Authentication and scheduler latency precede admission. Pending-Future and
            # send counts below prove refusal; this separate guard only detects runaway work.
            async with asyncio.timeout(watchdog_timeout()):
                result = await task
            assert result["success"] is False
            assert len(PluginHub._pending) == before_pending
            assert socket.send_json.await_count == before_sends
            assert observed.count == 0, "Rejected command must not allocate its pending Future"
            return result
        finally:
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)


@pytest.mark.asyncio
async def test_verification_releases_only_hub_refused_starts(admission_hub, monkeypatch):
    from models.verification import VerificationProfile
    from services.registry.operation_target import capture_target
    from services.verification.reports import ReportStore
    from services.verification.runner import VerificationRunner
    from services.verification.service import BoundContext, VerificationIO

    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(config, "transport_mode", "http")
    session = "a" * 16
    socket = await register_socket(admission_hub, session, None)
    instance = f"{session}@{session}"
    target = await capture_target(instance)
    io = VerificationIO(BoundContext(None, instance, None), target)
    store = ReportStore()
    owner = target.scope.key

    async def start():
        identity = store.create(owner, {})
        runner = VerificationRunner(io, VerificationProfile(test_mode="EditMode"), {})
        await runner.run_test_job("a" * 64, SimpleNamespace(window_id=None))
        report = runner.report
        store.finish(identity, owner, report, settled=report["native_settled"])
        return report["children"][0]

    monkeypatch.setattr(PluginHub, "MAX_PENDING_COMMANDS", 0)
    for _ in range(store.max_active_per_scope):
        child = await start()
        assert child == {"kind": "tests", "job_id": None, "dispatch": "refused", "settled": True}
    socket.send_json.assert_not_awaited()

    # Identical JSON returned over the wire cannot prove the handler never started.
    async def reply(payload):
        PluginHub._pending[payload["id"]]["future"].set_result(
            json.loads(json.dumps(PluginHub._command_capacity_response()))
        )

    monkeypatch.setattr(PluginHub, "MAX_PENDING_COMMANDS", 1)
    socket.send_json.side_effect = reply
    child = await start()
    assert child == {"kind": "tests", "job_id": None, "dispatch": "unknown", "settled": False}
    socket.send_json.assert_awaited_once()


@pytest_asyncio.fixture
async def held_payload(monkeypatch):
    """Hold a large command after copying, before the production estimator returns."""
    loop = asyncio.get_running_loop()
    loop_thread = threading.get_ident()
    entered, release = asyncio.Event(), threading.Event()
    measure = PluginHub._command_payload_size
    charges = []

    def held(command, params):
        if "values" in params:
            assert threading.get_ident() != loop_thread
            loop.call_soon_threadsafe(entered.set)
            assert release.wait(watchdog_timeout())
        charge = measure(command, params)
        if "values" in params:
            charges.append(charge)
        return charge

    monkeypatch.setattr(PluginHub, "_command_payload_size", staticmethod(held))
    for ceiling in (
        "MAX_PENDING_PAYLOAD_BYTES",
        "MAX_PENDING_PAYLOAD_BYTES_PER_USER",
        "MAX_PENDING_PAYLOAD_BYTES_PER_SESSION",
    ):
        monkeypatch.setattr(PluginHub, ceiling, PluginHub.MAX_COMMAND_RETAINED_BYTES)
    monkeypatch.setattr(PluginHub, "MAX_COMMAND_PAYLOAD_BYTES", 4_000_000)
    yield SimpleNamespace(entered=entered, release=release, charges=charges)
    release.set()


@pytest.mark.asyncio
async def test_sizing_snapshot_allows_another_tenant_to_dispatch(admission_hub, held_payload):
    socket = await register_socket(admission_hub, "a", "alice")
    await register_socket(admission_hub, "b", "bob")
    params = {"values": [1] * 900_000, "nested": [{"action": "original"}]}
    sent = asyncio.Event()

    async def observe_send(payload):
        if payload["type"] == "execute":
            sent.set()

    socket.send_json.side_effect = observe_send
    request = asyncio.create_task(_send_command("a", "run_tests", params))
    try:
        await await_signal(held_payload.entered, "large command sizing", producers=(request,))
        other = await start_command("b", user="bob")
        try:
            assert socket.send_json.await_count == 0
            params["values"].append("x" * 4_000_001)
            params["nested"][0]["action"] = "changed"
            held_payload.release.set()
            await await_signal(sent, "original payload dispatch", producers=(request,))
            actual = socket.send_json.call_args.args[0]["params"]
            assert actual == {"values": [1] * 900_000, "nested": [{"action": "original"}]}
            pending = next(
                entry for entry in PluginHub._pending.values() if entry["session_id"] == "a"
            )
            assert held_payload.charges == [pending["payload_bytes"]]
        finally:
            other.cancel()
            await asyncio.gather(other, return_exceptions=True)
    finally:
        held_payload.release.set()
        request.cancel()
        await asyncio.gather(request, return_exceptions=True)


@pytest.mark.asyncio
@pytest.mark.parametrize("change", ["generation", "byte_capacity", "socket_owner"])
async def test_sizing_rechecks_admission_after_worker(
    admission_hub, held_payload, monkeypatch, change
):
    socket = await register_socket(admission_hub, "a", "alice")
    request = asyncio.create_task(_send_command("a", "run_tests", {"values": [1] * 500}))
    try:
        await await_signal(held_payload.entered, "large command sizing", producers=(request,))
        if change == "generation":
            socket.state.plugin_generation = "replacement"
        elif change == "socket_owner":
            replacement = await admission_hub._test_credentials.lease("plugin:bob")
            setattr(socket.state, AUTHENTICATED_LEASE_STATE, replacement)
        else:
            monkeypatch.setattr(PluginHub, "MAX_PENDING_PAYLOAD_BYTES_PER_SESSION", 1)
        held_payload.release.set()
        result = await asyncio.wait_for(request, watchdog_timeout())
        assert (
            result["data"]["reason"]
            == {
                "generation": "operation_target_changed",
                "byte_capacity": "command_capacity",
                "socket_owner": "auth_required",
            }[change]
        )
        assert socket.send_json.await_count == 0 and not PluginHub._pending
    finally:
        held_payload.release.set()
        request.cancel()
        await asyncio.gather(request, return_exceptions=True)


@pytest.mark.asyncio
@pytest.mark.parametrize("end", ["timeout", "cancel"])
async def test_abandoned_sizing_keeps_worker_capacity_until_exit(
    admission_hub, held_payload, monkeypatch, end
):
    from transport import command_payload

    monkeypatch.setattr(command_payload, "_workers", threading.BoundedSemaphore(1))
    workers = []
    submit = command_payload.submit_owned_executor

    def track_worker(*args):
        future = submit(*args)
        workers.append(future)
        return future

    monkeypatch.setattr(command_payload, "submit_owned_executor", track_worker)
    socket = await register_socket(admission_hub, "a", "alice")
    params = {"values": [1] * 500}
    deadlines = []

    def deadline(when):
        scope = asyncio.timeout_at(when)
        deadlines.append(scope)
        return scope

    local_asyncio = SimpleNamespace(**vars(asyncio))
    local_asyncio.timeout_at = deadline
    monkeypatch.setattr(hub_module, "asyncio", local_asyncio)
    request = asyncio.create_task(_send_command("a", "run_tests", params))
    try:
        await await_signal(held_payload.entered, "large command sizing", producers=(request,))
        if end == "timeout":
            deadlines[0].reschedule(asyncio.get_running_loop().time())
            result = await asyncio.wait_for(request, watchdog_timeout())
            assert result["data"]["reason"] == "command_deadline_exceeded"
        else:
            request.cancel()
            with pytest.raises(asyncio.CancelledError):
                await request
        result = await reject_without_send("a", socket, params)
        assert result["data"]["reason"] == "command_capacity"
        assert socket.send_json.await_count == 0 and not PluginHub._pending
        held_payload.release.set()
        await await_completion(workers[0], "abandoned worker cleanup")

        async def reply(payload):
            PluginHub._pending[payload["id"]]["future"].set_result({"success": True})

        socket.send_json.side_effect = reply
        recovered = await asyncio.wait_for(
            _send_command("a", "run_tests", params), watchdog_timeout()
        )
        assert recovered["success"] and socket.send_json.await_count == 1 and len(workers) == 2
    finally:
        held_payload.release.set()
        request.cancel()
        await asyncio.gather(request, return_exceptions=True)


@pytest.mark.asyncio
async def test_completed_snapshots_keep_their_slots_until_consumed(admission_hub, monkeypatch):
    from transport import command_payload

    socket = await register_socket(admission_hub, "a", "alice")
    monkeypatch.setattr(command_payload, "_workers", threading.BoundedSemaphore(2))
    submit = command_payload.submit_owned_executor
    finished = [asyncio.Event() for _ in range(3)]
    release = asyncio.Event()
    submissions = []

    def hold_delivery(loop, executor, run):
        worker = submit(loop, executor, run)
        index = len(submissions)

        async def deliver():
            value = await worker
            if index < len(finished):
                finished[index].set()
            await release.wait()
            return value

        pending = asyncio.create_task(deliver())
        submissions.append(pending)
        return pending

    async def reply(payload):
        PluginHub._pending[payload["id"]]["future"].set_result({"success": True})

    socket.send_json.side_effect = reply
    monkeypatch.setattr(command_payload, "submit_owned_executor", hold_delivery)
    params = {"values": [1] * 300}
    monkeypatch.setattr(PluginHub, "MAX_PENDING_PER_SESSION", 2)
    for ceiling in (
        "MAX_PENDING_PAYLOAD_BYTES",
        "MAX_PENDING_PAYLOAD_BYTES_PER_USER",
        "MAX_PENDING_PAYLOAD_BYTES_PER_SESSION",
    ):
        monkeypatch.setattr(PluginHub, ceiling, 250_000)
    requests = [asyncio.create_task(_send_command("a", "run_tests", params)) for _ in range(2)]
    try:
        for event in finished[:2]:
            await await_signal(
                event, "worker completion before result delivery", producers=requests
            )
        refused = await reject_without_send("a", socket, params)
        assert refused["data"]["reason"] == "command_capacity" and len(submissions) == 2
        requests[0].cancel()
        await asyncio.gather(requests[0], return_exceptions=True)
        requests.append(asyncio.create_task(_send_command("a", "run_tests", params)))
        await await_signal(finished[2], "replacement after abandonment", producers=requests[1:])
        release.set()
        for request in requests[1:]:
            assert (await await_completion(request, "snapshot dispatch"))["success"]
        assert socket.send_json.await_count == 2
    finally:
        release.set()
        for request in requests:
            request.cancel()
        await asyncio.gather(*requests, *submissions, return_exceptions=True)


@pytest.mark.asyncio
async def test_future_observer_counts_an_actually_admitted_command(admission_hub):
    socket = await register_socket(admission_hub, "a", "alice")
    with observe_command_futures() as observed:
        task = await start_command("a")
        try:
            assert len(PluginHub._pending) == socket.send_json.await_count == 1
            assert observed.count == 1, "Positive control must observe the real pending owner"
        finally:
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)
    assert PluginHub._pending == {}


@pytest.mark.asyncio
async def test_session_admission_rejects_before_building_payload(admission_hub, monkeypatch):
    socket = await register_socket(admission_hub, "a", "alice")
    first = await start_command("a", {"timeout_seconds": 3600})
    original_uuid = hub_module.uuid.uuid4
    original_message = payload_module.ExecuteCommandMessage
    try:
        await asyncio.sleep(0)

        def unexpected_work(*args, **kwargs):
            raise AssertionError("Rejected command allocated an ID or execute model")

        monkeypatch.setattr(hub_module.uuid, "uuid4", unexpected_work)
        monkeypatch.setattr(payload_module, "ExecuteCommandMessage", unexpected_work)

        # A saturated request must not even traverse its parameters.
        class Untouchable(dict):
            def items(self):
                raise AssertionError("Rejected payload was traversed")

        result = await reject_without_send("a", socket, Untouchable())
        assert result["hint"] == "retry"
        assert result["data"]["reason"] == "command_capacity"
    finally:
        monkeypatch.setattr(hub_module.uuid, "uuid4", original_uuid)
        monkeypatch.setattr(payload_module, "ExecuteCommandMessage", original_message)
        first.cancel()
        await asyncio.gather(first, return_exceptions=True)
    assert PluginHub._pending == {}

    recovered = await start_command("a")
    recovered.cancel()
    await asyncio.gather(recovered, return_exceptions=True)
    assert PluginHub._pending == {}


@pytest.mark.asyncio
async def test_user_capacity_spans_sessions_and_preserves_other_tenant(admission_hub):
    sockets = {
        sid: await register_socket(admission_hub, sid, user)
        for sid, user in (
            ("a1", "alice"),
            ("a2", "alice"),
            ("a3", "alice"),
            ("b1", "bob"),
        )
    }
    tasks = [await start_command("a1"), await start_command("a2")]
    try:
        result = await reject_without_send("a3", sockets["a3"], {"user_id": "bob"})
        assert result["data"]["reason"] == "command_capacity"
        tasks.append(await start_command("b1", user="bob"))
        assert len(PluginHub._pending) == 3
    finally:
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)
    assert PluginHub._pending == {}


@pytest.mark.asyncio
async def test_global_capacity_bounds_distinct_tenants(admission_hub):
    sockets = {
        sid: await register_socket(admission_hub, sid, sid) for sid in ("a", "b", "c", "d", "e")
    }
    tasks = [await start_command(sid, user=sid) for sid in ("a", "b", "c", "d")]
    try:
        await reject_without_send("e", sockets["e"], {}, user="e")
        assert len(PluginHub._pending) == 4
    finally:
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)


@pytest.mark.asyncio
@pytest.mark.parametrize("payload", [{"script": "x" * 30_000}, {"items": [None] * 70_000}])
async def test_oversized_payload_never_enters_pending(admission_hub, payload):
    socket = await register_socket(admission_hub, "a", "alice")
    result = await reject_without_send("a", socket, payload)
    assert result["data"]["reason"] == "command_payload_limit"
    assert result["hint"] is None


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "ceiling",
    [
        "MAX_PENDING_PAYLOAD_BYTES_PER_SESSION",
        "MAX_PENDING_PAYLOAD_BYTES_PER_USER",
        "MAX_PENDING_PAYLOAD_BYTES",
    ],
)
async def test_each_retained_payload_budget_rejects_before_send(
    admission_hub, monkeypatch, ceiling
):
    monkeypatch.setattr(PluginHub, "MAX_PENDING_PER_SESSION", 5)
    monkeypatch.setattr(PluginHub, "MAX_PENDING_PER_USER", 5)
    monkeypatch.setattr(PluginHub, "MAX_PENDING_COMMANDS", 10)
    socket_a = await register_socket(admission_hub, "a", "alice")
    socket_a2 = await register_socket(admission_hub, "a2", "alice")
    socket_b = await register_socket(admission_hub, "b", "bob")
    first = await start_command("a", {"script": "x" * 100})
    try:
        size = next(iter(PluginHub._pending.values())).get("payload_bytes", 0)
        assert size > 0, "Retained payload must have a recorded admission charge"
        monkeypatch.setattr(PluginHub, ceiling, size)
        if ceiling == "MAX_PENDING_PAYLOAD_BYTES":
            await reject_without_send("b", socket_b, {}, user="bob")
        elif ceiling == "MAX_PENDING_PAYLOAD_BYTES_PER_USER":
            await reject_without_send("a2", socket_a2, {})
            other = await start_command("b", user="bob")
            other.cancel()
            await asyncio.gather(other, return_exceptions=True)
        else:
            await reject_without_send("a", socket_a, {})
    finally:
        first.cancel()
        await asyncio.gather(first, return_exceptions=True)


@pytest.mark.asyncio
@pytest.mark.parametrize("cleanup", ["result", "timeout", "disconnect", "evict", "shutdown"])
async def test_all_completion_paths_release_admission(admission_hub, monkeypatch, cleanup):
    socket = await register_socket(admission_hub, "a", "alice")
    hub = PluginHub({"type": "websocket"}, AsyncMock(), AsyncMock())
    monkeypatch.setattr(PluginHub, "COMMAND_TIMEOUT", 30)
    deadlines = []
    if cleanup == "timeout":

        def capture_deadline(when):
            scope = asyncio.timeout_at(when)
            deadlines.append(scope)
            return scope

        # Keep the real timeout/cancellation path, but expire it only after dispatch.
        # A tiny wall-clock deadline can expire during authorization on a loaded CI host.
        local_asyncio = SimpleNamespace(**vars(asyncio))
        local_asyncio.timeout_at = capture_deadline
        monkeypatch.setattr(hub_module, "asyncio", local_asyncio)
    task = await start_command("a")
    try:
        if cleanup == "timeout":
            assert len(deadlines) == 1
            deadlines[0].reschedule(asyncio.get_running_loop().time())
        elif cleanup == "result":
            await hub.on_receive(
                socket,
                {
                    "type": "command_result",
                    "id": next(iter(PluginHub._pending)),
                    "result": {"success": True},
                },
            )
        elif cleanup == "disconnect":
            await hub.on_disconnect(socket, 1001)
        elif cleanup == "evict":
            await PluginHub._evict_connection("a", "test-stale")
        elif cleanup == "shutdown":
            await PluginHub.shutdown()
        result = await asyncio.wait_for(task, watchdog_timeout())
        assert result["success"] is (cleanup == "result")
        if cleanup != "result":
            assert result["data"]["reason"] == "outcome_unknown"
    finally:
        task.cancel()
        await asyncio.gather(task, return_exceptions=True)
    assert PluginHub._pending == {}

    if cleanup == "shutdown":
        PluginHub.configure(admission_hub)
    if cleanup in {"disconnect", "evict", "shutdown"}:
        socket = await register_socket(admission_hub, "a", "alice")
    recovered = await start_command("a")
    recovered.cancel()
    await asyncio.gather(recovered, return_exceptions=True)
    assert PluginHub._pending == {}


@pytest.mark.asyncio
async def test_level_cancellation_releases_pending_before_cleanup_await(admission_hub):
    socket = await register_socket(admission_hub, "a", "alice")
    started = anyio.Event()

    async def blocked_send(payload):
        started.set()
        await anyio.sleep_forever()

    socket.send_json.side_effect = blocked_send
    async with anyio.create_task_group() as group:
        group.start_soon(_send_command, "a", "run_tests", {})
        await started.wait()
        assert len(PluginHub._pending) == 1
        group.cancel_scope.cancel()
    assert PluginHub._pending == {}, "Level cancellation must release retained command capacity"


@pytest.mark.asyncio
async def test_send_failure_releases_quota_for_the_next_command(admission_hub):
    socket = await register_socket(admission_hub, "a", "alice")
    socket.send_json.side_effect = RuntimeError("controlled socket failure")
    result = await _send_command("a", "run_tests", {})
    assert result["data"]["reason"] == "outcome_unknown"
    assert "controlled socket failure" in result["error"]
    assert PluginHub._pending == {}
    socket.send_json.side_effect = None
    recovered = await start_command("a")
    recovered.cancel()
    await asyncio.gather(recovered, return_exceptions=True)
    assert PluginHub._pending == {}


@pytest.mark.asyncio
async def test_readiness_probe_propagates_capacity_without_retry_wait(admission_hub, monkeypatch):
    monkeypatch.setattr(PluginHub, "MAX_CONTROL_PER_SESSION", 0)
    socket = await register_socket(admission_hub, "a", "alice")
    first = await start_command("a")
    try:
        before = socket.send_json.await_count
        result = await asyncio.wait_for(
            admission_hub._test_credentials.call(
                "requester:alice",
                PluginHub.send_command_for_instance,
                "a",
                "get_editor_state",
                {},
                user_id="alice",
            ),
            watchdog_timeout(),
        )
        assert result["data"]["reason"] == "command_capacity"
        assert socket.send_json.await_count == before
        assert len(PluginHub._pending) == 1
    finally:
        first.cancel()
        await asyncio.gather(first, return_exceptions=True)
    assert PluginHub._pending == {}


@pytest.mark.asyncio
async def test_replacement_session_releases_old_user_payload_quota(admission_hub, monkeypatch):
    editor_generation = "a" * 32
    await register_socket(admission_hub, "a", "alice", editor_generation=editor_generation)
    old = await start_command("a")
    charge = next(iter(PluginHub._pending.values())).get("payload_bytes", 0)
    monkeypatch.setattr(PluginHub, "MAX_PENDING_PAYLOAD_BYTES_PER_USER", charge or 25_000)
    replacement = AsyncMock()
    replacement.state = SimpleNamespace(user_id="alice", plugin_registered=False)
    await admission_hub._test_credentials.attach_socket(replacement, "plugin:alice")
    replacement.client_state = replacement.application_state = WebSocketState.CONNECTED
    hub = PluginHub({"type": "websocket"}, AsyncMock(), AsyncMock())
    try:
        await hub.on_receive(
            replacement,
            {"type": "register", "project_hash": "a", "resume_generation": editor_generation},
        )
        assert (await asyncio.wait_for(old, watchdog_timeout()))[
            "hint"
        ] == "inspect_state_before_retry"
        assert PluginHub._pending == {}
        new_session = await admission_hub.get_session_id_by_hash("a", user_id="alice")
        assert new_session != "a"
        recovered = await start_command(new_session)
        recovered.cancel()
        await asyncio.gather(recovered, return_exceptions=True)
        assert PluginHub._pending == {}
    finally:
        old.cancel()
        await asyncio.gather(old, return_exceptions=True)


@pytest.mark.asyncio
@pytest.mark.parametrize("structure", ["cycle", "depth", "non_json", "node_count"])
async def test_invalid_or_complex_payload_is_bounded(admission_hub, monkeypatch, structure):
    socket = await register_socket(admission_hub, "a", "alice")
    if structure == "cycle":
        payload = {}
        payload["self"] = payload
    elif structure == "depth":
        payload = {}
        for _ in range(70):
            payload = {"inner": payload}
    elif structure == "non_json":
        payload = {"value": set()}
    else:
        monkeypatch.setattr(PluginHub, "MAX_COMMAND_PAYLOAD_NODES", 8, raising=False)
        payload = {"values": [None] * 10}
    result = await reject_without_send("a", socket, payload)
    assert result["data"]["reason"] == "command_payload_limit"


@pytest.mark.asyncio
@pytest.mark.parametrize("text", ["ascii", '\x00\\"', "\U0001f600\uac00"])
@pytest.mark.parametrize("budget", ["wire", "retained"])
async def test_payload_boundary_charges_unicode_and_json_escapes(
    admission_hub, monkeypatch, text, budget
):
    socket = await register_socket(admission_hub, "a", "alice")
    params = {"script": text * 10}
    estimator = getattr(PluginHub, "_command_payload_size", None)
    assert estimator is not None, "Command payload requires bounded size admission"
    ceiling = "MAX_COMMAND_PAYLOAD_BYTES" if budget == "wire" else "MAX_COMMAND_RETAINED_BYTES"
    size = (
        len(json.dumps({"type": "run_tests", "params": params}, ensure_ascii=False).encode("utf-8"))
        if budget == "wire"
        else estimator("run_tests", params)
    )
    monkeypatch.setattr(PluginHub, ceiling, size - 1)
    await reject_without_send("a", socket, params)
    monkeypatch.setattr(PluginHub, ceiling, size)
    accepted = await start_command("a", params)
    accepted.cancel()
    await asyncio.gather(accepted, return_exceptions=True)
    assert PluginHub._pending == {}


@pytest.mark.asyncio
async def test_normal_long_command_keeps_requested_deadline(admission_hub):
    socket = await register_socket(admission_hub, "a", "alice")
    hub = PluginHub({"type": "websocket"}, AsyncMock(), AsyncMock())
    task = await start_command("a", {"timeout_seconds": 900})
    try:
        for _ in range(20):
            if socket.send_json.await_count:
                break
            await asyncio.sleep(0)
        assert socket.send_json.call_args.args[0]["timeout"] == 900
        assert not task.done()
        await hub.on_receive(
            socket,
            {
                "type": "command_result",
                "id": next(iter(PluginHub._pending)),
                "result": {"success": True},
            },
        )
        assert (await task)["success"] is True
    finally:
        task.cancel()
        await asyncio.gather(task, return_exceptions=True)
    assert PluginHub._pending == {}


@pytest.mark.asyncio
async def test_registered_tool_reports_capacity_through_public_sdk(admission_hub, monkeypatch):
    # Full production registration/decorators/routing; only the Unity socket is inert.
    from main import create_mcp_server

    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(config, "transport_mode", "http")
    # SDK scheduling is outside the admission latency contract. The pending/send
    # assertions prove refusal and recovery; this timeout only bounds a deadlock.
    sdk_watchdog_seconds = 10
    mcp = create_mcp_server(False)
    mcp.enable(names={"run_tests"}, components={"tool"})
    async with Client(mcp) as client:
        PluginHub.configure(admission_hub, mcp=mcp)
        socket = await register_socket(admission_hub, "a", None)
        hub = PluginHub({"type": "websocket"}, AsyncMock(), AsyncMock())
        await hub.on_receive(
            socket,
            {
                "type": "register_tools",
                "tools": [{"name": "run_tests", "description": "owned tool control"}],
            },
        )
        first = await start_command("a")
        try:
            before = socket.send_json.await_count
            response = await asyncio.wait_for(
                client.call_tool(
                    "run_tests", {"clear_stuck": True, "unity_instance": "a"}, raise_on_error=False
                ),
                sdk_watchdog_seconds,
            )
            assert response.is_error is True
            result = json.loads(response.content[0].text)
            assert result["success"] is False
            assert result["data"]["reason"] == "command_capacity"
            assert socket.send_json.await_count == before
            assert len(PluginHub._pending) == 1
        finally:
            first.cancel()
            await asyncio.gather(first, return_exceptions=True)
        assert PluginHub._pending == {}

        async def complete(payload):
            if payload.get("type") == "execute":
                await hub.on_receive(
                    socket,
                    {"type": "command_result", "id": payload["id"], "result": {"success": True}},
                )

        socket.send_json.side_effect = complete
        response = await asyncio.wait_for(
            client.call_tool("run_tests", {"clear_stuck": True, "unity_instance": "a"}),
            sdk_watchdog_seconds,
        )
        assert json.loads(response.content[0].text)["success"] is True
        assert PluginHub._pending == {}


@pytest.mark.asyncio
async def test_real_asgi_plugin_endpoint_enforces_capacity(admission_hub, monkeypatch):
    monkeypatch.setattr(config, "http_remote_hosted", False)
    incoming = asyncio.Queue()
    outgoing = asyncio.Queue()
    scope = {"type": "websocket", "path": "/hub/plugin", "headers": [], "client": ("127.0.0.1", 1)}
    incoming.put_nowait({"type": "websocket.connect"})

    async def dispatch():
        await PluginHub(scope, incoming.get, outgoing.put)

    endpoint = asyncio.create_task(dispatch())
    command = None
    try:
        assert (await asyncio.wait_for(outgoing.get(), watchdog_timeout()))[
            "type"
        ] == "websocket.accept"
        assert json.loads((await outgoing.get())["text"])["type"] == "welcome"
        await incoming.put(
            {
                "type": "websocket.receive",
                "text": json.dumps({"type": "register", "project_hash": "owned"}),
            }
        )
        session_id = json.loads(
            (await asyncio.wait_for(outgoing.get(), watchdog_timeout()))["text"]
        )["session_id"]
        command = asyncio.create_task(PluginHub.send_command(session_id, "run_tests", {}))
        execution = json.loads((await asyncio.wait_for(outgoing.get(), watchdog_timeout()))["text"])
        assert execution["type"] == "execute"
        result = await asyncio.wait_for(
            PluginHub.send_command(session_id, "run_tests", {}), watchdog_timeout()
        )
        assert result["data"]["reason"] == "command_capacity"
        assert outgoing.empty(), "Rejected command must not reach the ASGI WebSocket send"
        await incoming.put(
            {
                "type": "websocket.receive",
                "text": json.dumps(
                    {"type": "command_result", "id": execution["id"], "result": {"success": True}}
                ),
            }
        )
        assert (await asyncio.wait_for(command, watchdog_timeout()))["success"] is True
        assert PluginHub._pending == {}
    finally:
        if command is not None:
            command.cancel()
            await asyncio.gather(command, return_exceptions=True)
        await incoming.put({"type": "websocket.disconnect", "code": 1001})
        await asyncio.wait_for(endpoint, watchdog_timeout())
    assert PluginHub._pending == {}
    assert PluginHub._connections == {}


@pytest.mark.asyncio
@pytest.mark.parametrize("bound", [False, True], ids=["negotiate", "already-bound"])
async def test_real_http_command_route_refuses_native_start_at_capacity(
    admission_hub, monkeypatch, bound
):
    from main import create_mcp_server

    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(config, "local_auth_token", "owned-admission-control")
    app = create_mcp_server(False).http_app()
    socket = await register_socket(admission_hub, "a", None)
    first = await start_command("a")
    try:
        before = socket.send_json.await_count
        hub = PluginHub({"type": "websocket"}, AsyncMock(), AsyncMock())

        async def reply_to_probe(frame):
            assert frame["name"] == "get_compile_job"
            assert frame["params"]["observe_source"] is False
            await hub.on_receive(
                socket,
                {
                    "type": "command_result",
                    "id": frame["id"],
                    "result": {"success": True, "data": {}},
                },
            )

        socket.send_json.side_effect = reply_to_probe
        params = (
            {"mode": {"name": "EditMode", "job_id": "b" * 32, "job_session": "fixture"}}
            if bound
            else {}
        )
        async with httpx.AsyncClient(
            transport=httpx.ASGITransport(app=app), base_url="http://owned.invalid"
        ) as client:
            response = await asyncio.wait_for(
                client.post(
                    "/api/command",
                    headers={"X-Unity-MCP-Token": "owned-admission-control"},
                    json={"type": "run_tests", "unity_instance": "a", "params": params},
                ),
                watchdog_timeout(),
            )
        assert response.status_code == 200
        result = response.json()
        assert result["success"] is False and result["hint"] == "retry"
        assert result["data"] == {"reason": "command_capacity", "retry_after_ms": 250}
        sent = [call.args[0]["name"] for call in socket.send_json.await_args_list[before:]]
        assert sent == ([] if bound else ["get_compile_job"])
        assert len(PluginHub._pending) == 1 and not first.done()
    finally:
        first.cancel()
        await asyncio.gather(first, return_exceptions=True)
    assert PluginHub._pending == {}

"""Response CPU workers retain ownership until actual completion."""

from tests.timing import await_signal, watchdog_timeout

import asyncio
import threading

import anyio
import pytest

from models.response_limits import ResponseOwner, response_owner
from services.tools.shared_tool_reads import SharedToolReads


def test_worker_probe_counts_aggregate_text_below_per_string_threshold():
    from services.tools.response_work import needs_response_worker

    assert not needs_response_worker({"first": "x" * 20000, "second": "y" * 20000})
    assert needs_response_worker({str(index): "x" * 60000 for index in range(100)})


@pytest.mark.asyncio
@pytest.mark.parametrize("admitted", [False, True])
async def test_final_sizing_precedes_owned_worker_cloning(monkeypatch, admitted):
    import services.tools.shared_tool_reads as module

    # The primitive graph is large, but deterministic thread identity is the
    # regression oracle; throughput and GIL gaps are measured separately.
    value = {"rows": [{"label": "x" * 1024} for _ in range(300)]}
    loop_thread = threading.get_ident()
    original_size, original_copy = module.response_size, module.deepcopy
    seen = []

    def checked_size(*args, **kwargs):
        seen.append("size")
        assert threading.get_ident() == loop_thread
        return original_size(*args, **kwargs)

    def checked_copy(*args, **kwargs):
        seen.append("copy")
        assert threading.get_ident() != loop_thread
        return original_copy(*args, **kwargs)

    monkeypatch.setattr(module, "response_size", checked_size)
    monkeypatch.setattr(module, "deepcopy", checked_copy)

    async def factory():
        if admitted:
            assert module.shared_read_budget.reserve(response_owner.get(), original_size(value))
        return value

    async with SharedToolReads().session("worker") as shared:
        result = await shared.fetch(factory)
    assert result == value and result is not value
    assert seen == ["size", "copy"]


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["asyncio", "anyio"])
async def test_cancelled_clone_holds_its_bytes_until_worker_exit(monkeypatch, mode):
    import services.tools.shared_tool_reads as module

    value = {"rows": [{"label": "x" * 1024} for _ in range(300)]}
    entered, release = threading.Event(), threading.Event()
    original = module.deepcopy
    owner = ResponseOwner()
    baseline = module.shared_read_budget.retained_bytes

    def copy_work(*args):
        entered.set()
        assert release.wait(watchdog_timeout()), "test must release its owned worker"
        return original(*args)

    monkeypatch.setattr(module, "deepcopy", copy_work)
    scopes = []

    async def factory():
        return value

    async def consume():
        with anyio.CancelScope() as scope:
            scopes.append(scope)
            token = response_owner.set(owner)
            try:
                async with SharedToolReads().session("cancel-worker") as shared:
                    await shared.fetch(factory)
            finally:
                response_owner.reset(token)
                owner.release()

    task = asyncio.create_task(consume())
    try:
        assert await asyncio.to_thread(entered.wait, watchdog_timeout())
        charged = module.shared_read_budget.retained_bytes
        assert charged > baseline
        if mode == "asyncio":
            task.cancel()
        else:
            scopes[0].cancel()
        for _ in range(10):
            await asyncio.sleep(0)
        assert not task.done()
        assert module.shared_read_budget.retained_bytes == charged
    finally:
        release.set()
        await asyncio.gather(task, return_exceptions=True)
    assert owner.entries == []
    assert module.shared_read_budget.retained_bytes == baseline


@pytest.mark.asyncio
async def test_workers_are_bounded_and_queued_cancellation_does_not_submit():
    from services.tools.response_work import response_work

    gate = threading.Event()
    guard = threading.Lock()
    started = []

    def operation(number):
        with guard:
            started.append(number)
        assert gate.wait(watchdog_timeout())
        return number

    tasks = [
        asyncio.create_task(response_work(lambda n=n: operation(n), large=True)) for n in range(6)
    ]
    try:
        async with asyncio.timeout(watchdog_timeout()):
            while len(started) < 2:
                await asyncio.sleep(0.001)
        for _ in range(10):
            await asyncio.sleep(0)
        assert started == [0, 1]
        tasks[-1].cancel()
        with pytest.raises(asyncio.CancelledError):
            await tasks[-1]
        assert started == [0, 1]
        gate.set()
        assert await asyncio.gather(*tasks[:-1]) == list(range(5))
    finally:
        gate.set()
        await asyncio.gather(*tasks, return_exceptions=True)
    assert sorted(started) == list(range(5))


@pytest.mark.asyncio
async def test_copy_plan_fallback_does_not_call_metaclass_equality():
    from tests.test_response_limits_encoding import CustomList
    from models.response_limits import ResponseCopyPlan, response_size

    value = CustomList([1, 2])
    plan = ResponseCopyPlan()
    assert response_size(value, copy_plan=plan) is not None
    assert not plan.shareable and plan.detached_bytes is None


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["response", "discovery"])
async def test_cancellation_aborts_an_unstarted_executor_operation(monkeypatch, route):
    from transport.legacy import unity_connection as discovery
    from services.execution_receipt_context import execution_owner

    pins = []

    class Owner:
        expires_at = float("inf")

        def acquire_worker(self):
            class Pin:
                def close(self):
                    pins.remove(self)

            result = Pin()
            pins.append(result)
            return result

    from concurrent.futures import ThreadPoolExecutor
    import gc
    import weakref
    from services.tools import response_work as module

    executor = ThreadPoolExecutor(max_workers=1)
    gate, entered = threading.Event(), threading.Event()
    loop = asyncio.get_running_loop()

    def occupy():
        entered.set()
        assert gate.wait(watchdog_timeout())

    blocker = loop.run_in_executor(executor, occupy)
    assert await asyncio.to_thread(entered.wait, watchdog_timeout())
    original = module.submit_owned_executor
    submitted = asyncio.Event()

    def submit(owner_loop, _executor, operation, *args):
        result = original(owner_loop, executor, operation, *args)
        submitted.set()
        return result

    monkeypatch.setattr(module, "submit_owned_executor", submit)
    monkeypatch.setattr(discovery, "submit_owned_executor", submit)

    class Payload:
        pass

    from contextvars import ContextVar

    marker = ContextVar("request_payload")
    retained = []
    invoked = []

    async def submit_response():
        payload = Payload()
        context_payload = Payload()
        retained.extend((weakref.ref(payload), weakref.ref(context_payload)))
        marker.set(context_payload)
        execution_owner.set(Owner())
        if route == "response":
            await module.response_work(lambda item=payload: invoked.append(item), large=True)
        else:
            await discovery.run_discovery(lambda: None)

    task = None
    try:
        for _ in range(16):
            submitted.clear()
            task = asyncio.create_task(submit_response())
            await await_signal(submitted, "response work submitted", producers=(task,))
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)
            assert task.cancelled()
            task = None  # A task itself owns its context until it is collected.
        await asyncio.sleep(0)
        gc.collect()
        assert all(ref() is None for ref in retained)
        assert len(pins) == 16
        assert not invoked
    finally:
        gate.set()
        await blocker
        if task is not None:
            await asyncio.gather(task, return_exceptions=True)
        executor.shutdown(wait=True)
        await asyncio.sleep(0)
        await asyncio.sleep(0)
        assert not pins


@pytest.mark.asyncio
async def test_rest_sizing_and_encoding_leave_loop_without_losing_headers(monkeypatch):
    from transport import http_routes

    owner = threading.get_ident()
    payload = {"success": True, "data": ["data" * 2048] * 32}
    original = http_routes.bound_response

    def check(value, **kwargs):
        assert threading.get_ident() != owner
        return original(value, **kwargs)

    monkeypatch.setattr(http_routes, "bound_response", check)
    header = "X-Unity-MCP-Accepting-Instance"
    result = await http_routes._command_response(payload, {header: "Editor"})
    assert result.status_code == 200 and result.headers[header] == "Editor"
    assert b"datadata" in result.body


@pytest.mark.asyncio
async def test_http_custom_response_adapter_runs_off_loop(monkeypatch):
    from transport import unity_transport
    from models import unity_response

    monkeypatch.setattr(unity_transport.config, "http_remote_hosted", False)
    monkeypatch.setattr(unity_transport, "_is_http_transport", lambda: True)
    owner = threading.get_ident()
    observed = []
    original = unity_response.bound_response

    def record(*args, **kwargs):
        observed.append(threading.get_ident())
        return original(*args, **kwargs)

    data = [{"row": i} for i in range(10_000)]

    async def receive(*_args, **_kwargs):
        return {"success": True, "data": data}

    monkeypatch.setattr(unity_transport.PluginHub, "send_command_for_instance", receive)
    monkeypatch.setattr(unity_response, "bound_response", record)
    await unity_transport.send_with_unity_instance(
        None, "Editor@project", "custom", {}, _response_adapter=unity_response.extract_unity_result
    )
    assert observed and owner not in observed

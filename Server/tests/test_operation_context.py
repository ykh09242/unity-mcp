"""Cancellation preserves actual workers without delegating request context."""

import asyncio  # noqa: ANYIO_OK -- exercise production loop/executor ownership.
from contextvars import ContextVar
import inspect
import threading

import pytest

from services.execution_receipt_context import owned_to_thread
from services.registry.operation_context import (
    active_operation,
    current_operation,
    operation_task,
)
from services.registry.operation_scheduler import (
    OperationAdmission,
    OperationScheduler,
    OperationScope,
    OperationScopeChanged,
)
from tests.timing import await_signal, watchdog_timeout


def request():
    return OperationAdmission(OperationScope("local", "one", "g1"), "exclusive", lambda: True)


@pytest.mark.asyncio
async def test_cancelled_executor_await_keeps_fence_until_actual_worker_returns():
    scheduler = OperationScheduler()
    loop = asyncio.get_running_loop()
    started = asyncio.Event()
    release = threading.Event()
    request_material = ContextVar("owned_test_request_material", default=None)
    seen = []

    def work():
        seen.append((active_operation() is not None, request_material.get()))
        loop.call_soon_threadsafe(started.set)
        assert release.wait(watchdog_timeout())

    async with scheduler.session(request()) as owner:
        token = current_operation.set(owner)
        secret_token = request_material.set("request-only")
        try:
            worker = asyncio.create_task(owned_to_thread(work))
            await await_signal(started, "executor started")
            worker.cancel()
            await asyncio.gather(worker, return_exceptions=True)
        finally:
            request_material.reset(secret_token)
            current_operation.reset(token)
    assert scheduler.snapshot()["active"] == 1
    assert seen == [(True, None)]
    release.set()
    # An admitted successor observes the actual completion callback, not a sleep.
    async with scheduler.session(request()):
        assert scheduler.snapshot()["active"] == 1
    assert scheduler.snapshot()["instances"] == 0


@pytest.mark.asyncio
async def test_closed_invocation_rejects_and_closes_unsubmitted_coroutine():
    # Given an inherited invocation that has already released its admission.
    scheduler = OperationScheduler()
    started = False

    async def child():
        nonlocal started
        started = True

    async with scheduler.session(request()) as owner:
        pass
    token = current_operation.set(owner)
    coroutine = child()
    try:
        # When submission is refused before a worker can claim ownership.
        with pytest.raises(OperationScopeChanged):
            operation_task(coroutine)

        # Then the unsubmitted coroutine is closed and no work or lease remains.
        assert inspect.getcoroutinestate(coroutine) == inspect.CORO_CLOSED
        assert not started
        assert scheduler.snapshot() == {
            "instances": 0,
            "active": 0,
            "waiting": 0,
            "retained_bytes": 0,
        }
    finally:
        coroutine.close()
        current_operation.reset(token)


@pytest.mark.asyncio
async def test_only_explicit_actual_task_pin_can_outlive_closed_invocation_context():
    scheduler = OperationScheduler()
    release = asyncio.Event()

    async def child():
        await release.wait()
        return active_operation()

    async with scheduler.session(request()) as owner:
        token = current_operation.set(owner)
        try:
            actual_worker = operation_task(child())
            inherited_only = asyncio.create_task(child())
        finally:
            current_operation.reset(token)
    assert scheduler.snapshot()["active"] == 1
    release.set()
    assert await actual_worker is owner
    with pytest.raises(OperationScopeChanged):
        await inherited_only
    async with scheduler.session(request()):
        pass
    assert scheduler.snapshot()["instances"] == 0


@pytest.mark.asyncio
@pytest.mark.skipif(not hasattr(asyncio, "eager_task_factory"), reason="needs eager tasks")
async def test_eagerly_finished_operation_task_releases_ownership_before_its_awaiter_resumes():
    scheduler = OperationScheduler()
    loop = asyncio.get_running_loop()
    previous = loop.get_task_factory()
    loop.set_task_factory(asyncio.eager_task_factory)

    async def finished_without_suspending():
        return "done"

    try:
        async with scheduler.session(request()) as owner:
            token = current_operation.set(owner)
            try:
                task = operation_task(finished_without_suspending())
            finally:
                current_operation.reset(token)
            assert task.done()
            assert await task == "done"
        # Awaiting a finished task does not yield, so nothing may wait for a callback.
        assert scheduler.snapshot()["active"] == 0
    finally:
        loop.set_task_factory(previous)


@pytest.mark.parametrize("done", [False, True])
def test_owned_future_closes_every_pin_when_one_close_fails(done):
    from services.execution_receipt_context import own_future

    closed = []

    class Pin:
        def __init__(self, name, fails=False):
            self.name, self.fails = name, fails

        def close(self):
            closed.append(self.name)
            if self.fails:
                raise RuntimeError("close failed")

    loop = asyncio.new_event_loop()
    try:
        future = loop.create_future()
        if done:
            future.set_result(None)
            with pytest.raises(RuntimeError):
                own_future(future, Pin("a", fails=True), None, Pin("b"))
        else:
            own_future(future, Pin("a", fails=True), None, Pin("b"))
            future.set_result(None)
            loop.run_until_complete(asyncio.sleep(0))
    finally:
        loop.close()
    assert closed == ["a", "b"]

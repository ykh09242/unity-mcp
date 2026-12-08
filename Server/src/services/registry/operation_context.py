"""Opaque operation ownership delegated only to actual submitted work."""

import asyncio  # noqa: ANYIO_OK -- existing transport task ownership.
from collections.abc import Coroutine
from contextvars import Context, ContextVar, copy_context
from functools import wraps
from typing import TypeVar
from weakref import WeakKeyDictionary

from services.execution_receipt_context import own_future
from services.registry.operation_scheduler import (
    OperationLease,
    OperationScheduler,
    OperationScopeChanged,
    _WorkerPin,
)

T = TypeVar("T")
current_operation: ContextVar[OperationLease | None] = ContextVar("unity_operation", default=None)
_delegated: ContextVar[_WorkerPin | None] = ContextVar("unity_operation_worker", default=None)
_schedulers: WeakKeyDictionary[asyncio.AbstractEventLoop, OperationScheduler] = WeakKeyDictionary()


def after_operation(invoke, deferrals):
    """Run the receipt's observation after its mutation releases public admission."""

    @wraps(invoke)
    async def completed(*args, **kwargs):
        pending = []
        token = deferrals.set(pending)
        try:
            response = await invoke(*args, **kwargs)
        finally:
            deferrals.reset(token)
        if len(pending) == 1:
            original, observe = pending[0]
            # An outer refusal cannot confirm the original mutation.
            if (
                isinstance(response, dict)
                and response.get("success") == original.get("success")
                and response.get("data") is original.get("data")
            ):
                return await observe(response=response)
        return response

    return completed


def scheduler() -> OperationScheduler:
    loop = asyncio.get_running_loop()
    value = _schedulers.get(loop)
    if value is None:
        value = OperationScheduler()
        _schedulers[loop] = value
    return value


def active_operation() -> OperationLease | None:
    owner = current_operation.get()
    if owner is not None and owner.closed:
        delegated = _delegated.get()
        if delegated is None or delegated._owner is not owner:
            raise OperationScopeChanged()
    return owner


def capture_operation_worker(context: Context) -> _WorkerPin | None:
    """Carry only opaque admitted ownership into an actual executor/task."""
    owner = active_operation()
    if owner is None:
        return None
    pin = owner._pin()
    context.run(current_operation.set, owner)
    context.run(_delegated.set, pin)
    return pin


def operation_task(coroutine: Coroutine[None, None, T]) -> asyncio.Task[T]:
    context = copy_context()
    pin = None
    try:
        pin = capture_operation_worker(context)
        task = asyncio.create_task(coroutine, context=context)
    except BaseException:
        if pin is not None:
            pin.close()
        coroutine.close()
        raise
    own_future(task, pin)
    return task

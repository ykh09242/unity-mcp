"""Opaque invocation ownership at native and actual blocking-worker boundaries."""

from __future__ import annotations

import asyncio
from collections.abc import Callable
from contextvars import Context, ContextVar
from typing import TYPE_CHECKING, Protocol, TypeVar

from services.execution_receipt_identity import JsonValue

if TYPE_CHECKING:
    from transport.command_resume import CommandResumeInvocation

T = TypeVar("T")


class Worker(Protocol):
    def close(self) -> None: ...


class ExecutionOwner(Protocol):
    expires_at: float

    def prefab_checkpoint(self, operation_id: str) -> str: ...

    def addressables_snapshot_owner(self) -> str: ...

    def acquire_worker(self) -> Worker: ...

    def native(
        self,
        name: str,
        params: dict[str, JsonValue],
        *,
        custom: bool,
        kind: str,
        attempt_id: str,
        session_id: str | None,
        generation: str | int | None,
        project_hash: str | None,
        resume: CommandResumeInvocation | None = None,
    ) -> None: ...

    def observe(
        self,
        *,
        kind: str,
        attempt_id: str,
        session_id: str | None,
        generation: str | int | None,
        dispatched: bool,
        observed: bool,
        cause: str,
    ) -> None: ...

    async def native_async(self, name: str, params: dict[str, JsonValue], **values) -> None: ...

    async def observe_async(self, **values) -> None: ...

    def dispatch_started(self, **values) -> None: ...

    def mark_unknown(self) -> None: ...


execution_owner: ContextVar[ExecutionOwner | None] = ContextVar(
    "unity_execution_receipt_owner", default=None
)


def submit_owned_executor(loop, executor, function: Callable[..., T], *args) -> asyncio.Future[T]:
    """Acquire before submission; callers shield the future through actual completion.

    The existing callers already shield executor futures. Restore only the opaque
    receipt handle in a fresh worker Context. Opted-out execution retains its
    existing executor behavior.
    """
    from services.registry.operation_context import capture_operation_worker, current_operation
    from transport.command_resume import public_stdio_selection, queued_origin
    from transport.command_budget import status_observation
    from transport.native_arbitration import pending_dispatch

    owner = execution_owner.get()
    origin = queued_origin.get()
    selection = public_stdio_selection.get()
    observation = status_observation.get()
    dispatch = pending_dispatch.get()
    if (
        owner is None
        and current_operation.get() is None
        and origin is None
        and (selection is None or selection.project is None)
        and observation is None
        and dispatch is None
    ):
        # asyncio also captures context for the future bridge. A cancelled queue
        # item must not pin the original request via its completion callbacks.
        return Context().run(loop.run_in_executor, executor, function, *args)
    # Existing executor callers had no request Context. Restore only the opaque
    # ownership handle; never copy HTTP request/header or SDK session material.
    context = Context()
    if dispatch is not None:
        context.run(pending_dispatch.set, dispatch)
    if observation is not None:
        context.run(status_observation.set, observation)
    if origin is not None:
        context.run(queued_origin.set, origin)
    if selection is not None and selection.project is not None:
        context.run(public_stdio_selection.set, selection)
    operation_pin = capture_operation_worker(context)
    pin = None
    try:
        pin = owner.acquire_worker() if owner is not None else None
        if owner is not None:
            context.run(execution_owner.set, owner)
        future = Context().run(loop.run_in_executor, executor, context.run, function, *args)
    except BaseException:
        if pin is not None:
            pin.close()
        if operation_pin is not None:
            operation_pin.close()
        raise
    own_future(future, pin, operation_pin)
    return future


async def owned_to_thread(function: Callable[..., T], /, *args, **kwargs) -> T:
    """Preserve to_thread context and retain ownership after waiter cancellation."""
    from services.registry.operation_context import current_operation

    if execution_owner.get() is None and current_operation.get() is None:
        return await asyncio.to_thread(function, *args, **kwargs)
    future = submit_owned_executor(
        asyncio.get_running_loop(), None, lambda: function(*args, **kwargs)
    )
    return await asyncio.shield(future)


def own_future(future: asyncio.Future, *pins: Worker | None) -> None:
    """Hold pins until the future settles, released before any awaiter resumes.

    A worker can finish before run_in_executor chains its result, and an eager
    task can finish inside create_task. Such a future is already done, and an
    await on it does not yield, so a callback added now would release the pins
    only after the awaiter has returned.
    """
    pin, *rest = pins or (None,)
    try:
        if pin is not None:
            if future.done():
                pin.close()
            else:
                Context().run(future.add_done_callback, lambda _: pin.close())
    finally:
        # One failed close must not leave the other pins held.
        if rest:
            own_future(future, *rest)


def observe_native_result(result: dict) -> None:
    """Keep CORE-01 uncertainty even when a public wrapper discards its error body."""
    owner = execution_owner.get()
    if owner is not None and isinstance(result, dict):
        data = result.get("data")
        if isinstance(data, dict) and (
            data.get("reason") == "outcome_unknown"
            or (data.get("reason") == "response_payload_limit" and data.get("outcome") == "unknown")
        ):
            owner.mark_unknown()

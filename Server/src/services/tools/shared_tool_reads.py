"""Bounded read sharing owned by active tool callers and their event loop."""

from __future__ import annotations

import asyncio
from collections.abc import AsyncIterator, Callable, Coroutine, Hashable
from contextlib import asynccontextmanager, nullcontext
from copy import deepcopy
from dataclasses import dataclass
from functools import partial
from typing import Generic, TypeVar
from weakref import WeakKeyDictionary, WeakValueDictionary, finalize

from services.execution_receipt_context import execution_owner, own_future
from core.config import config
from services.credential_lease import current_credential_lease, require_credential_lease

from models.response_limits import ResponseCopyPlan, ResponseOwner, response_owner, response_size
from services.tools.response_work import needs_response_worker, response_work
from services.tools.shared_read_budget import shared_read_budget
from services.tools.shared_read_accounting import SharedReadAccounting
from services.tools.immutable_json import prepare_json_copy

T = TypeVar("T")


@dataclass(frozen=True, slots=True)
class _CompletedRead(Generic[T]):
    copy_value: Callable[[], T]
    in_worker: bool
    received_at: float


class SharedReadCapacityError(RuntimeError):
    """A detached response copy could not reserve its retained-byte budget."""

    def __init__(self) -> None:
        super().__init__("result_capacity")


def _release_snapshot(accounting: SharedReadAccounting, copies: list[ResponseOwner]) -> None:
    accounting.release()
    for copy_owner in copies:
        copy_owner.release()
    copies.clear()


class _ReadFlight(Generic[T]):
    """Own one snapshot until its cache reference and active fetches are gone."""

    def __init__(
        self,
        factory: Callable[[], Coroutine[None, None, T]],
        copy_preparer: Callable[[T], Callable[[], T] | None] | None,
    ) -> None:
        self.owner = ResponseOwner()
        self.accounting = SharedReadAccounting(self.owner)
        self.detached_copies: list[ResponseOwner] = []
        # A closed loop cannot run its expiry task. GC still releases aggregate
        # accounting without retaining that loop through the registry.
        self._cleanup = finalize(self, _release_snapshot, self.accounting, self.detached_copies)
        self.references = 1
        from services.registry.operation_context import operation_task

        self.task = operation_task(self._fetch(factory, copy_preparer))

    async def _fetch(
        self,
        factory: Callable[[], Coroutine[None, None, T]],
        copy_preparer: Callable[[T], Callable[[], T] | None] | None,
    ) -> _CompletedRead[T]:
        token = response_owner.set(self.owner)
        received = False
        try:
            lease = (
                await require_credential_lease()
                if (config.http_remote_hosted and config.transport_mode.lower() == "http")
                else None
            )
            async with lease.own(reuse_request=True) if lease is not None else nullcontext():
                value = await factory()
                if lease is not None:
                    await lease.check()
                large = needs_response_worker(value)
                supported_copier = copy_preparer is None or copy_preparer is prepare_json_copy
                plan = ResponseCopyPlan() if supported_copier else None
                # The factory may transform an admitted transport response. Size
                # the final graph without yielding before any worker can retain it.
                charge = response_size(value, copy_plan=plan)
                if charge is None:
                    raise SharedReadCapacityError()
                if not self.owner.entries:
                    # HTTP retains its transport admission; unowned transports
                    # acquire the same aggregate budget before copying.
                    if not shared_read_budget.reserve(self.owner, charge):
                        raise SharedReadCapacityError()
                if plan is not None:
                    self.accounting.enable_plan(plan, charge)
                in_worker = large and plan is not None and plan.shareable
                copy_value: Callable[[], T] = partial(deepcopy, value)
                # One cache reference plus sixteen waiting readers is the measured
                # break-even range. Single/sparse reads keep their existing path.
                if copy_preparer is not None and self.references >= 17:
                    temporary = self.owner.reserve_copy()
                    if temporary is not None:
                        try:
                            prepared = await response_work(
                                partial(copy_preparer, value), large=in_worker
                            )
                            if prepared is not None:
                                copy_value = prepared
                            del value
                        finally:
                            temporary.release()
                received = True
                return _CompletedRead(copy_value, in_worker, asyncio.get_running_loop().time())
        finally:
            response_owner.reset(token)
            # Completed flights may remain cached. Do not retain the owning
            # receipt's argument graph in this finished task's Context.
            execution_owner.set(None)
            if not received:
                self.owner.release()

    def release(self) -> None:
        self.references -= 1
        if self.references == 0:
            self._cleanup()


class SharedRead(Generic[T]):
    """Own one fetch and count the callers that may still need it."""

    def __init__(
        self,
        freshness_s: float,
        copy_preparer: Callable[[T], Callable[[], T] | None] | None = None,
    ) -> None:
        self.callers = 0
        self._freshness_s = freshness_s
        self._copy_preparer = copy_preparer
        self._flight: _ReadFlight[T] | None = None
        self.expiry_task: asyncio.Task[None] | None = None

    async def fetch(
        self,
        factory: Callable[[], Coroutine[None, None, T]],
        *,
        on_flight: Callable[[asyncio.Task], None] | None = None,
    ) -> T:
        """Share a fresh read and optionally observe the actual owning task."""
        lease = (
            await require_credential_lease()
            if (config.http_remote_hosted and config.transport_mode.lower() == "http")
            else None
        )
        receipt = execution_owner.get()
        receipt_pin = receipt.acquire_worker() if receipt is not None else None
        flight = self._flight
        if flight is not None and flight.task.done() and not flight.task.cancelled():
            if (
                flight.task.exception() is not None
                or asyncio.get_running_loop().time() - flight.task.result().received_at
                >= self._freshness_s
            ):
                flight.release()
                flight = None
        if flight is None or flight.task.cancelled():
            if flight is not None:
                flight.release()
            try:
                flight = _ReadFlight(factory, self._copy_preparer)
            except BaseException:
                if receipt_pin is not None:
                    receipt_pin.close()
                raise
            self._flight = flight
            flight.task.add_done_callback(self._finish_fetch)
        if receipt_pin is not None:
            # Joining keeps this receipt charged through actual flight exit;
            # creator-native provenance is not attributed to the joining receipt.
            own_future(flight.task, receipt_pin)
        flight.references += 1
        try:
            if on_flight is not None:
                on_flight(flight.task)
            completed = await asyncio.shield(flight.task)
            if lease is not None:
                await lease.check()
            consumer = response_owner.get()
            copy_owner = flight.owner.reserve_copy()
            if copy_owner is None:
                raise SharedReadCapacityError()
            transferred = False
            try:
                value = await response_work(completed.copy_value, large=completed.in_worker)
                if consumer is None:
                    # Direct internal callers have no MCP delivery owner; their
                    # active shared-read lifetime owns the detached allocation.
                    flight.detached_copies.append(copy_owner)
                    transferred = True
                else:
                    transferred = consumer.adopt(copy_owner)
                    if not transferred:
                        raise SharedReadCapacityError()
                if lease is not None:
                    await lease.check()
                return value
            finally:
                if not transferred:
                    copy_owner.release()
        finally:
            flight.release()

    def _finish_fetch(self, task: asyncio.Task[_CompletedRead[T]]) -> None:
        failed = task.cancelled() or task.exception() is not None
        if (
            failed
            and self.callers == 0
            and self._flight is not None
            and self._flight.task is task
            and self.expiry_task is not None
        ):
            # Reuse the owned expiry cleanup when an idle in-flight read fails later.
            self.expiry_task.cancel()

    async def close(self) -> None:
        """Cancel and drain an orphaned fetch when its final caller leaves."""
        if self._flight is not None:
            flight = self._flight
            self._flight = None
            if not flight.task.done():
                flight.task.cancel()
            try:
                await asyncio.gather(flight.task, return_exceptions=True)
            finally:
                flight.release()


class SharedToolReads(Generic[T]):
    """Share reads only within active sessions; never retain finished jobs."""

    def __init__(
        self,
        *,
        freshness_s: float = 0.0,
        max_entries: int = 128,
        retention_s: float = 0.0,
        copy_preparer: Callable[[T], Callable[[], T] | None] | None = None,
    ) -> None:
        self._freshness_s = freshness_s
        self._copy_preparer = copy_preparer
        self._max_entries = max_entries
        self._retention_s = retention_s
        # Weak values avoid retaining a closed loop through a cached task.
        # Active callers and an owned expiry task hold each live read strongly.
        self._loops: WeakKeyDictionary[
            asyncio.AbstractEventLoop, WeakValueDictionary[Hashable, SharedRead[T]]
        ] = WeakKeyDictionary()

    async def _expire(
        self, entries: WeakValueDictionary, key: Hashable, read: SharedRead[T]
    ) -> None:
        try:
            await asyncio.sleep(self._retention_s)
        except asyncio.CancelledError:
            # Shutdown/invalidation must release a parked snapshot. A new lease
            # increments callers before canceling expiry and retains that source.
            if read.callers:
                return
        finally:
            if read.expiry_task is asyncio.current_task():
                read.expiry_task = None
        if read.callers == 0:
            if entries.get(key) is read:
                del entries[key]
            await read.close()

    async def invalidate(self, key: Hashable | None) -> None:
        """Detach a cached identity; active readers finish without republishing it."""
        lease = (
            current_credential_lease()
            if (config.http_remote_hosted and config.transport_mode.lower() == "http")
            else None
        )
        if lease is not None and key is not None:
            key = (lease.service, lease.generation, key)
        entries = self._loops.get(asyncio.get_running_loop())
        read = entries.pop(key, None) if entries is not None else None
        if read is not None and read.callers == 0:
            if read.expiry_task is not None:
                read.expiry_task.cancel()
                await asyncio.gather(read.expiry_task, return_exceptions=True)
            await read.close()

    @asynccontextmanager
    async def session(self, key: Hashable | None) -> AsyncIterator[SharedRead[T]]:
        """Lease loop-local state, or use an untracked read at the capacity limit."""
        if config.http_remote_hosted and config.transport_mode.lower() == "http":
            lease = await require_credential_lease()
            if key is not None:
                key = (lease.service, lease.generation, key)
        loop = asyncio.get_running_loop()
        entries = self._loops.get(loop)
        if entries is None:
            entries = WeakValueDictionary()
            self._loops[loop] = entries
        read = entries.get(key) if key is not None else None
        if read is None:
            read = SharedRead[T](self._freshness_s, self._copy_preparer)
            if key is not None and len(entries) < self._max_entries:
                entries[key] = read
        read.callers += 1
        try:
            if read.expiry_task is not None:
                read.expiry_task.cancel()
                await asyncio.gather(read.expiry_task, return_exceptions=True)
            yield read
        finally:
            read.callers -= 1
            if read.callers == 0:
                flight = read._flight
                failed = (
                    flight is not None
                    and flight.task.done()
                    and (flight.task.cancelled() or flight.task.exception() is not None)
                )
                # Failed flights cannot be reused; their tracebacks may retain rejected data.
                if (
                    not failed
                    and key is not None
                    and entries.get(key) is read
                    and self._retention_s > 0
                ):
                    receipt_token = execution_owner.set(None)
                    try:
                        read.expiry_task = asyncio.create_task(self._expire(entries, key, read))
                    finally:
                        execution_owner.reset(receipt_token)
                else:
                    if key is not None and entries.get(key) is read:
                        del entries[key]
                    await read.close()

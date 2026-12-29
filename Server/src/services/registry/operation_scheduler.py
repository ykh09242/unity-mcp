"""Bounded loop-local reader/writer admission for one coordinating server.

The native Editor remains the cross-process execution authority. These leases
cover a public invocation and its actual workers, not the lifetime of native jobs.
"""

from __future__ import annotations

import asyncio  # noqa: ANYIO_OK -- preserve the server's existing event-loop contract.
from collections import deque
from collections.abc import AsyncIterator, Callable
from contextlib import asynccontextmanager
from dataclasses import dataclass, field
import logging
import threading
from typing import Literal, TypedDict

from core.config import config
from services.control_capacity import (
    CONTROL_BYTES,
    CONTROL_BYTES_PER_INSTANCE,
    CONTROL_BYTES_PER_PRINCIPAL,
    CONTROL_PARTICIPANTS,
    CONTROL_PER_INSTANCE,
    CONTROL_PER_PRINCIPAL,
)

OperationMode = Literal["control", "shared_read", "exclusive"]
_LOGGER = logging.getLogger("mcp-for-unity-server")


class OperationScopeChanged(RuntimeError):
    def __init__(self) -> None:
        super().__init__("operation_target_changed")


class OperationCapacityError(RuntimeError):
    def __init__(self) -> None:
        super().__init__("operation_capacity")


@dataclass(frozen=True, slots=True)
class OperationScope:
    principal: str
    instance: str
    generation: str
    local_root_digest: str | None = field(default=None, repr=False)

    @property
    def key(self) -> tuple[str, str]:
        # Generations fence a queued selection; they must not split the lock.
        return self.principal, self.instance

    def permits_rebind(self, candidate: OperationScope) -> bool:
        """Keep the original local root when known, without splitting the scheduler queue."""
        return self.key == candidate.key and (
            self.local_root_digest is None or self.local_root_digest == candidate.local_root_digest
        )


@dataclass(frozen=True, slots=True)
class OperationAdmission:
    scope: OperationScope
    mode: OperationMode
    is_current: Callable[[], bool] = field(repr=False, compare=False)
    expires_at: float | None = None
    retained_bytes: int = 0
    observational_continuation: bool = False
    control_reserve: bool = False
    stdio_project: tuple[str, str] | None = field(default=None, repr=False)


class SchedulerSnapshot(TypedDict):
    instances: int
    active: int
    waiting: int
    retained_bytes: int


class _WorkerPin:
    def __init__(self, owner: OperationLease) -> None:
        self._owner: OperationLease | None = owner
        self._lock = threading.Lock()

    def close(self) -> None:
        with self._lock:
            owner, self._owner = self._owner, None
        if owner is not None:
            try:
                loop = asyncio.get_running_loop()
            except RuntimeError:
                loop = None
            if loop is owner._loop:
                owner._unpin()
            else:
                owner._loop.call_soon_threadsafe(owner._unpin)


class OperationLease:
    """Mutable invocation ownership retained until its real workers settle."""

    def __init__(
        self,
        scheduler: OperationScheduler,
        request: OperationAdmission,
        reserve: object | None = None,
    ) -> None:
        self._scheduler = scheduler
        self._loop = asyncio.get_running_loop()
        self._request = request
        self._reserve = reserve
        self._references = 1
        self._reference_lock = threading.Lock()
        self.closed = False
        self.queue_ms: float | None = None

    @property
    def request(self) -> OperationAdmission:
        return self._request

    @request.setter
    def request(self, request: OperationAdmission) -> None:
        self._scheduler._replace_request(self, request)

    def acquire_worker(self) -> _WorkerPin:
        with self._reference_lock:
            if self.closed:
                raise OperationScopeChanged()
            self._references += 1
        return _WorkerPin(self)

    def _pin(self) -> _WorkerPin:
        with self._reference_lock:
            self._references += 1
        return _WorkerPin(self)

    def close(self) -> None:
        with self._reference_lock:
            was_closed = self.closed
            self.closed = True
        if not was_closed:
            self._unpin()

    def _unpin(self) -> None:
        with self._reference_lock:
            self._references -= 1
            settled = self._references == 0
        if settled:
            self._scheduler._release(self)


@dataclass(slots=True)
class _Ticket:
    """Mutable future and request while a caller waits for admission."""

    request: OperationAdmission
    future: asyncio.Future[OperationLease]
    reserve: object | None = None
    queued_at: float | None = None


@dataclass(slots=True)
class _Instance:
    """Active ownership and FIFO waiters for one principal/instance scope."""

    active: set[OperationLease] = field(default_factory=set)
    waiting: deque[_Ticket] = field(default_factory=deque)


class OperationScheduler:
    """Writer-fair shared reads, independent instances and audited controls."""

    def __init__(
        self,
        *,
        max_participants: int = 1024,
        max_instances: int = 256,
        max_retained_bytes: int = 1024 * 1024 * 1024,
        max_retained_bytes_per_principal: int = 512 * 1024 * 1024,
        max_per_instance: int = 256,
        max_control_participants: int = CONTROL_PARTICIPANTS,
        max_control_per_principal: int = CONTROL_PER_PRINCIPAL,
        max_control_per_instance: int = CONTROL_PER_INSTANCE,
        max_control_bytes: int = CONTROL_BYTES,
        max_control_bytes_per_principal: int = CONTROL_BYTES_PER_PRINCIPAL,
        max_control_bytes_per_instance: int = CONTROL_BYTES_PER_INSTANCE,
    ) -> None:
        self._states: dict[tuple[str, str], _Instance] = {}
        self._participants = 0
        self._retained_bytes = 0
        self._principal_bytes: dict[str, int] = {}
        self._max_participants = max_participants
        self._max_instances = max_instances
        self._max_retained_bytes = max_retained_bytes
        self._max_retained_bytes_per_principal = max_retained_bytes_per_principal
        self._max_per_instance = max_per_instance
        # At most max_control_participants records; ownership follows the actual
        # worker pins even after its public invocation has been cancelled.
        self._controls: dict[object, OperationAdmission] = {}
        self._control_limits = (
            max_control_participants,
            max_control_per_principal,
            max_control_per_instance,
            max_control_bytes,
            max_control_bytes_per_principal,
            max_control_bytes_per_instance,
        )

    def snapshot(self) -> SchedulerSnapshot:
        return {
            "instances": len(self._states),
            "active": sum(len(state.active) for state in self._states.values()),
            "waiting": sum(len(state.waiting) for state in self._states.values()),
            "retained_bytes": self._retained_bytes,
        }

    def _control_usage(self, request: OperationAdmission) -> tuple[int, int, int, int, int, int]:
        records = tuple(self._controls.values())
        principal = tuple(r for r in records if r.scope.principal == request.scope.principal)
        instance = tuple(r for r in records if r.scope.key == request.scope.key)
        return (
            len(records),
            len(principal),
            len(instance),
            sum(r.retained_bytes for r in records),
            sum(r.retained_bytes for r in principal),
            sum(r.retained_bytes for r in instance),
        )

    def _check_control_capacity(
        self, request: OperationAdmission, delta: int, *, new: bool
    ) -> None:
        usage = self._control_usage(request)
        increments = (int(new),) * 3 + (delta,) * 3
        if any(
            value + extra > limit
            for value, extra, limit in zip(usage, increments, self._control_limits)
        ):
            raise OperationCapacityError()

    def _check_capacity(self, request: OperationAdmission) -> bool:
        state = self._states.get(request.scope.key)
        if (
            request.mode not in {"control", "shared_read", "exclusive"}
            or request.retained_bytes < 0
        ):
            raise OperationCapacityError()
        controls = self._control_usage(request)
        ordinary_states = sum(
            any(owner._reserve is None for owner in item.active)
            or any(ticket.reserve is None for ticket in item.waiting)
            for item in self._states.values()
        )
        ordinary_here = (
            len(state.active) + len(state.waiting) - controls[2] if state is not None else 0
        )
        try:
            if (
                ordinary_here >= self._max_per_instance
                or self._participants - controls[0] >= self._max_participants
                or not ordinary_here
                and ordinary_states >= self._max_instances
            ):
                raise OperationCapacityError()
            self._check_retained_capacity(request.scope.principal, request.retained_bytes)
            return False
        except OperationCapacityError:
            if request.mode != "control" or request.control_reserve is not True:
                raise
            self._check_control_capacity(request, request.retained_bytes, new=True)
            return True

    def _check_retained_capacity(self, principal: str, delta: int) -> None:
        # OperationScope's local sentinel represents the single local authority.
        # Other principals share the hosted budget across all their instances.
        principal_limit = (
            self._max_retained_bytes
            if principal == "local"
            else self._max_retained_bytes_per_principal
        )
        if (
            self._retained_bytes - sum(r.retained_bytes for r in self._controls.values()) + delta
            > self._max_retained_bytes
            or self._principal_bytes.get(principal, 0)
            - sum(
                r.retained_bytes for r in self._controls.values() if r.scope.principal == principal
            )
            + delta
            > principal_limit
        ):
            raise OperationCapacityError()

    def _charge(self, principal: str, delta: int) -> None:
        self._retained_bytes += delta
        remaining = self._principal_bytes.get(principal, 0) + delta
        if remaining:
            self._principal_bytes[principal] = remaining
        else:
            self._principal_bytes.pop(principal, None)

    def _replace_request(self, owner: OperationLease, request: OperationAdmission) -> None:
        if (
            owner.closed
            or not owner.request.scope.permits_rebind(request.scope)
            or request.mode != owner.request.mode
            or request.control_reserve != owner.request.control_reserve
        ):
            raise OperationScopeChanged()
        if request.retained_bytes < 0:
            raise OperationCapacityError()
        delta = request.retained_bytes - owner.request.retained_bytes
        if owner._reserve is None:
            self._check_retained_capacity(request.scope.principal, delta)
        else:
            self._check_control_capacity(request, delta, new=False)
            self._controls[owner._reserve] = request
        self._charge(request.scope.principal, delta)
        owner._request = request

    def _grant(self, state: _Instance, ticket: _Ticket) -> None:
        request = ticket.request
        if (
            request.expires_at is not None
            and request.expires_at <= asyncio.get_running_loop().time()
        ):
            ticket.future.set_exception(TimeoutError("Operation deadline expired before admission"))
            self._forget(request, ticket.reserve)
            return
        try:
            current = request.is_current()
        except Exception:
            current = False
        if not current:
            ticket.future.set_exception(OperationScopeChanged())
            self._forget(request, ticket.reserve)
            return
        owner = OperationLease(self, request, ticket.reserve)
        if ticket.queued_at is not None:
            owner.queue_ms = (asyncio.get_running_loop().time() - ticket.queued_at) * 1000
        state.active.add(owner)
        ticket.future.set_result(owner)
        _LOGGER.debug(
            "Unity operation admitted mode=%s active=%d waiting=%d",
            request.mode,
            len(state.active),
            len(state.waiting),
        )

    def _wake(self, key: tuple[str, str], state: _Instance) -> None:
        while state.waiting:
            exclusive = any(owner.request.mode == "exclusive" for owner in state.active)
            readers = any(owner.request.mode == "shared_read" for owner in state.active)
            ticket = state.waiting[0]
            if exclusive or readers and ticket.request.mode == "exclusive":
                break
            state.waiting.popleft()
            self._grant(state, ticket)
            if ticket.request.mode == "exclusive" and not ticket.future.exception():
                break
        self._prune(key, state)

    def _forget(self, request: OperationAdmission, reserve: object | None = None) -> None:
        if reserve is not None:
            self._controls.pop(reserve)
        self._participants -= 1
        self._charge(request.scope.principal, -request.retained_bytes)

    def _prune(self, key: tuple[str, str], state: _Instance) -> None:
        if not state.active and not state.waiting and self._states.get(key) is state:
            del self._states[key]

    def _release(self, owner: OperationLease) -> None:
        key = owner.request.scope.key
        state = self._states[key]
        state.active.remove(owner)
        self._forget(owner.request, owner._reserve)
        self._wake(key, state)

    async def _acquire(self, request: OperationAdmission) -> OperationLease:
        loop = asyncio.get_running_loop()
        if request.expires_at is not None and request.expires_at <= loop.time():
            raise TimeoutError("Operation deadline expired before admission")
        if not request.is_current():
            raise OperationScopeChanged()
        reserve = object() if self._check_capacity(request) else None
        key = request.scope.key
        state = self._states.setdefault(key, _Instance())
        ticket = _Ticket(
            request,
            loop.create_future(),
            reserve,
            loop.time() if config.phase_diagnostics else None,
        )
        if reserve is not None:
            self._controls[reserve] = request
        self._participants += 1
        self._charge(request.scope.principal, request.retained_bytes)
        if request.mode == "control":
            self._grant(state, ticket)
            self._prune(key, state)
        else:
            state.waiting.append(ticket)
            self._wake(key, state)
            if not ticket.future.done():
                _LOGGER.debug(
                    "Unity operation queued mode=%s reason=predecessor active=%d waiting=%d",
                    request.mode,
                    len(state.active),
                    len(state.waiting),
                )
        try:
            async with asyncio.timeout_at(request.expires_at):
                return await asyncio.shield(ticket.future)
        except BaseException:
            if ticket.future.done():
                if not ticket.future.cancelled() and ticket.future.exception() is None:
                    ticket.future.result().close()
            else:
                state.waiting.remove(ticket)
                ticket.future.cancel()
                self._forget(request, reserve)
                self._wake(key, state)
            raise

    @asynccontextmanager
    async def session(self, request: OperationAdmission) -> AsyncIterator[OperationLease]:
        owner = await self._acquire(request)
        try:
            yield owner
        finally:
            owner.close()

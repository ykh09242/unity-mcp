"""Validate transport-owned admission separately from handler-controlled payloads."""

from __future__ import annotations

import asyncio
from contextvars import ContextVar
from threading import Event, Lock
from dataclasses import dataclass
import re
import time
from typing import TYPE_CHECKING, Final
from uuid import uuid4

from services.operation_permissions import JsonValue

if TYPE_CHECKING:
    from transport.command_resume import CommandResumeInvocation

CAPABILITY: Final = "native_arbitration_v1"
_TRANSIENT: Final = frozenset(
    {"operation_busy", "editor_compiling", "editor_importing", "native_job_active"}
)
_IDENTITY: Final = re.compile(r"[0-9a-f]{32}\Z")


class NativeArbitrationProtocolError(RuntimeError):
    def __init__(self) -> None:
        super().__init__("invalid_native_arbitration_response")


@dataclass(frozen=True, slots=True)
class NativeArbitrationRequest:
    request_nonce: str
    instance_generation: str

    @classmethod
    def create(cls, generation: str) -> NativeArbitrationRequest:
        return cls(uuid4().hex, generation)

    def to_wire(self) -> dict[str, JsonValue]:
        return {
            "version": 1,
            "request_nonce": self.request_nonce,
            "instance_generation": self.instance_generation,
        }


@dataclass(frozen=True, slots=True)
class NativeReply:
    payload: dict[str, JsonValue]
    not_started: bool = False
    retryable: bool = False
    reason: str | None = None

    def proves_fresh_queue_refusal(self, resume: CommandResumeInvocation | None) -> bool:
        # This frame's bound arbitration cannot settle a previously dispatched invocation.
        payload = self.payload
        data = payload.get("data")
        return (
            self.not_started
            and self.reason == "command_queue_capacity"
            and (resume is None or resume.action == "new" and resume.state == "unavailable")
            and payload.get("status", "error") == "error"
            and payload.get("success") is False
            and isinstance(payload.get("error"), str)
            and payload.get("code") == "command_queue_capacity"
            and isinstance(data, dict)
            and data.get("reason") == "command_queue_capacity"
            and data.get("execution") == "not_started"
            and data.get("dispatch") == "not_dispatched"
            and data.get("native_resume_state", "unavailable") == "unavailable"
            and "job_id" not in data
        )


class VerifiedNotDispatched(dict[str, JsonValue]):
    """Transport-owned proof that this command did not start native work."""


class VerifiedQueueRefusal(VerifiedNotDispatched):
    """In-process witness for a queue rejection of the original, unstarted command."""


# Detached verification tasks pass only a cancellation signal to the wire.
# The per-command guard is also shared with the stdio worker. Closing it and
# claiming the first write must be mutually exclusive, including on timeout.
start_cancelled: ContextVar[Event | None] = ContextVar("start_cancelled", default=None)


class _DispatchGuard:
    def __init__(self, command, cancellation, deadline):
        self.command = command
        self.cancellation = cancellation
        self.deadline = deadline
        self.expired = False
        self.lock = Lock()
        self.tracked = self.sent = self.closed = False

    def claim(self):
        with self.lock:
            if self.closed:
                return False
            # A synchronous authorization or serialization step can outlast the
            # event loop timer. Check the original ceiling at the actual write.
            if self.deadline is not None and time.monotonic() >= self.deadline:
                self.expired = True
                return False
            if not self.sent and self.cancellation is not None and self.cancellation.is_set():
                return False
            self.sent = True
            return True

    def close(self):
        with self.lock:
            self.closed = True
            return self.tracked and not self.sent


pending_dispatch: ContextVar[_DispatchGuard | None] = ContextVar("pending_dispatch", default=None)


def track_dispatch(command):
    guard = pending_dispatch.get()
    if guard is not None and guard.command == command:
        guard.tracked = True


def claim_dispatch(command):
    guard = pending_dispatch.get()
    return guard is None or guard.command != command or guard.claim()


async def wait_for_dispatch(operation, timeout, *, command, starting, on_refusal, deadline=None):
    """Distinguish a real transport still in admission from a lost acknowledgment."""
    if not starting and on_refusal is None and deadline is None:
        return await asyncio.wait_for(operation, timeout)
    if timeout <= 0 and asyncio.iscoroutine(operation):
        # The caller supplies a fresh, unscheduled send. No admission code ran.
        operation.close()
        return VerifiedNotDispatched(
            success=False, error="command_deadline_exceeded", data={"dispatch": "not_dispatched"}
        )
    guard = _DispatchGuard(command, start_cancelled.get() if starting else None, deadline)
    token = pending_dispatch.set(guard)
    try:
        try:
            response = await asyncio.wait_for(operation, timeout)
            if guard.expired:
                # Refusing a continuation does not settle a previous write.
                raise TimeoutError
        except TimeoutError:
            if not guard.close():
                raise
            return VerifiedNotDispatched(
                success=False,
                error="command_deadline_exceeded",
                data={"dispatch": "not_dispatched"},
            )
        except asyncio.CancelledError:
            if guard.close() and on_refusal is not None:
                on_refusal()
            raise
        if (
            guard.close()
            and isinstance(response, dict)
            and response.get("success") is False
            and not isinstance(response, VerifiedNotDispatched)
        ):
            return VerifiedNotDispatched(response)
        return response
    finally:
        guard.close()
        pending_dispatch.reset(token)


class NativeNotStarted(RuntimeError):
    """Opaque transport proof; never constructed from a public tool's result."""

    def __init__(
        self,
        reply: NativeReply,
        *,
        transport_generation: str,
        params: dict[str, JsonValue],
        fresh_queue_refusal: bool = False,
    ) -> None:
        super().__init__("native_operation_not_started")
        self.reply = reply
        self.transport_generation = transport_generation
        self.params = params
        self.fresh_queue_refusal = fresh_queue_refusal


def valid_generation(value: str | None) -> bool:
    return isinstance(value, str) and _IDENTITY.fullmatch(value) is not None


def may_retry_wire_attempt(command: str, reply: NativeReply) -> bool:
    from services.operation_policy import resolve_operation_policy

    # Classify the envelope itself, independently of handler-controlled fields
    # or malformed parameters. A whole batch is never replayed automatically.
    return (
        reply.retryable
        and resolve_operation_policy(command, {}, native=True).reason != "batch_envelope"
    )


def decode_native_reply(
    value: dict[str, JsonValue], request: NativeArbitrationRequest | None
) -> NativeReply:
    """Unwrap exactly one negotiated transport envelope, never its inner payload."""
    if request is None:
        return NativeReply(value)
    if set(value) != {"native_arbitration", "payload"}:
        raise NativeArbitrationProtocolError()
    proof, payload = value["native_arbitration"], value["payload"]
    if not isinstance(proof, dict) or not isinstance(payload, dict):
        raise NativeArbitrationProtocolError()
    if set(proof) - {
        "version",
        "request_nonce",
        "instance_generation",
        "disposition",
        "retryable",
        "reason",
    }:
        raise NativeArbitrationProtocolError()
    if (
        type(proof.get("version")) is not int
        or proof["version"] != 1
        or proof.get("request_nonce") != request.request_nonce
        or proof.get("instance_generation") != request.instance_generation
        or not valid_generation(request.instance_generation)
        or not valid_generation(request.request_nonce)
        or not isinstance(proof.get("disposition"), str)
        or proof["disposition"] not in {"started", "not_started"}
        or type(proof.get("retryable")) is not bool
    ):
        raise NativeArbitrationProtocolError()
    reason = proof.get("reason")
    if reason is not None and (not isinstance(reason, str) or len(reason) > 64):
        raise NativeArbitrationProtocolError()
    not_started = proof["disposition"] == "not_started"
    if not_started:
        from models.response_limits import response_size

        if (
            response_size(payload, max_bytes=8192, max_depth=8, max_nodes=128, max_retained=16384)
            is None
        ):
            raise NativeArbitrationProtocolError()
    elif proof["retryable"] or reason is not None:
        raise NativeArbitrationProtocolError()
    return NativeReply(
        payload,
        not_started,
        not_started and proof["retryable"] is True and reason in _TRANSIENT,
        reason,
    )

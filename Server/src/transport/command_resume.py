"""Negotiated, sender-owned continuation of one native invocation across reloads."""

from __future__ import annotations

from contextlib import contextmanager
from dataclasses import dataclass, field
from contextvars import ContextVar
from threading import Event
import json
import math
import time
from typing import TYPE_CHECKING, Final, Literal
from uuid import uuid4

from services.operation_permissions import JsonValue
from services.operation_policy import OperationMode, resolve_operation_policy
from transport.native_arbitration import NativeReply, valid_generation

if TYPE_CHECKING:
    from transport.legacy.unity_connection import UnityConnectionPool

CAPABILITY: Final = "command_resume_v1"
ORIGIN_CAPABILITY: Final = "command_resume_origin_v1"
CLOCK_CAPABILITY: Final = "command_resume_clock_v1"
# Set only by the uninvoked public owner after a validated same-process rebind.
queued_origin: ContextVar[str | None] = ContextVar("queued_command_origin", default=None)


@dataclass(slots=True)
class PublicStdioSelection:
    """Keep the first resolved project even if its socket was never published."""

    project: tuple[str, str] | None = field(default=None, repr=False)

    @contextmanager
    def bind(self):
        token = public_stdio_selection.set(self)
        try:
            yield
        finally:
            public_stdio_selection.reset(token)


public_stdio_selection: ContextVar[PublicStdioSelection | None] = ContextVar(
    "public_stdio_selection", default=None
)


ResumeAction = Literal["new", "status", "resume", "cancel"]
_STATES: Final = frozenset(
    {"queued", "executing", "completed", "canceled", "expired", "unknown", "unavailable"}
)


def _journal_capacity(raw: object) -> dict[str, JsonValue]:
    """Expose only the native journal's bounded aggregate diagnostics."""
    if not isinstance(raw, dict):
        return {}
    capacity: dict[str, JsonValue] = {}
    for field in (
        "limit",
        "occupied",
        "active",
        "terminal",
        "unexpired",
        "expired_active",
        "reclaimable",
        "available",
        "last_persisted_bytes",
        "snapshot_byte_limit",
        "earliest_reclaim_unix_ms",
        "retry_after_ms",
    ):
        value = raw.get(field)
        if type(value) is int and 0 <= value <= 2**63 - 1:
            capacity[field] = value
        elif (
            field in ("earliest_reclaim_unix_ms", "retry_after_ms")
            and field in raw
            and value is None
        ):
            capacity[field] = None
    action = raw.get("recovery_action")
    if action in ("none", "wait_for_expiry", "wait_for_owner_settlement"):
        capacity["recovery_action"] = action
    return capacity


def _journal_health(raw: object) -> dict[str, JsonValue]:
    if not isinstance(raw, dict):
        return {}
    health: dict[str, JsonValue] = {}
    for field, choices in (
        ("state", ("available", "unavailable")),
        (
            "reason",
            (
                None,
                "storage_read_failed",
                "snapshot_invalid",
                "snapshot_serialization_failed",
                "snapshot_size_limit",
                "persistence_write_failed",
            ),
        ),
        ("recovery_action", (None, "retry_persistence", "inspect_storage_without_reset")),
    ):
        if field in raw and raw[field] in choices:
            health[field] = raw[field]
    if type(raw.get("recovery_allowed")) is bool:
        health["recovery_allowed"] = raw["recovery_allowed"]
    if capacity := _journal_capacity(raw.get("capacity")):
        health["capacity"] = capacity
    return health


# These built-in native reads can maintain observation caches and still need their
# normal arbitration. They do not need durable mutation fences between pages.
_JOURNAL_FREE_READS: Final = {
    # Console filtering still needs exclusive native admission. Only an explicit
    # built-in observation may skip the persistent mutation journal.
    "read_console": frozenset({"get"}),
    "manage_reference_graph": frozenset(
        {
            "status",
            "inventory",
            "changes",
            "asset",
            "dependencies",
            "source",
            "compilation",
            "ignore_rules",
            "ignore_source",
            "probe",
            "copy_destination",
            "runtime_read",
        }
    ),
    "unity_reflect": frozenset({"get_type", "get_member", "search"}),
}


def resume_eligible(command: str, params: dict[str, JsonValue], *, custom: bool = False) -> bool:
    """Observations retain their existing read recovery without consuming mutation fences."""
    action = params.get("action")
    if not custom and isinstance(action, str) and action in _JOURNAL_FREE_READS.get(command, ()):
        return False
    return (
        resolve_operation_policy(command, params, native=True, trusted_builtin=not custom).mode
        == OperationMode.EXCLUSIVE
    )


def completed_delivery_error(command: str, reason: str) -> dict[str, JsonValue]:
    """Report a delivery failure only after verified started and completed receipts."""
    return {
        "success": False,
        "error": "The command completed, but its result could not be delivered.",
        "message": "Inspect the target state. Do not repeat the command to obtain its result.",
        "hint": "inspect_state_before_retry",
        "code": reason,
        "data": {
            "reason": reason,
            "command": command,
            "execution": "completed",
            "native_resume_state": "completed",
            "retry_safe": False,
        },
    }


class CommandResumeProtocolError(RuntimeError):
    def __init__(self) -> None:
        super().__init__("invalid_command_resume_response")


class CommandResumeInterrupted(ConnectionError):
    """A negotiated attempt lost its transport; only the original sender may continue."""


class CommandResumeAbandoned(RuntimeError):
    """The original caller ended before another transport attempt could begin."""


@dataclass(frozen=True, slots=True)
class CommandResumeClock:
    """Conservative Editor-clock anchor; sample transit time consumes native budget."""

    editor_unix_ms: int
    received_monotonic: float

    @classmethod
    def capture(cls, sample: object) -> CommandResumeClock:
        if type(sample) is not int or not 0 < sample <= 9223372036854775807:
            raise CommandResumeProtocolError()
        return cls(sample, time.monotonic())

    def translate(self, deadline: float) -> int:
        # The Editor sampled before this server received the sample. Anchoring at
        # receipt deliberately subtracts that transit time, never adds it. Do not
        # rebase on dispatch/reconnect or clamp an already elapsed deadline.
        translated = self.editor_unix_ms + math.floor((deadline - self.received_monotonic) * 1000)
        if not 0 < translated <= 9223372036854775807:
            raise CommandResumeProtocolError()
        return translated


@dataclass(slots=True)
class CommandResumeInvocation:
    """Mutable attempt action with an immutable identity/deadline and thread-safe cancellation."""

    invocation_id: str
    editor_session_id: str
    deadline_unix_ms: int
    action: ResumeAction = "new"
    state: str | None = None
    dispatched: bool = False
    cancelled: Event = field(default_factory=Event, repr=False)
    origin_generation: str | None = None

    @classmethod
    def create(
        cls, editor_session_id: str, deadline: float, clock: CommandResumeClock | None = None
    ) -> CommandResumeInvocation:
        origin = queued_origin.get()
        if (
            not valid_generation(editor_session_id)
            or origin is not None
            and not valid_generation(origin)
        ):
            raise CommandResumeProtocolError()
        remaining = max(0.0, deadline - time.monotonic())
        return cls(
            uuid4().hex,
            editor_session_id,
            clock.translate(deadline)
            if clock is not None
            else int((time.time() + remaining) * 1000),
            origin_generation=origin,
        )

    def to_wire(self) -> dict[str, JsonValue]:
        return {
            "version": 1,
            "invocation_id": self.invocation_id,
            "editor_session_id": self.editor_session_id,
            "deadline_unix_ms": self.deadline_unix_ms,
            "action": "cancel" if self.cancelled.is_set() else self.action,
            **({"origin_generation": self.origin_generation} if self.origin_generation else {}),
        }

    def interrupted(self) -> None:
        if self.dispatched:
            self.action = "status" if self.state == "executing" else "resume"

    def dispatch(self) -> None:
        self.dispatched = True
        if self.state == "queued" and self.action in {"new", "resume"}:
            # This write can start the handler. The previous attempt's queued
            # proof no longer describes the outcome until the peer answers.
            self.state = None

    def cancel(self) -> None:
        self.cancelled.set()

    def unwrap(self, value: dict[str, JsonValue]) -> dict[str, JsonValue]:
        """Accept exactly one transport-owned envelope bound to the original invocation."""
        if set(value) != {"command_resume", "payload"}:
            raise CommandResumeProtocolError()
        proof, payload = value["command_resume"], value["payload"]
        if not isinstance(proof, dict) or not isinstance(payload, dict):
            raise CommandResumeProtocolError()
        if (
            set(proof) != {"version", "invocation_id", "editor_session_id", "state"}
            or type(proof.get("version")) is not int
            or proof["version"] != 1
            or proof.get("invocation_id") != self.invocation_id
            or proof.get("editor_session_id") != self.editor_session_id
            or not isinstance(proof.get("state"), str)
            or proof["state"] not in _STATES
        ):
            raise CommandResumeProtocolError()
        self.state = proof["state"]
        return payload

    def validate_reply(self, reply: NativeReply) -> None:
        waiting = self.state in {"queued", "executing"}
        if waiting != (reply.not_started and reply.retryable):
            raise CommandResumeProtocolError()
        if waiting:
            self.interrupted()

    def normalize_reply(self, command: str, reply: NativeReply) -> NativeReply:
        """Keep terminal uncertainty structured through both existing transport adapters."""
        if (
            self.state == "completed"
            and not reply.not_started
            and reply.payload.get("status") == "error"
            and reply.payload.get("code") == "result_payload_limit"
        ):
            return NativeReply(completed_delivery_error(command, "result_payload_limit"))
        if self.state not in {"unknown", "unavailable"}:
            return reply
        detail = reply.payload.get("error")
        detail = (
            detail[:512] if isinstance(detail, str) else "Original command result is unavailable"
        )
        code = reply.payload.get("code")
        code = code[:64] if isinstance(code, str) else "command_resume_" + self.state
        capacity = (
            self.state == "unavailable"
            and reply.not_started
            and reply.reason == "command_resume_capacity"
        )
        queue_capacity = (
            self.action == "new"
            and self.state == "unavailable"
            and reply.not_started
            and reply.reason == "command_queue_capacity"
        )
        data: dict[str, JsonValue] = {
            "reason": "command_resume_capacity" if capacity else "outcome_unknown",
            "command": command,
            "native_resume_state": self.state,
        }
        hint = "inspect_state_before_retry"
        if queue_capacity:
            data.update(
                reason="command_queue_capacity", execution="not_started", dispatch="not_dispatched"
            )
            hint = "retry_after_queue_drains"
        elif capacity:
            data["execution"] = "not_started"
            metrics = _journal_capacity(reply.payload.get("capacity"))
            if metrics:
                data["capacity"] = metrics
            action = metrics.get("recovery_action")
            if action == "wait_for_owner_settlement":
                hint = "wait_for_owner_settlement"
                detail = "The Editor command resume journal is full. Wait for an active command owner to settle."
            elif action == "wait_for_expiry":
                hint = "retry_after_journal_expiry"
            else:
                hint = "inspect_journal_capacity"
        elif code == "completed_result_not_retained":
            data["execution"] = "completed"
        elif code == "command_resume_unavailable" and self.state == "unavailable":
            if health := _journal_health(reply.payload.get("command_resume_health")):
                data["command_resume_health"] = health
        return NativeReply(
            {
                "success": False,
                "error": detail,
                "hint": hint,
                "code": code,
                "data": data,
            },
            reply.not_started,
            reply.retryable,
            reply.reason,
        )

    @property
    def waiting(self) -> bool:
        return self.state in {"queued", "executing"} and not self.cancelled.is_set()


@dataclass(slots=True)
class CommandResumeOwner:
    """Share cancellation with a shielded worker before its first authenticated bind."""

    deadline: float | None
    invocation: CommandResumeInvocation | None = None
    cancelled: Event = field(default_factory=Event, repr=False)
    params_json: str | None = field(default=None, repr=False)
    instance_id: str | None = None
    # A pooled stdio connection can be retargeted while a sender awaits admission.
    stdio_project: tuple[str, str] | None = field(default=None, repr=False)
    # Retain admission across reloads, including failed physical connection attempts.
    stdio_pool_epoch: tuple[UnityConnectionPool, int] | None = field(default=None, repr=False)

    def bind(
        self, generation: str | None, clock: CommandResumeClock | None = None
    ) -> CommandResumeInvocation | None:
        if self.cancelled.is_set():
            raise CommandResumeAbandoned()
        if self.invocation is None and self.deadline is not None and valid_generation(generation):
            self.invocation = CommandResumeInvocation.create(generation, self.deadline, clock)
        return self.invocation

    def snapshot(self, params: dict[str, JsonValue]) -> dict[str, JsonValue]:
        if self.params_json is None:
            self.params_json = json.dumps(params)
        return json.loads(self.params_json)

    def cancel(self) -> None:
        self.cancelled.set()
        if self.invocation is not None:
            self.invocation.cancel()

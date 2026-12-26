"""Request/command elapsed budgets and bounded dispatch evidence.

PluginHub remains the transport lifecycle owner. This module owns no task, socket,
retry policy or global deadline; callers provide clocks/scopes and retain admission.
"""

from __future__ import annotations

import asyncio
from contextlib import contextmanager
from contextvars import ContextVar
from dataclasses import dataclass
from typing import TYPE_CHECKING, Any

from models.models import MCPResponse

if TYPE_CHECKING:
    from transport.editor_state_store import EditorStateClock


status_observation: ContextVar[dict | None] = ContextVar("status_observation", default=None)


def record_status_dispatch(command, **details):
    observation = status_observation.get()
    if observation is not None and observation["command"] == command:
        observation.update(status_frame_dispatched=True, **details)


def command_outcome_unknown(command: str, detail: str, **context: Any) -> dict[str, Any]:
    """A lost transport reply is not evidence that Unity did not execute."""
    return MCPResponse(
        success=False,
        error=(
            f"Outcome of '{command}' is unknown: {detail}. "
            "Inspect the target Unity state before retrying; the command may have executed."
        ),
        hint="inspect_state_before_retry",
        data={"reason": "outcome_unknown", "command": command, **context},
    ).model_dump()


def unavailable_observation(response: dict, action: str) -> dict:
    """Keep dispatch evidence while asking for another read, never a mutation replay."""
    details = response.get("data")
    if not isinstance(details, dict) or details.get("reason") != "outcome_unknown":
        return response
    return {
        **response,
        "error": "The observation was dispatched but its result could not be confirmed.",
        "hint": action,
        "data": {**details, "next_action": action},
    }


def catalog_rejection(command: str, *, dispatched: bool) -> dict[str, Any]:
    """A refused continuation says nothing about the already written invocation."""
    if dispatched:
        return command_outcome_unknown(
            command,
            "the custom catalog changed after dispatch",
            cause="custom_tool_catalog_changed",
        )
    from services.custom_tool_service import custom_catalog_changed

    return custom_catalog_changed().model_dump()


def console_readiness_refusal(
    command: str, reason: str, error: str, **context: Any
) -> dict[str, Any]:
    """Explain a pre-dispatch wait without claiming an unobserved Editor phase."""
    return MCPResponse(
        success=False,
        error=error,
        hint="retry",
        message=(
            "Console access was not dispatched because Editor readiness was not confirmed. "
            "If a Play Mode stop is pending, wait for it to finish. Read "
            "mcpforunity://editor/state until data.advice.ready_for_tools is true, then retry "
            "the Console request. If the Editor remains unresponsive, inspect it for a dialog "
            "or blocked work. This response does not confirm why the Editor is busy."
        ),
        data={
            "reason": reason,
            "command": command,
            **context,
            "dispatch": "not_dispatched",
            "next_action": "wait_for_editor_ready",
            "retry_after_ms": 500,
        },
    ).model_dump()


@dataclass(slots=True)
class _CommandBudget:
    expires_at: float
    phase: str = "session_selection"
    session_id: str | None = None
    command_id: str | None = None
    dispatched: bool = False
    command: str | None = None
    active: _CommandBudget | None = None
    prior_dispatch: _CommandBudget | None = None
    editor_state_clock: EditorStateClock | None = None
    editor_state_clock_sent: float | None = None
    wire_timed_out: bool = False
    test_start: bool = False
    test_job_id: str | None = None
    test_target: str | None = None
    accepting_instance: str | None = None
    status_read: dict | None = None

    cleanup_deadline: float | None = None
    # REST admission may be shorter than the response window. Open the
    # latter only once a write can reach the socket.
    admission: tuple[float, asyncio.Timeout] | None = None

    @property
    def dispatch_deadline(self) -> float:
        if self.admission is None:
            return self.expires_at
        return min(self.expires_at, self.admission[0])

    def admit_write(self) -> None:
        if asyncio.get_running_loop().time() >= self.dispatch_deadline:
            raise TimeoutError
        if self.admission is not None:
            _, scope = self.admission
            # Keep the original ceiling even if a prior attempt was refused.
            if scope.expired():
                raise TimeoutError
            scope.reschedule(self.expires_at)

    def cleanup_remaining(self, allowance: float) -> float:
        """All send and cancellation stages share one grace period."""
        now = asyncio.get_running_loop().time()
        if self.cleanup_deadline is None:
            self.cleanup_deadline = min(now, self.expires_at) + allowance
        return max(0.0, self.cleanup_deadline - now)

    def execution_evidence(self) -> _CommandBudget:
        current = self.active.execution_evidence() if self.active is not None else self
        return current if current.dispatched else self.prior_dispatch or current

    def remaining(self) -> float:
        return max(0.0, self.expires_at - asyncio.get_running_loop().time())

    def timeout_response(self, command: str) -> dict[str, Any]:
        if command == "wait_for_operation" and self.status_read is not None:
            from services.tools.wait_for_operation import expired_status

            return expired_status(self.status_read)
        evidence = self.execution_evidence()
        if evidence is not self:
            return evidence.timeout_response(command)
        command = self.command or command
        detail = f"total command deadline exceeded during {self.phase}"
        context = {"phase": self.phase, "session_id": self.session_id}
        if self.dispatched:
            if self.test_start:
                from services.test_selectors import test_start_recovery

                context.update(test_start_recovery(self.test_job_id, self.test_target)["data"])
            return command_outcome_unknown(
                command, detail, **context, command_id=self.command_id, cause="timeout"
            )
        if self.admission is not None:
            context["dispatch"] = "not_dispatched"
        if self.test_start:
            context.update(dispatch="not_dispatched", test_job_created=False)
            if self.test_target:
                context["unity_instance"] = self.test_target
        if self.phase == "readiness" and command in {"read_console", "tail_console"}:
            return console_readiness_refusal(
                command,
                "command_deadline_exceeded",
                f"Unity command was not dispatched: {detail}",
                **context,
            )
        return MCPResponse(
            success=False,
            error=f"Unity command was not dispatched: {detail}",
            hint="retry",
            data={"reason": "command_deadline_exceeded", "command": command, **context},
        ).model_dump()


@dataclass(slots=True)
class _HttpRequestBudget:
    """One origin for HTTP selection, tool work and transport execution."""

    started_at: float
    budget: _CommandBudget
    scope: asyncio.Timeout
    hard_expires_at: float | None = None

    def extend(self, timeout_s: float) -> None:
        # A tool may transform arguments or discover an existing long-job policy.
        # Account for that policy from request entry, never from this later phase.
        expires_at = self.started_at + timeout_s
        if self.hard_expires_at is not None:
            expires_at = min(expires_at, self.hard_expires_at)
        if expires_at > self.budget.expires_at and not self.scope.expired():
            self.budget.expires_at = expires_at
            self.scope.reschedule(expires_at)

    def command_budget(self, command: str, timeout_s: float) -> _CommandBudget:
        self.extend(timeout_s)
        budget = _CommandBudget(
            min(self.budget.expires_at, asyncio.get_running_loop().time() + timeout_s),
            command=command,
        )
        previous = self.budget.execution_evidence()
        if previous.dispatched:
            # Keep one earlier dispatch, not an unbounded history of polling reads.
            self.budget.prior_dispatch = previous
        self.budget.active = budget
        return budget


http_request_budget: ContextVar[_HttpRequestBudget | None] = ContextVar(
    "http_request_budget", default=None
)


@dataclass(frozen=True, slots=True)
class CommandEvidenceSnapshot:
    """Copy bounded scalar evidence; never retain the originating request budget."""

    phase: str
    session_id: str | None
    command_id: str | None
    dispatched: bool
    command: str | None


@dataclass(frozen=True, slots=True)
class HttpBudgetSnapshot:
    started_at: float
    expires_at: float
    evidence: CommandEvidenceSnapshot


def capture_http_request_budget() -> HttpBudgetSnapshot | None:
    request = http_request_budget.get()
    if request is None:
        return None
    evidence = request.budget.execution_evidence()
    return HttpBudgetSnapshot(
        request.started_at,
        request.budget.expires_at,
        CommandEvidenceSnapshot(
            evidence.phase,
            evidence.session_id,
            evidence.command_id,
            evidence.dispatched,
            evidence.command,
        ),
    )


@contextmanager
def detached_http_request_budget(snapshot: HttpBudgetSnapshot, scope: asyncio.Timeout):
    """Own a new budget whose live evidence changes but original ceiling cannot."""
    evidence = snapshot.evidence
    budget = _CommandBudget(
        snapshot.expires_at,
        phase=evidence.phase,
        session_id=evidence.session_id,
        command_id=evidence.command_id,
        dispatched=evidence.dispatched,
        command=evidence.command,
    )
    owned = _HttpRequestBudget(
        snapshot.started_at, budget, scope, hard_expires_at=snapshot.expires_at
    )
    token = http_request_budget.set(owned)
    try:
        yield owned
    finally:
        http_request_budget.reset(token)


def extend_http_request_deadline(timeout_s: float) -> None:
    """Retain a tool's existing long-job policy without restarting its clock."""
    request = http_request_budget.get()
    if request is not None:
        request.extend(timeout_s)

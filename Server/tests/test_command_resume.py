"""Continuation receipts cannot turn handler-controlled data into replay authority."""

import time

import pytest

from transport.command_resume import (
    CommandResumeAbandoned,
    CommandResumeClock,
    CommandResumeInvocation,
    CommandResumeOwner,
    CommandResumeProtocolError,
    resume_eligible,
)
from transport.native_arbitration import NativeArbitrationRequest, NativeReply, decode_native_reply
from tests.test_http_command_outcome import command_hub, dispatch  # noqa: F401
from transport.plugin_hub import PluginHub
from services.operation_permissions import OperationPermissionError


def test_console_get_bypasses_journal_only_for_the_builtin_observation():
    assert not resume_eligible("read_console", {"action": "get"})
    assert resume_eligible("read_console", {"action": "get"}, custom=True)
    for action in ("clear", "other", []):
        assert resume_eligible("read_console", {"action": action})


def test_only_known_builtin_graph_and_reflection_observations_bypass_the_journal():
    assert not resume_eligible("manage_reference_graph", {"action": "dependencies"})
    assert not resume_eligible("unity_reflect", {"action": "get_member"})
    assert resume_eligible("manage_reference_graph", {"action": "inventory"}, custom=True)
    assert resume_eligible("unity_reflect", {"action": "search"}, custom=True)
    for action in ("runtime_start", "runtime_stop", "runtime_release", "set_policy", "unknown", []):
        assert resume_eligible("manage_reference_graph", {"action": action})


def envelope(invocation, state, payload):
    return {
        "command_resume": {
            "version": 1,
            "invocation_id": invocation.invocation_id,
            "editor_session_id": invocation.editor_session_id,
            "state": state,
        },
        "payload": payload,
    }


def test_wire_attempts_retain_original_identity_payload_and_deadline():
    # Given an original command whose caller still owns its deadline.
    invocation = CommandResumeInvocation.create("a" * 32, time.monotonic() + 60)
    original = invocation.to_wire()
    invocation.dispatch()
    # When the transport is interrupted and prepares a continuation.
    invocation.interrupted()
    continued = invocation.to_wire()
    # Then only the transport action changes.
    assert continued == {**original, "action": "resume"}


@pytest.mark.parametrize("skew_ms", [-60000, 60000])
def test_clock_translation_consumes_transit_and_preserves_original_deadline(monkeypatch, skew_ms):
    # The native sample at t=100 arrives at t=103. Neither server UTC nor
    # dispatch delay may enlarge the original monotonic t=130 deadline.
    monkeypatch.setattr(time, "monotonic", lambda: 103.0)
    clock = CommandResumeClock.capture(1000000 + skew_ms)
    monkeypatch.setattr(time, "monotonic", lambda: 108.0)
    monkeypatch.setattr(time, "time", lambda: 999999999.0)
    owner = CommandResumeOwner(130.0)
    invocation = owner.bind("a" * 32, clock)
    original = invocation.to_wire()
    assert original["deadline_unix_ms"] == 1027000 + skew_ms
    assert owner.deadline == 130.0
    invocation.dispatch()
    invocation.interrupted()
    monkeypatch.setattr(time, "monotonic", lambda: 120.0)
    later = CommandResumeClock.capture(1020000 + skew_ms)
    assert owner.bind("a" * 32, later) is invocation
    assert invocation.to_wire() == {**original, "action": "resume"}
    owner.cancel()
    assert invocation.to_wire() == {**original, "action": "cancel"}
    with pytest.raises(CommandResumeAbandoned):
        owner.bind("a" * 32, later)


def test_clock_translation_does_not_refresh_expired_budget_or_round_it_up(monkeypatch):
    monkeypatch.setattr(time, "monotonic", lambda: 103.0)
    clock = CommandResumeClock.capture(1000000)
    assert clock.translate(102.9995) == 999999
    assert clock.translate(100.0) == 997000


def test_legacy_peer_retains_server_wall_deadline(monkeypatch):
    monkeypatch.setattr(time, "monotonic", lambda: 100.0)
    monkeypatch.setattr(time, "time", lambda: 1000.0)
    assert CommandResumeInvocation.create("a" * 32, 130.0).deadline_unix_ms == 1030000


@pytest.mark.parametrize("sample", [None, True, 0, -1, "1000", 1000.0, 9223372036854775808])
def test_invalid_clock_sample_cannot_grant_a_deadline(sample):
    with pytest.raises(CommandResumeProtocolError):
        CommandResumeClock.capture(sample)


@pytest.mark.parametrize("field", ["version", "invocation_id", "editor_session_id", "state"])
def test_unbound_resume_proof_cannot_authorize_another_attempt(field):
    # Given a negotiated invocation and an unrelated receipt.
    invocation = CommandResumeInvocation.create("a" * 32, time.monotonic() + 60)
    value = envelope(invocation, "queued", {})
    value["command_resume"][field] = "unbound"
    # When the receipt is decoded, then the binding fails closed.
    with pytest.raises(CommandResumeProtocolError):
        invocation.unwrap(value)


def test_completed_business_payload_is_unwrapped_without_interpreting_lookalikes():
    # Given a completed receipt wrapping the current native proof.
    invocation = CommandResumeInvocation.create("a" * 32, time.monotonic() + 60)
    arbitration = NativeArbitrationRequest.create("b" * 32)
    business = {"command_resume": {"state": "queued"}, "native_arbitration": {"retryable": True}}
    native = {
        "native_arbitration": {
            **arbitration.to_wire(),
            "disposition": "started",
            "retryable": False,
        },
        "payload": business,
    }
    # When both negotiated transport layers are decoded.
    reply = decode_native_reply(
        invocation.unwrap(envelope(invocation, "completed", native)), arbitration
    )
    invocation.validate_reply(reply)
    # Then the exact business payload survives and grants no retry authority.
    assert reply.payload == business
    assert not reply.not_started


def test_cancel_interrupts_all_future_admission_actions():
    # Given an original queued invocation.
    invocation = CommandResumeInvocation.create("a" * 32, time.monotonic() + 60)
    # When its caller explicitly cancels.
    invocation.cancel()
    invocation.interrupted()
    # Then the retained worker can only deliver cancellation.
    assert invocation.cancelled.is_set()
    assert invocation.to_wire()["action"] == "cancel"


@pytest.mark.parametrize(
    "invalid", ["new_invocation", "undispatched", "new_action", "canceled", "project"]
)
def test_receipt_generation_rebind_requires_its_original_dispatched_invocation(invalid):
    from tests.receipt_resume_support import prepared_receipt
    from services.execution_receipt_identity import ReceiptUnavailable

    original = CommandResumeInvocation.create("a" * 32, time.monotonic() + 30)
    with prepared_receipt("owned") as receipt:
        values = dict(
            custom=False,
            kind="http",
            attempt_id="first",
            session_id="s1",
            generation="g1",
            project_hash="owned",
            resume=original,
        )
        receipt.native("manage_scene", {"action": "save"}, **values)
        if invalid != "undispatched":
            original.dispatch()
        original.interrupted()
        if invalid == "new_action":
            original.action = "new"
        if invalid == "canceled":
            original.cancel()
        if invalid == "new_invocation":
            values["resume"] = CommandResumeInvocation.create("a" * 32, time.monotonic() + 30)
            values["resume"].dispatch()
            values["resume"].interrupted()
        if invalid == "project":
            values["project_hash"] = "other"
        values.update(attempt_id="second", session_id="s2", generation="g2")
        with pytest.raises(ReceiptUnavailable):
            receipt.native("manage_scene", {"action": "save"}, **values)
        assert receipt.target == ("s1", "g1")


@pytest.mark.asyncio
async def test_permission_revocation_after_dispatch_cannot_become_reload_retry(command_hub):
    # Given a negotiated command whose authorization ends after dispatch begins.
    socket = command_hub.websocket
    socket.state.plugin_features = frozenset({"native_arbitration_v1", "command_resume_v1"})
    socket.state.plugin_resume_generation = "e" * 32
    socket.state.plugin_arbitration_generation = "a" * 32

    async def revoked(message):
        command_hub.sent.append(message)
        raise OperationPermissionError()

    socket.send_json = revoked
    # When the transport observes that permission failure.
    result = await dispatch()
    # Then it preserves execution uncertainty and does not readmit the command.
    assert result["data"]["reason"] == "outcome_unknown"
    assert result["data"]["cause"] == "permission_ended"
    assert len(command_hub.sent) == 1
    assert not PluginHub._pending


@pytest.mark.parametrize(
    "state,code",
    [("unknown", "command_outcome_unknown"), ("unavailable", "completed_result_not_retained")],
)
def test_native_terminal_uncertainty_keeps_structured_outcome(state, code):
    # Given the native fallback error shape rather than an MCP-shaped handler response.
    invocation = CommandResumeInvocation.create("a" * 32, time.monotonic() + 60)
    native = NativeReply({"status": "error", "code": code, "error": "Original result unavailable"})
    invocation.state = state
    # When the negotiated terminal receipt crosses a transport adapter.
    result = invocation.normalize_reply("manage_scene", native).payload
    # Then callers can distinguish uncertainty and completed-but-uncached execution.
    assert result["data"]["reason"] == "outcome_unknown"
    assert result["hint"] == "inspect_state_before_retry"
    assert result["code"] == code
    if state == "unavailable":
        assert result["data"]["execution"] == "completed"


@pytest.mark.parametrize("state,not_started", [("unknown", False), ("completed", True)])
def test_result_limit_does_not_prove_execution(state, not_started):
    invocation = CommandResumeInvocation.create("a" * 32, time.monotonic() + 60)
    invocation.state = state
    reply = NativeReply(
        {"status": "error", "code": "result_payload_limit"}, not_started=not_started
    )
    result = invocation.normalize_reply("manage_scene", reply).payload
    assert (result.get("data") or {}).get("execution") != "completed"


@pytest.mark.parametrize("proved", [False, True])
def test_journal_capacity_only_reports_nonexecution_with_pre_dispatch_proof(proved):
    invocation = CommandResumeInvocation.create("a" * 32, time.monotonic() + 60)
    invocation.state = "unavailable"
    reply = NativeReply(
        {
            "status": "error",
            "code": "command_resume_capacity",
            "error": "Journal full",
            "capacity": {
                "limit": 128,
                "recovery_action": "wait_for_expiry",
                "retry_after_ms": 500,
                "occupied": True,
                "active": -1,
                "available": 2**63,
                "terminal": "1",
                "raw_snapshot": "private",
            },
        },
        not_started=proved,
        reason="command_resume_capacity" if proved else None,
    )
    invocation.validate_reply(reply)
    normalized = invocation.normalize_reply("manage_scene", reply)
    assert not normalized.retryable
    if proved:
        assert normalized.payload["data"]["execution"] == "not_started"
        assert normalized.payload["data"]["reason"] == "command_resume_capacity"
        assert normalized.payload["data"]["capacity"] == {
            "limit": 128,
            "recovery_action": "wait_for_expiry",
            "retry_after_ms": 500,
        }
        assert normalized.payload["hint"] == "retry_after_journal_expiry"
    else:
        assert normalized.payload["data"]["reason"] == "outcome_unknown"
        assert "capacity" not in normalized.payload["data"]
        assert normalized.payload["hint"] == "inspect_state_before_retry"


def test_unavailable_health_outputs_only_known_native_values_and_fields():
    invocation = CommandResumeInvocation.create("a" * 32, time.monotonic() + 60)
    invocation.state = "unavailable"
    reply = NativeReply(
        {
            "code": "command_resume_unavailable",
            "command_resume_health": {
                "state": "unavailable",
                "reason": ["secret"],
                "recovery_allowed": 1,
                "recovery_action": "unrecognized",
                "path": "private",
                "capacity": {
                    "occupied": 3,
                    "recovery_action": {"invalid": True},
                    "owner": "private",
                },
            },
        }
    )
    normalized = invocation.normalize_reply("manage_scene", reply)
    assert normalized.payload["data"]["command_resume_health"] == {
        "state": "unavailable",
        "capacity": {"occupied": 3},
    }
    assert normalized.payload["data"]["reason"] == "outcome_unknown"
    assert normalized.payload["hint"] == "inspect_state_before_retry"
    assert not normalized.retryable and not normalized.not_started

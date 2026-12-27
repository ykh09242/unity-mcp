"""A finished compile remains visible when an independent readiness barrier times out."""

import asyncio
import json
from types import SimpleNamespace
from unittest.mock import ANY, AsyncMock

import pytest

from services.tools import refresh_unity as refresh
from tests.test_compile_job_contracts import native_job
from tests.test_refresh_selection_budget import routed_refresh  # noqa: F401
from tests.test_stdio_json_codec import reply_connection  # noqa: F401


@pytest.mark.asyncio
@pytest.mark.parametrize("latest", ["reload_requires_observation", "compilation_started", None])
async def test_ready_refresh_projects_latest_same_session_source_without_repeating_work(
    monkeypatch, latest
):
    calls = []
    source = {
        "schema": "unity-mcp/source_freshness@1",
        "session_id": "b" * 32,
        "status": "incomplete",
        "reason": "compilation_started",
    }

    async def send(_sender, instance, command, params, **options):
        calls.append(command)
        job = native_job(params["compile_id"], "success")
        if command == "refresh_unity":
            return {"success": True, "data": {"compilation": job, "source_freshness": source}}
        result = {"success": True, "data": job}
        if latest:
            result["source_freshness"] = {**source, "reason": latest}
        return result

    monkeypatch.setattr(refresh, "_in_pytest", lambda: False)
    monkeypatch.setattr(refresh, "get_unity_instance_from_context", AsyncMock(return_value="Main"))
    monkeypatch.setattr(refresh.unity_transport, "send_with_unity_instance", send)
    monkeypatch.setattr(
        refresh.editor_state,
        "get_editor_state_authoritative",
        AsyncMock(return_value={"success": True, "data": {"advice": {"ready_for_tools": True}}}),
    )
    reply = await refresh.refresh_unity(None, compile="request")
    assert reply.success and reply.data["readiness"]["ready"]
    assert reply.data["source_freshness"]["reason"] == (latest or "compilation_started")
    assert reply.data["follow_up"]["next_call"]["arguments"] == {
        "compile_id": reply.data["compilation"]["compile_id"],
        "observe_source": True,
        "unity_instance": "Main",
    }
    assert calls == ["refresh_unity", "get_compile_job"]


@pytest.mark.asyncio
@pytest.mark.parametrize("outcome", ["success", "failed"])
async def test_readiness_timeout_keeps_latest_finished_compile(monkeypatch, outcome):
    now = [0.0]
    commands = []
    compile_id = None

    async def advance(seconds):
        now[0] += seconds

    async def send(_sender, instance, command, params, **options):
        nonlocal compile_id
        assert instance == "Retest@1234567890abcdef"
        commands.append(command)
        if command == "refresh_unity":
            assert options == {"retry_on_reload": False, "_deadline": ANY}
            compile_id = params["compile_id"]
            job = native_job(compile_id, "unknown")
            job.update(state="running", collection_complete=False, finished_at_unix_ms=None)
            return {"success": True, "data": {"compilation": job, "refresh_triggered": True}}
        assert command == "get_compile_job"
        assert params["compile_id"] == compile_id
        return {"success": True, "data": native_job(compile_id, outcome)}

    monkeypatch.setattr(refresh, "_in_pytest", lambda: False)
    monkeypatch.setattr(refresh, "time", SimpleNamespace(monotonic=lambda: now[0]))
    monkeypatch.setattr(
        refresh, "asyncio", SimpleNamespace(sleep=advance, wait_for=asyncio.wait_for)
    )
    monkeypatch.setattr(
        refresh,
        "get_unity_instance_from_context",
        AsyncMock(return_value="Retest@1234567890abcdef"),
    )
    monkeypatch.setattr(
        refresh, "external_changes_scanner", SimpleNamespace(capture_dirty_state=lambda _: None)
    )
    monkeypatch.setattr(refresh.unity_transport, "send_with_unity_instance", send)
    monkeypatch.setattr(
        refresh.editor_state,
        "get_editor_state_authoritative",
        AsyncMock(
            return_value={
                "success": True,
                "data": {
                    "advice": {
                        "ready_for_tools": False,
                        "blocking_reasons": ["native_test_cleanup"],
                    }
                },
            }
        ),
    )

    result = await refresh.refresh_unity(None, compile="request", timeout_seconds=1)

    assert result.success is False
    assert result.data["compilation"]["state"] == "finished"
    assert result.data["compilation"]["outcome"] == outcome
    assert result.data["compilation"]["compile_id"] == compile_id
    assert result.data["source_revision_confirmed"] is False
    assert result.data["readiness"]["ready"] is False
    assert result.data["readiness"]["blocking_reasons"] == ["native_test_cleanup"]
    assert result.data["refresh_triggered"] is True
    assert commands == ["refresh_unity", "get_compile_job"]
    assert now[0] == 1.0


@pytest.mark.asyncio
@pytest.mark.parametrize("reason", ["observation_unavailable", "tracking_unsupported", "not_found"])
async def test_unavailable_followup_preserves_finished_native_evidence(monkeypatch, reason):
    from services.tools.get_compile_job import unknown_compile_job

    async def send(_sender, _instance, command, params, **options):
        if command == "refresh_unity":
            return {
                "success": True,
                "data": {"compilation": native_job(params["compile_id"], "failed")},
            }
        return {"success": True, "data": unknown_compile_job(params["compile_id"], reason)}

    monkeypatch.setattr(
        refresh,
        "get_unity_instance_from_context",
        AsyncMock(return_value="Retest@1234567890abcdef"),
    )
    monkeypatch.setattr(
        refresh, "external_changes_scanner", SimpleNamespace(capture_dirty_state=lambda _: None)
    )
    monkeypatch.setattr(refresh.unity_transport, "send_with_unity_instance", send)
    result = await refresh.refresh_unity(None, compile="request", timeout_seconds=1)
    assert result.success
    assert result.data["compilation"]["outcome"] == "failed"
    assert result.data["compilation_observation_error"] == reason


@pytest.mark.asyncio
async def test_slow_compile_observation_is_cancelled_inside_the_total_budget(monkeypatch):
    cancelled = asyncio.Event()
    reads = []

    async def send(_sender, _instance, command, params, **options):
        return {
            "success": True,
            "data": {"compilation": native_job(params["compile_id"], "failed")},
        }

    async def blocked(*args, **kwargs):
        reads.append(asyncio.current_task())
        try:
            await asyncio.Future()
        finally:
            cancelled.set()

    monkeypatch.setattr(refresh, "_in_pytest", lambda: False)
    monkeypatch.setattr(
        refresh,
        "get_unity_instance_from_context",
        AsyncMock(return_value="Retest@1234567890abcdef"),
    )
    monkeypatch.setattr(
        refresh, "external_changes_scanner", SimpleNamespace(capture_dirty_state=lambda _: None)
    )
    monkeypatch.setattr(refresh.unity_transport, "send_with_unity_instance", send)
    monkeypatch.setattr(refresh, "read_compile_job", blocked)
    monkeypatch.setattr(
        refresh.editor_state,
        "get_editor_state_authoritative",
        AsyncMock(
            return_value={
                "success": True,
                "data": {"advice": {"ready_for_tools": False, "blocking_reasons": ["compiling"]}},
            }
        ),
    )
    start = asyncio.get_running_loop().time()
    task = asyncio.create_task(refresh.refresh_unity(None, compile="request", timeout_seconds=1))
    result = await task
    assert asyncio.get_running_loop().time() - start < 2
    assert not result.success and result.data["timeout"]
    assert result.data["compilation"]["outcome"] == "failed"
    assert cancelled.is_set() and all(task.done() for task in reads)


@pytest.mark.asyncio
async def test_external_cancellation_drains_compile_observation(monkeypatch):
    entered, cancelled = asyncio.Event(), asyncio.Event()

    async def send(_sender, _instance, command, params, **options):
        return {
            "success": True,
            "data": {"compilation": native_job(params["compile_id"], "failed")},
        }

    async def blocked(*args, **kwargs):
        entered.set()
        try:
            await asyncio.Future()
        finally:
            cancelled.set()

    monkeypatch.setattr(refresh, "_in_pytest", lambda: False)
    monkeypatch.setattr(
        refresh,
        "get_unity_instance_from_context",
        AsyncMock(return_value="Retest@1234567890abcdef"),
    )
    monkeypatch.setattr(
        refresh, "external_changes_scanner", SimpleNamespace(capture_dirty_state=lambda _: None)
    )
    monkeypatch.setattr(refresh.unity_transport, "send_with_unity_instance", send)
    monkeypatch.setattr(refresh, "read_compile_job", blocked)
    monkeypatch.setattr(
        refresh.editor_state,
        "get_editor_state_authoritative",
        AsyncMock(return_value={"success": True, "data": {"advice": {"ready_for_tools": False}}}),
    )
    task = asyncio.create_task(refresh.refresh_unity(None, compile="request", timeout_seconds=10))
    try:
        await asyncio.wait_for(entered.wait(), timeout=2)
        task.cancel()
        with pytest.raises(asyncio.CancelledError):
            await task
        assert cancelled.is_set()
    finally:
        task.cancel()
        await asyncio.gather(task, return_exceptions=True)


def coordination(phase):
    return {
        "scope": "owned_request_pipeline_events",
        "phase": phase,
        "reason": None if phase == "no_owned_reservation" else "native_job_active",
        "retryable": phase != "no_owned_reservation",
        "recovery_action": None,
        "completion_requires": "matching_pipeline_finish_and_editor_quiescence",
    }


@pytest.fixture
def summary_peer(monkeypatch):
    peer = SimpleNamespace(
        now=0.0,
        commands=[],
        outcomes=["success"],
        coordination=["no_owned_reservation"],
        states=[(True, "idle")],
        change_job=lambda job: job,
        native_success=True,
        cancelled=asyncio.Event(),
    )

    async def advance(seconds):
        peer.now += seconds

    async def state(_):
        ready, phase = peer.states[0]
        if len(peer.states) > 1:
            peer.states.pop(0)
        return {
            "success": True,
            "data": {
                "activity": {"phase": phase},
                "advice": {
                    "ready_for_tools": ready,
                    "blocking_reasons": [] if ready else [phase],
                    "warnings": [],
                },
            },
        }

    async def send(_sender, _instance, command, params, **options):
        peer.commands.append(command)
        if command == "refresh_unity":
            assert options == {"retry_on_reload": False, "_deadline": ANY}
            peer.compile_id = params.get("compile_id")
            job = native_job(peer.compile_id, "unknown") if peer.compile_id else None
            if job is not None:
                job.update(state="running", collection_complete=False, finished_at_unix_ms=None)
                job = peer.change_job(job)
            return {
                "success": peer.native_success,
                "error": None if peer.native_success else "tests_running",
                "data": {
                    "compilation": job,
                    "refresh_triggered": peer.native_success,
                    "compile_requested": peer.compile_id is not None,
                    "compilation_trigger": "request",
                    "compilation_goal_satisfied": getattr(peer, "native_goal", False),
                    "compile_started": True,
                    "native_coordination": coordination("started"),
                    "resulting_state": "compiling",
                    "hint": "If Unity enters compilation/domain reload, poll editor/state.",
                },
            }
        assert command == "get_compile_job"
        assert params == {"compile_id": peer.compile_id}
        outcome = peer.outcomes.pop(0)
        if outcome == "blocked":
            try:
                await asyncio.Future()
            finally:
                peer.cancelled.set()
        if outcome == "unavailable":
            return {"success": False, "error": "temporarily unavailable"}
        job = peer.change_job(native_job(peer.compile_id, outcome))
        return {
            "success": True,
            "data": job,
            "native_coordination": coordination(peer.coordination.pop(0)),
        }

    monkeypatch.setattr(refresh, "_in_pytest", lambda: False)
    monkeypatch.setattr(refresh, "time", SimpleNamespace(monotonic=lambda: peer.now))
    monkeypatch.setattr(
        refresh, "asyncio", SimpleNamespace(sleep=advance, wait_for=asyncio.wait_for)
    )
    monkeypatch.setattr(
        refresh,
        "get_unity_instance_from_context",
        AsyncMock(return_value="Retest@1234567890abcdef"),
    )
    monkeypatch.setattr(
        refresh, "external_changes_scanner", SimpleNamespace(capture_dirty_state=lambda _: None)
    )
    monkeypatch.setattr(refresh.unity_transport, "send_with_unity_instance", send)
    peer.state_reader = AsyncMock(side_effect=state)
    monkeypatch.setattr(refresh.editor_state, "get_editor_state_authoritative", peer.state_reader)
    return peer


@pytest.mark.asyncio
@pytest.mark.parametrize("outcome", ["success", "failed", "unknown", "no_assemblies"])
async def test_ready_refresh_reconciles_initial_summaries(summary_peer, outcome):
    if outcome == "no_assemblies":
        outcome = "unknown"
        summary_peer.change_job = lambda job: {**job, "assembly_count": 0}
    summary_peer.outcomes = [outcome]
    result = await refresh.refresh_unity(None, compile="request", timeout_seconds=5)

    assert result.success
    assert result.data["resulting_state"] == "idle"
    assert result.data["compilation_goal_satisfied"] is True
    assert result.data["compilation"]["outcome"] == outcome
    assert result.data["readiness"]["ready"] is True
    assert result.data["source_revision_confirmed"] is False
    assert result.data["native_coordination"] == coordination("no_owned_reservation")
    assert result.data["native_coordination"] == result.data["compilation"]["native_coordination"]
    assert "poll" not in result.data["hint"].lower()
    assert result.data["refresh_triggered"] and result.data["compile_requested"]
    assert result.data["compile_started"] and result.data["compilation_trigger"] == "request"
    assert summary_peer.commands == ["refresh_unity", "get_compile_job"]


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "change",
    [
        {"state": "requested", "started_at_unix_ms": None},
        {"attribution": "ambiguous", "candidate_generations": [3, 4]},
        {"attribution": "unconfirmed"},
        {"session_id": None},
        {"generation": None},
        {"candidate_generations": []},
        {"requested_at_unix_ms": 4},
    ],
)
async def test_ready_editor_does_not_invent_a_matching_compile_cycle(summary_peer, change):
    summary_peer.outcomes = ["unknown"]
    summary_peer.change_job = lambda job: {**job, **change}
    result = await refresh.refresh_unity(None, compile="request", timeout_seconds=5)

    assert result.success and result.data["readiness"]["ready"]
    assert result.data["compilation_goal_satisfied"] is False
    assert result.data["compilation"]["outcome"] == "unknown"
    assert result.data["source_revision_confirmed"] is False


@pytest.mark.asyncio
@pytest.mark.parametrize("available", [True, False])
async def test_ready_transition_reobserves_finished_job_coordination(summary_peer, available):
    summary_peer.states = [(False, "domain_reload"), (True, "idle")]
    summary_peer.outcomes = ["success", "success" if available else "unavailable"]
    summary_peer.coordination = ["finished", "no_owned_reservation"]
    result = await refresh.refresh_unity(None, compile="request", timeout_seconds=5)

    assert summary_peer.commands == ["refresh_unity", "get_compile_job", "get_compile_job"]
    assert result.success and result.data["resulting_state"] == "idle"
    assert result.data["compilation"]["outcome"] == "success"
    assert result.data["compilation_goal_satisfied"] is True
    assert result.data["native_coordination"] == coordination(
        "no_owned_reservation" if available else "finished"
    )
    if not available:
        assert result.data["compilation_observation_error"] == "observation_unavailable"
        assert result.data["compilation_observation_age_seconds"] == 0.25
    assert summary_peer.now == 0.25


@pytest.mark.asyncio
async def test_final_compile_observation_timeout_preserves_already_observed_readiness(summary_peer):
    summary_peer.states = [(False, "domain_reload"), (True, "idle")]
    summary_peer.outcomes = ["success", "blocked"]
    summary_peer.coordination = ["finished"]
    result = await refresh.refresh_unity(None, compile="request", timeout_seconds=1)

    assert result.success and result.data["readiness"]["ready"]
    assert result.data["resulting_state"] == "idle"
    assert result.data["compilation"]["outcome"] == "success"
    assert result.data["native_coordination"] == coordination("finished")
    assert result.data["compilation_observation_error"] == "observation_unavailable"
    assert summary_peer.cancelled.is_set()
    assert summary_peer.commands == ["refresh_unity", "get_compile_job", "get_compile_job"]


@pytest.mark.asyncio
@pytest.mark.parametrize("phase", ["idle", "playmode"])
async def test_asset_refresh_summary_uses_observed_editor_phase(summary_peer, phase):
    summary_peer.states = [(True, phase)]
    result = await refresh.refresh_unity(None, compile="none", timeout_seconds=5)
    assert result.success and result.data["resulting_state"] == phase
    assert summary_peer.commands == ["refresh_unity"]
    assert "poll" not in result.data["hint"].lower()


@pytest.mark.asyncio
async def test_timeout_summary_keeps_latest_editor_barrier(summary_peer):
    summary_peer.states = [(False, "asset_import")]
    result = await refresh.refresh_unity(None, compile="request", timeout_seconds=1)
    assert not result.success and result.data["timeout"]
    assert result.data["resulting_state"] == "asset_import"
    assert result.data["compilation_goal_satisfied"] is True
    assert result.data["compilation"]["outcome"] == "success"
    assert result.data["readiness"]["blocking_reasons"] == ["asset_import"]
    assert summary_peer.commands == ["refresh_unity", "get_compile_job"]
    assert summary_peer.now == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("native_success", [True, False])
async def test_nonwaiting_or_rejected_refresh_does_not_invent_ready_state(
    summary_peer, native_success
):
    summary_peer.native_success = native_success
    result = await refresh.refresh_unity(
        None, compile="request", wait_for_ready=not native_success, timeout_seconds=5
    )
    assert result.success is native_success
    assert result.data["resulting_state"] == "compiling"
    assert "readiness" not in result.data
    assert "poll" in result.data["hint"]
    assert summary_peer.commands == ["refresh_unity"]
    summary_peer.state_reader.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("compile", ["none", "request"])
@pytest.mark.parametrize("reason", ["command_not_dispatched", "command_resume_capacity"])
async def test_refusal_wins_over_disconnect_text_for_refresh_and_mutations(
    monkeypatch, summary_peer, compile, reason
):
    refusal = {
        "success": False,
        "error": "Plugin disconnected before dispatch (timeout)",
        "data": {"reason": reason, "execution": "not_started"},
    }
    send = AsyncMock(return_value=refusal)
    verify = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(refresh.unity_transport, "send_with_unity_instance", send)
    result = await refresh.refresh_unity(None, compile=compile, timeout_seconds=1)
    assert not result.success
    assert result.data["reason"] == reason
    for command in ("manage_script", "apply_text_edits", "script_apply_edits"):
        response = await refresh._send_mutation(
            None, None, command, {}, verify_after_disconnect=verify
        )
        assert response == refusal
    verify.assert_not_awaited()
    summary_peer.state_reader.assert_not_awaited()
    assert send.await_count == 4


@pytest.mark.asyncio
@pytest.mark.parametrize("resume", ["unknown", "unavailable", None])
async def test_interrupted_resume_keeps_same_job_without_claiming_dispatch(
    monkeypatch, summary_peer, resume
):
    response = {
        "success": False,
        "error": "Original command result is unavailable",
        "data": {"reason": "outcome_unknown", "native_resume_state": resume},
    }
    if resume is None:
        response["data"] = {"reason": "outcome_unknown", "cause": "resume_target_changed"}
    send = AsyncMock(return_value=response)
    monkeypatch.setattr(refresh.unity_transport, "send_with_unity_instance", send)
    result = await refresh.refresh_unity(None, compile="request", timeout_seconds=1)
    assert not result.success
    assert result.data["compilation"]["reason"] == "observation_unavailable"
    assert (
        result.data["follow_up"]["next_call"]["arguments"]["compile_id"]
        == send.await_args.args[3]["compile_id"]
    )
    send.assert_awaited_once()


@pytest.mark.asyncio
@pytest.mark.parametrize("wait", [False, True])
@pytest.mark.parametrize(
    "case",
    [
        "matching",
        "absent",
        "other_job",
        "other_editor",
        "conflicting_target",
        "not_started",
        "busy",
        "preexisting",
        "recovery",
        "verified",
        "unknown",
        "unknown_handler",
        "dispatch_unknown",
        "dispatch_unknown_handler",
    ],
)
async def test_dispatch_classification_precedes_any_compile_evidence(
    summary_peer, monkeypatch, wait, case
):
    from transport.native_arbitration import VerifiedNotDispatched

    reason = {
        "busy": "native_job_active",
        "preexisting": "preexisting_compile",
        "recovery": "recovery_required",
        "unknown": "outcome_unknown",
    }.get(case, "rejected")

    async def reject(_sender, instance, command, params, **options):
        assert command == "refresh_unity"
        data = {
            "reason": reason,
            "compilation_goal_satisfied": True,
            "source_revision_confirmed": True,
            "follow_up": {"next_call": {"tool": "get_compile_job", "arguments": {}}},
        }
        reply = {"success": False, "error": "rejected", "data": data}
        if case != "absent":
            job_id = "d" * 32 if case == "other_job" else params["compile_id"]
            data["compilation"] = native_job(job_id, "success")
            data["editor_target"] = {"instance": instance, "generation": "3" * 32}
        if case == "other_editor":
            data["editor_target"] = FOREIGN
        if case == "conflicting_target":
            reply["editor_target"] = {"instance": instance, "generation": "7" * 32}
        if case in {"busy", "preexisting", "recovery"}:
            data.update(compile_requested=False, refresh_triggered=False)
        elif case == "not_started":
            data["execution"] = "not_started"
        elif case == "verified":
            return VerifiedNotDispatched(reply)
        elif case == "unknown_handler":
            reply["reason"] = "outcome_unknown"
        elif case in {"dispatch_unknown", "dispatch_unknown_handler"}:
            (reply if case.endswith("_handler") else data)["dispatch"] = "unknown"
        elif case != "unknown":
            data["dispatch"] = "not_dispatched"
        return reply

    send = AsyncMock(side_effect=reject)
    monkeypatch.setattr(refresh.unity_transport, "send_with_unity_instance", send)
    result = await refresh.refresh_unity(
        None, compile="request", wait_for_ready=wait, timeout_seconds=5
    )
    send.assert_awaited_once()
    summary_peer.state_reader.assert_not_awaited()
    assert not result.success and result.error == "rejected"
    data = result.data
    uncertain = "unknown" in case
    assert data["reason"] == ("outcome_unknown" if uncertain else reason)
    assert data["compilation_goal_satisfied"] is data["source_revision_confirmed"] is False
    assert data["compilation"]["outcome"] == "unknown"
    assert data["compilation_observation_age_seconds"] is None
    assert data["last_successful_compilation"] is None
    if uncertain:
        assert data["compilation"]["reason"] == "observation_unavailable"
        assert data["follow_up"]["action"] == "poll_same_job"
        assert data["follow_up"]["next_call"]["arguments"] == {
            "compile_id": send.await_args.args[3]["compile_id"],
            "unity_instance": send.await_args.args[1],
        }
    else:
        assert data["compilation"]["reason"] == "not_dispatched"
        if case == "recovery":
            assert data["follow_up"] == {"action": "inspect_native_recovery"}
        else:
            assert "follow_up" not in data


@pytest.mark.asyncio
@pytest.mark.parametrize("wait", [False, True])
@pytest.mark.parametrize("success", [False, True])
async def test_mcp_dispatch_refusal_cannot_return_a_successful_compilation(
    monkeypatch, routed_refresh, wait, success
):
    from fastmcp import Client

    async def refuse(_fn, instance, command, params, **kwargs):
        assert command == "refresh_unity"
        return {
            "success": success,
            "error": "rejected",
            "data": {
                "dispatch": "not_dispatched",
                "compilation": native_job(params["compile_id"], "success"),
            },
        }

    instances = [SimpleNamespace(id=INSTANCE, hash="b" * 16, port=6400)]
    monkeypatch.setattr(
        routed_refresh.middleware, "_discover_instances", AsyncMock(return_value=instances)
    )
    routed_refresh.send.side_effect = refuse
    async with Client(routed_refresh.server) as client:
        result = await client.call_tool(
            "refresh_unity",
            {
                "unity_instance": "bbb",
                "compile": "request",
                "wait_for_ready": wait,
                "timeout_seconds": 5,
            },
            raise_on_error=False,
        )
    assert result.structured_content is not None, result.content
    payload = result.structured_content.get("result", result.structured_content)
    assert not payload["success"] and payload["error"] == "rejected"
    assert payload["data"]["dispatch"] == "not_dispatched"
    assert payload["data"]["compilation_goal_satisfied"] is False
    assert "follow_up" not in payload["data"]
    routed_refresh.send.assert_awaited_once()


@pytest.mark.asyncio
@pytest.mark.parametrize("transport", ["http", "stdio"])
@pytest.mark.parametrize("wait", [False, True])
@pytest.mark.parametrize(
    "marker",
    [
        "outer",
        "outer_data",
        "inner",
        "inner_data",
        "error",
        "unknown",
        "confirmed",
        "error_refusal",
        "negative_outer",
        "unknown_dispatch",
        "negative_unknown_outer",
        "negative_unknown_outer_data",
        "negative_unknown_inner",
        "negative_unknown_inner_data",
        "failed_delivery_pending",
        "failed_delivery_error",
        "failed_delivery_status",
        "failed_delivery_flag",
        "failed_delivery_handler_pending",
        "failed_delivery_handler_flag",
        "failed_delivery_handler_status",
        "negative_delivered",
    ],
)
async def test_refresh_dispatch_survives_transport_unwrap(
    monkeypatch, reply_connection, transport, wait, marker
):
    from transport.native_arbitration import claim_dispatch

    compile_id = "c" * 32
    data = {"compilation": native_job(compile_id, "success")}
    handler = {"success": True, "data": data}
    raw = {"status": "success", "result": handler}
    if marker == "error":
        raw["isError"] = True
    elif marker == "error_refusal":
        raw.update(status="error", dispatch="not_dispatched", reason="refused_at_source")
    elif marker == "negative_outer":
        raw["success"] = False
    elif marker == "unknown_dispatch":
        raw["dispatch"] = "unknown"
    elif marker == "unknown":
        data["reason"] = "outcome_unknown"
    elif marker.startswith("failed_delivery_") or marker == "negative_delivered":
        handler.update(success=False, error="rejected")
        frame = handler if "_handler_" in marker else raw
        frame.update(
            {
                "failed_delivery_pending": {"_mcp_status": "pending"},
                "failed_delivery_error": {"error": "bad delivery"},
                "failed_delivery_status": {"status": "error"},
                "failed_delivery_flag": {"isError": True},
                "failed_delivery_handler_pending": {"_mcp_status": "pending"},
                "failed_delivery_handler_flag": {"isError": True},
                "failed_delivery_handler_status": {"status": "error"},
                "negative_delivered": {},
            }[marker]
        )
    elif marker.startswith("negative_unknown_"):
        handler.update(success=False, error="rejected")
        frame = raw if "outer" in marker else handler
        if marker.endswith("_data"):
            frame = frame.setdefault("data", {})
        frame["dispatch"] = "unknown"
    elif marker != "confirmed":
        frame = raw if marker.startswith("outer") else handler
        if marker.endswith("_data"):
            frame = frame.setdefault("data", {})
        frame.update(dispatch="not_dispatched", reason="refused_at_source")
    saved = json.dumps(raw)
    monkeypatch.setattr(
        refresh, "uuid", SimpleNamespace(uuid4=lambda: SimpleNamespace(hex=compile_id))
    )
    monkeypatch.setattr(
        refresh, "get_unity_instance_from_context", AsyncMock(return_value=INSTANCE)
    )
    monkeypatch.setattr(refresh.unity_transport, "_is_http_transport", lambda: transport == "http")
    ready = AsyncMock(return_value=(True, None))
    poll = AsyncMock(return_value=native_job(compile_id, "success"))
    monkeypatch.setattr(refresh, "wait_for_editor_ready", ready)
    monkeypatch.setattr(refresh, "read_compile_job", poll)
    if transport == "http":

        async def peer(instance, command, params, **kwargs):
            assert instance == INSTANCE and command == "refresh_unity"
            assert claim_dispatch(command)
            return raw

        send = AsyncMock(side_effect=peer)
        monkeypatch.setattr(refresh.unity_transport.PluginHub, "send_command_for_instance", send)
    else:
        conn, sock = reply_connection(saved.encode())
        conn.instance_id = INSTANCE
        monkeypatch.setattr(refresh._legacy_conn, "_unity_connection_pool", None)
        monkeypatch.setattr(
            refresh._legacy_conn, "_select_connection", AsyncMock(return_value=conn)
        )
    result = await refresh.refresh_unity(
        None, compile="request", wait_for_ready=wait, timeout_seconds=5
    )
    if transport == "http":
        send.assert_awaited_once()
        assert json.dumps(raw) == saved
    else:
        assert len(sock.sent) == 2, result
    confirmed = marker == "confirmed"
    assert result.success is confirmed
    observed = confirmed or marker == "negative_delivered"
    assert result.data["compilation_goal_satisfied"] is observed
    assert result.data["compilation"]["compile_id"] == compile_id
    assert ready.await_count == poll.await_count == int(wait and confirmed)
    if observed:
        assert result.data["follow_up"]["action"] == "verify_source_freshness"
    elif marker.startswith(("negative_unknown_", "failed_delivery_")) or marker in {
        "error",
        "unknown",
        "negative_outer",
        "unknown_dispatch",
    }:
        assert result.data["reason"] == "outcome_unknown"
        assert result.data["follow_up"]["action"] == "poll_same_job"
    else:
        assert result.data["reason"] == "refused_at_source"
        assert result.data["dispatch"] == "not_dispatched"
        assert "follow_up" not in result.data


@pytest.mark.parametrize("wrapped", [False, True])
def test_compile_projection_cannot_revive_unknown_delivery_on_replay(wrapped):
    from services.compile_projection import project_compile_response

    params = {"compile": "request", "compile_id": "c" * 32}
    reply = {
        "success": True,
        "data": {"compilation": native_job(params["compile_id"], "success")},
    }
    if wrapped:
        reply = {"status": "success", "result": reply, "data": {}}
    reply["data"]["reason"] = "outcome_unknown"
    for _ in range(2):
        reply = project_compile_response(reply, params, INSTANCE)
        assert reply["success"] is False
        data = reply["data"]
        assert data["reason"] == "outcome_unknown"
        assert data["compilation_goal_satisfied"] is False
        assert data["compilation"]["outcome"] == "unknown"
        assert data["follow_up"]["next_call"]["arguments"] == {
            "compile_id": params["compile_id"],
            "unity_instance": INSTANCE,
        }


@pytest.mark.asyncio
@pytest.mark.parametrize("replacement", ["same", "missing", "other", "rejected"])
async def test_bound_refresh_checks_original_owner_before_acknowledging(
    monkeypatch, summary_peer, replacement
):
    from unittest.mock import Mock
    from services.resources import editor_state

    target = {"instance": "Retest@1234567890abcdef", "generation": "a" * 32}
    scanner = Mock()
    monkeypatch.setattr(refresh, "external_changes_scanner", scanner)
    monkeypatch.setattr(editor_state, "get_editor_state_authoritative", _bound_state_read)
    commands = []

    async def send(_sender, instance, command, params, **kwargs):
        commands.append((command, instance, params))
        if command == "refresh_unity":
            return {"success": True, "data": {"editor_target": target, "refresh_triggered": True}}
        if replacement == "rejected":
            return {"success": False, "error": "editor_generation_mismatch"}
        data = {"sequence": 1}
        if replacement != "missing":
            data["editor_target"] = (
                target if replacement == "same" else {**target, "generation": "b" * 32}
            )
        return {"success": True, "data": data}

    monkeypatch.setattr(refresh.unity_transport, "send_with_unity_instance", send)
    monkeypatch.setattr(
        editor_state, "get_unity_instance_from_context", AsyncMock(return_value=target["instance"])
    )
    result = await refresh.refresh_unity(None, timeout_seconds=2)
    assert result.success is (replacement == "same")
    assert scanner.clear_dirty.call_count == int(replacement == "same")
    assert commands[1:] == [
        (
            "get_editor_state",
            target["instance"],
            {"expected_editor_generation": target["generation"]},
        )
    ]
    if not result.success:
        assert result.error == "refresh_editor_identity_unverified"


_bound_state_read = refresh.editor_state.get_editor_state_authoritative


@pytest.mark.asyncio
async def test_interrupted_before_native_dispatch_inspects_only_original_job(monkeypatch):
    from services.tools import get_compile_job as status

    compile_id = "b" * 32
    job = status.unknown_compile_job(compile_id, "interrupted_before_native_dispatch")
    send = AsyncMock(return_value={"success": True, "data": job})
    monkeypatch.setattr(
        status, "get_unity_instance_from_context", AsyncMock(return_value="Fixture@one")
    )
    monkeypatch.setattr(status.unity_transport, "send_with_unity_instance", send)
    observed = await status.get_compile_job(None, compile_id)
    assert observed.data["outcome"] == "unknown"
    assert observed.follow_up == {
        "action": "inspect_source_and_compilation",
        "next_call": {
            "tool": "get_compile_job",
            "arguments": {
                "compile_id": compile_id,
                "unity_instance": "Fixture@one",
                "observe_source": True,
            },
        },
    }
    send.assert_awaited_once()
    assert send.await_args.args[2] == "get_compile_job"


@pytest.mark.asyncio
@pytest.mark.parametrize("completed", [True, False])
async def test_mcp_result_loss_keeps_job_and_delivery_classification(
    monkeypatch, summary_peer, completed
):
    from transport.command_resume import completed_delivery_error

    response = (
        completed_delivery_error("refresh_unity", "result_capacity")
        if completed
        else {
            "success": False,
            "error": "Result capacity exceeded",
            "data": {"reason": "result_capacity", "dispatch": "dispatched", "outcome": "unknown"},
        }
    )
    send = AsyncMock(return_value=response)
    monkeypatch.setattr(refresh.unity_transport, "send_with_unity_instance", send)
    result = await refresh.refresh_unity(None, compile="request", timeout_seconds=1)
    assert not result.success and result.data["reason"] == "result_capacity"
    assert (
        result.data["follow_up"]["next_call"]["arguments"]["compile_id"]
        == send.await_args.args[3]["compile_id"]
    )
    send.assert_awaited_once()
    summary_peer.state_reader.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("wait", [False, True])
async def test_unrelated_job_cannot_confirm_peer_goal(summary_peer, wait):
    summary_peer.native_goal = True
    summary_peer.change_job = lambda job: native_job("a" * 32, "success")
    summary_peer.outcomes = ["success"] * 10
    data = (
        await refresh.refresh_unity(None, compile="request", wait_for_ready=wait, timeout_seconds=5)
    ).data
    assert data["compilation"]["reason"] == "job_identity_mismatch"
    assert data["compilation_goal_satisfied"] is False
    assert data["source_revision_confirmed"] is False


@pytest.mark.parametrize("actual", ["a" * 32, "b" * 32, None])
@pytest.mark.parametrize("requested", [False, True])
def test_batch_refresh_matches_requested_job(actual, requested):
    from services.batch_member_checks import check_batch_members

    result = {"compilation_goal_satisfied": True}
    if actual:
        result["compilation"] = native_job(actual, "success")
    reply = {
        "success": True,
        "data": {
            "results": [
                {
                    "tool": "refresh_unity",
                    "callSucceeded": True,
                    "result": {"success": True, "data": result},
                }
            ]
        },
    }
    params = {"compile_id": "a" * 32}
    if requested:
        params["compile"] = "request"
    check_batch_members(reply, [{"tool": "refresh_unity", "params": params}])
    assert result["compilation_goal_satisfied"] is (requested and actual == "a" * 32)


INSTANCE = "Fixture@" + "b" * 16
EDITOR = {"instance": INSTANCE, "generation": "3" * 32}
FOREIGN = {"instance": "Other@" + "d" * 16, "generation": "3" * 32}


@pytest.mark.parametrize("indexed", [False, True])
@pytest.mark.parametrize("case", ["matching", "foreign", "generation", "malformed", "outer"])
def test_batch_compile_is_bound_to_original_editor(indexed, case):
    from services.batch_member_checks import check_batch_members, check_raw_batch

    requested = "a" * 32
    params = {"compile_id": requested, "compile": "Request"}
    tool = "refresh_unity" if indexed else "REFRESH_UNITY"
    commands = [{"tool": tool, "params": params}]
    data = {
        "compilation": native_job(requested, "success"),
        "compilation_goal_satisfied": True,
        "source_revision_confirmed": True,
        "editor_target": {"foreign": FOREIGN, "malformed": None}.get(case, EDITOR),
        "follow_up": {"next_call": {"arguments": {"unity_instance": FOREIGN["instance"]}}},
    }
    member = {"tool": tool, "callSucceeded": True, "result": {"success": True, "data": data}}
    if case == "generation":
        member["editor_target"] = {**EDITOR, "generation": "5" * 32}
    batch = {"success": True, "data": {"results": [member]}}
    outer = {"status": "success", "result": batch}
    if case == "outer":
        (batch if indexed else outer)["unity_instance"] = FOREIGN["instance"]
    if indexed:
        batch["data"]["outcomes"] = [{"index": 0, "tool": tool, "state": "succeeded"}]
        check_batch_members(batch, commands, INSTANCE)
    else:
        check_raw_batch(outer, {"commands": commands}, INSTANCE)
    projected = member["result"]["data"]
    assert projected["compilation_goal_satisfied"] is (case == "matching")
    assert projected["source_revision_confirmed"] is False
    assert projected["compilation"]["outcome"] == ("success" if case == "matching" else "unknown")
    arguments = projected["follow_up"]["next_call"]["arguments"]
    assert arguments["compile_id"] == requested
    assert arguments["unity_instance"] == INSTANCE


@pytest.mark.asyncio
@pytest.mark.parametrize("wait", [False, True])
@pytest.mark.parametrize("case", ["matching", "foreign", "generation", "malformed", "outer"])
async def test_refresh_compile_is_bound_before_any_wait(monkeypatch, wait, case):
    calls = []

    async def send(_sender, instance, command, params, **options):
        calls.append((command, instance, params["compile_id"]))
        job = native_job(params["compile_id"], "success")
        if command == "get_compile_job":
            return {"success": True, "data": job}
        reply = {
            "success": True,
            "data": {
                "editor_target": {"foreign": FOREIGN, "malformed": None}.get(case, EDITOR),
                "compilation": job,
                "compilation_goal_satisfied": True,
            },
        }
        if case == "generation":
            reply["editor_target"] = {**EDITOR, "generation": "5" * 32}
        if case == "outer":
            reply["unity_instance"] = FOREIGN["instance"]
        return reply

    monkeypatch.setattr(
        refresh, "get_unity_instance_from_context", AsyncMock(return_value=INSTANCE)
    )
    monkeypatch.setattr(refresh.unity_transport, "send_with_unity_instance", send)
    result = await refresh.refresh_unity(None, compile="request", wait_for_ready=wait)
    matching = case == "matching"
    assert result.data["compilation_goal_satisfied"] is matching
    assert result.data["source_revision_confirmed"] is False
    assert result.data["compilation"]["outcome"] == ("success" if matching else "unknown")
    assert result.success is matching
    if not matching:
        assert result.error == "refresh_editor_identity_unverified"
        assert result.data["follow_up"]["action"] == "poll_same_job"
    arguments = result.data["follow_up"]["next_call"]["arguments"]
    assert arguments["compile_id"] == calls[0][2]
    assert arguments["unity_instance"] == INSTANCE
    assert [call[0] for call in calls] == ["refresh_unity"] + ["get_compile_job"] * (
        wait and matching
    )

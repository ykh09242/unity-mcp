"""Native command acknowledgement must not terminate an active operation wait."""

import asyncio
import json
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest
from fastmcp import Client, FastMCP

from services.tools import wait_for_operation as wait_module

JOB_ID = "a" * 32


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "change",
    [
        {"job_id": "b" * 32},
        {"job_id": None},
        {"ambiguous": True},
        {"observation_lost": True},
        {"released": 1},
        {"version": True},
        {"termination": "cleanup_pending"},
        {"final_witness": False},
        "no_owner",
        "malformed",
    ],
)
async def test_test_release_requires_consistent_native_control(monkeypatch, change):
    from services import job_completion
    from services.tools import cancel_test_job as cancel
    from services.tools import run_tests as jobs
    from services.tools import test_job_wait
    from tests.test_verification_reports import native_result

    target = wait_module.ObservationTarget("Fixture@owned", None, "one", None)
    send = AsyncMock()
    monkeypatch.setattr(jobs.config, "transport_mode", "stdio")
    monkeypatch.setattr(jobs.config, "http_remote_hosted", False)
    monkeypatch.setattr(jobs.unity_transport, "send_job_observation", send)
    monkeypatch.setattr(
        jobs, "get_unity_instance_from_context", AsyncMock(return_value=target.instance)
    )
    monkeypatch.setattr(
        test_job_wait, "get_authenticated_stdio_generation", AsyncMock(return_value="one")
    )
    monkeypatch.setattr(wait_module, "capture_target", AsyncMock(return_value=target))
    monkeypatch.setattr(job_completion, "capture_target", wait_module.capture_target)
    monkeypatch.setattr(wait_module, "fetch_status", send)
    monkeypatch.setattr(
        cancel, "get_unity_instance_from_context", AsyncMock(return_value=target.instance)
    )
    cancel_send = AsyncMock(
        return_value={
            "success": True,
            "data": {"job_id": JOB_ID, "status": "running", "native_control": {"released": False}},
        }
    )
    monkeypatch.setattr(cancel, "send_with_unity_instance", cancel_send)
    ctx = SimpleNamespace(get_state=AsyncMock(return_value=None))
    data = native_result()
    # Public test-result models require a complete result object when supplied.
    data.pop("result")
    if change == "no_owner":
        del data["native_control"]["job_id"]
    elif change == "malformed":
        data["native_control"] = "released"
    else:
        data["native_control"].update(change)
    send.return_value = {"success": True, "data": data}
    assert not (await wait_module.wait_for_operation(ctx, "test", JOB_ID, 0))["success"]
    for timeout in (0, 1):
        assert not (await jobs.get_test_job(ctx, JOB_ID, wait_timeout=timeout)).success
    cancelled = await cancel.cancel_test_job(ctx, JOB_ID, wait_timeout=1)
    assert cancelled.success and cancelled.data.completion["complete"] is False
    cancel_send.assert_awaited_once()
    assert send.await_count == 4
    data["native_control"] = native_result()["native_control"]
    assert (await wait_module.wait_for_operation(ctx, "test", JOB_ID, 0))["data"]["terminal"]
    assert (
        await jobs.get_test_job(ctx, JOB_ID, wait_timeout=1)
    ).data.native_cleanup_pending is False
    assert send.await_count == 6


def test_inconclusive_test_observation_is_terminal_after_native_cleanup():
    counts = {"total": 2, "passed": 1, "inconclusive": 1}
    data = {"job_id": JOB_ID, "status": "inconclusive", "result": {"summary": counts}}
    for released in (False, True):
        data["native_control"] = {"released": released}
        result = wait_module.project_observation("test", JOB_ID, {"success": True, "data": data})
        assert result["data"]["terminal"] is released
        if released:
            assert result["data"]["summary"]["counts"] == counts


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["2026-07-28", "legacy"])
async def test_test_job_status_and_wait_preserve_native_recovery(monkeypatch, mode):
    from services.tools import run_tests as jobs

    target = wait_module.ObservationTarget("Fixture@owned", None, "one", None)
    send = AsyncMock()
    monkeypatch.setattr(jobs.unity_transport, "send_job_observation", send)
    monkeypatch.setattr(jobs, "get_unity_instance_from_context", AsyncMock(return_value=None))
    monkeypatch.setattr(wait_module, "capture_target", AsyncMock(return_value=target))
    monkeypatch.setattr(wait_module, "fetch_status", send)
    app = FastMCP("test-job-recovery")
    app.tool(jobs.get_test_job)
    app.tool(wait_module.wait_for_operation)
    counts = {
        "total": 1,
        "passed": 0,
        "failed": 1,
        "skipped": 0,
        "durationSeconds": 1,
        "resultState": "Failed",
    }
    cases = [
        ("running", False, None, None, "running"),
        ("failed", False, None, None, "finalizing"),
        ("failed", True, None, None, "terminal"),
        ("failed", False, "recoverable", "test_final_witness_pending", "finalizing"),
        ("failed", False, "restart_required", "test_ownership_evidence_lost", "recovery_required"),
        (
            "running",
            False,
            "restart_required",
            "test_callback_attribution_ambiguous",
            "recovery_required",
        ),
        ("failed", False, "unknown", "test_native_observer_unavailable", "recovery_required"),
    ]
    async with Client(app, mode=mode) as client:
        for status, released, recovery_mode, reason, phase in cases:
            data = {"job_id": JOB_ID, "status": status, "native_control": {"released": released}}
            if status == "failed":
                data["result"] = {"mode": "EditMode", "summary": counts}
            if recovery_mode:
                data["recovery"] = {
                    "source": "tests",
                    "phase": "native_cleanup",
                    "job_id": JOB_ID,
                    "reason": reason,
                    "mode": recovery_mode,
                    "message": "Native recovery evidence.",
                }
                data["recovery_action"] = {
                    "recoverable": "wait_for_test_cleanup",
                    "unknown": "inspect_native_work",
                    "restart_required": "inspect_native_work_then_restart_editor",
                }[recovery_mode]
            requires_inspection = phase == "recovery_required"
            args = {"job_id": JOB_ID, "wait_timeout": 30 if requires_inspection else 0}
            send.reset_mock()
            send.side_effect = [{"success": True, "data": data}, {"success": True, "data": data}]
            direct = await client.call_tool("get_test_job", args)
            common = await client.call_tool("wait_for_operation", {**args, "kind": "test"})
            direct = json.loads(direct.content[0].text)
            common = json.loads(common.content[0].text)["data"]
            assert send.await_count == 2
            assert direct["data"]["native_cleanup_pending"] is (phase == "finalizing")
            assert direct["data"].get("recovery") == data.get("recovery")
            assert common["phase"] == phase and common["terminal"] is (phase == "terminal")
            assert common["job"]["status"] == status
            if status == "failed":
                assert (
                    direct["data"]["result"]["summary"]
                    == common["job"]["result"]["summary"]
                    == counts
                )
            if requires_inspection:
                assert (
                    direct["hint"]
                    == data["recovery_action"]
                    == common["summary"]["recovery_action"]
                )
                assert common["summary"]["recovery"] == data["recovery"]
            elif phase == "finalizing":
                assert direct["hint"] == "wait_for_native_cleanup"


def envelope(kind, state, **evidence):
    """Use the raw HTTP reply shape returned by PluginHub.send_command."""
    return {
        "status": "success",
        "result": {
            "success": True,
            "data": {
                "job_id": JOB_ID,
                "result" if kind == "build" else "status": state,
                **evidence,
            },
        },
    }


@pytest.fixture
def native_status(monkeypatch):
    target = wait_module.ObservationTarget("Fixture@owned", "session", "one", None)
    monkeypatch.setattr(wait_module, "capture_target", AsyncMock(return_value=target))
    monkeypatch.setattr(wait_module, "POLL_INTERVAL", 0)
    monkeypatch.setattr(wait_module.config, "transport_mode", "http")
    identity = SimpleNamespace(generation="one", user_id=None)
    monkeypatch.setattr(wait_module.PluginHub, "_read_identity", AsyncMock(return_value=identity))
    send = AsyncMock()
    monkeypatch.setattr(wait_module.PluginHub, "send_command", send)
    return send


def assert_shared_poll_deadline(calls, command, started_at, timeout):
    deadlines = set()
    for call in calls:
        assert set(call.kwargs) == {"_expected_generation", "_budget"}
        assert call.kwargs["_expected_generation"] == "one"
        budget = call.kwargs["_budget"]
        assert budget.command == command
        deadlines.add(budget.expires_at)
    assert len(deadlines) == 1
    deadline = deadlines.pop()
    assert started_at + timeout <= deadline <= asyncio.get_running_loop().time() + timeout


@pytest.mark.asyncio
@pytest.mark.parametrize("availability", ["evicted", "missing", "corrupt", "available"])
async def test_wait_recovers_the_same_test_summary_when_its_failure_page_is_unavailable(
    native_status, availability
):
    counts = {"total": 1, "passed": 1}
    native_status.side_effect = [
        {
            "status": "success",
            "result": {
                "success": False,
                "error": "Test result page is unavailable or the cursor is invalid.",
            },
        },
        envelope("test", "succeeded", result={"summary": counts}, result_availability=availability),
    ]

    started_at = asyncio.get_running_loop().time()
    result = await wait_module.wait_for_operation(AsyncMock(), "test", JOB_ID, 1)

    assert result["data"]["terminal"] is True
    assert result["data"]["summary"] == {
        "counts": counts,
        "result_availability": availability,
        "result_page_available": False,
    }
    assert [call.args for call in native_status.await_args_list] == [
        (
            "session",
            "get_test_job",
            {"job_id": JOB_ID, "includeFailedTests": True, "page_size": 10},
        ),
        ("session", "get_test_job", {"job_id": JOB_ID}),
    ]
    assert_shared_poll_deadline(native_status.await_args_list, "get_test_job", started_at, 1)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "kind,active,terminal",
    [
        ("scenario", "running", "succeeded"),
        ("scenario", "running", "failed"),
        ("scenario", "running", "cancelled"),
        ("scenario", "running", "timed_out"),
        ("scenario", "running", "interrupted"),
        ("build", "building", "failed"),
        ("package", "running", "succeeded"),
    ],
)
async def test_wait_observes_native_job_when_command_envelope_succeeds(
    native_status, kind, active, terminal
):
    # Given: a successful HTTP status command first reports an active native job.
    native_status.side_effect = [envelope(kind, active), envelope(kind, terminal)]
    # When: the caller waits for the existing job.
    started_at = asyncio.get_running_loop().time()
    result = await wait_module.wait_for_operation(AsyncMock(), kind, JOB_ID, 15)
    # Then: the acknowledgement cannot finish the wait; only the native outcome does.
    assert result["success"] is True
    assert result["data"]["terminal"] is True
    assert result["data"]["job_status"] == terminal
    assert native_status.await_count == 2
    assert all(
        call.args
        == ("session", wait_module._COMMANDS[kind], {"action": "status", "job_id": JOB_ID})
        for call in native_status.await_args_list
    )
    assert_shared_poll_deadline(
        native_status.await_args_list, wait_module._COMMANDS[kind], started_at, 15
    )


@pytest.mark.asyncio
async def test_wait_preserves_background_starting_state_when_shared_budget_expires(
    monkeypatch, native_status
):
    # Given: the unfocused native Editor has not started Play before the original budget.
    native_status.return_value = envelope(
        "scenario", "running", phase="starting", is_focused=False, play_requested=False
    )
    monkeypatch.setattr(wait_module, "POLL_INTERVAL", 1)
    token = wait_module.test_job_wait_deadline.set(asyncio.get_running_loop().time() + 0.02)
    try:
        # When: this wait inherits the small remaining budget instead of starting a new one.
        result = await wait_module.wait_for_operation(AsyncMock(), "scenario", JOB_ID, 15)
    finally:
        wait_module.test_job_wait_deadline.reset(token)
    # Then: expiry retains honest progress and sends no cancellation, restart or focus command.
    assert result["data"]["wait_status"] == "expired"
    assert result["data"]["terminal"] is False
    assert result["data"]["job_status"] == "running"
    assert result["data"]["job"]["phase"] == "starting"
    assert result["data"]["job"]["is_focused"] is False
    native_status.assert_awaited_once()


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["2026-07-28", "legacy"])
async def test_sdk_wait_returns_job_outcome_when_http_command_succeeds(native_status, mode):
    # Given: both public SDK protocols receive the actual raw HTTP envelope.
    native_status.side_effect = [
        envelope("scenario", "running"),
        envelope("scenario", "running", phase="finalizing", runner_resources_released=False),
        envelope("scenario", "failed", runner_resources_released=True),
    ]
    app = FastMCP("operation-wait-envelope")
    app.tool(wait_module.wait_for_operation)
    # When: a public caller requests a bounded wait.
    async with Client(app, mode=mode) as client:
        reply = await client.call_tool(
            "wait_for_operation", {"kind": "scenario", "job_id": JOB_ID, "wait_timeout": 15}
        )
    # Then: the result contains the native failure after finalization, not command success.
    result = json.loads(reply.content[0].text)
    assert result["success"] is True
    assert result["data"]["terminal"] is True
    assert result["data"]["job_status"] == "failed"
    assert result["data"]["job"]["runner_resources_released"] is True
    assert native_status.await_count == 3


@pytest.mark.parametrize("kind", ["scenario", "package"])
def test_projection_preserves_unknown_state_when_http_command_succeeds(kind):
    # Given: successful observation cannot establish the native job outcome.
    native = envelope(kind, "unknown")
    # When: the common adapter projects the raw command envelope.
    result = wait_module.project_observation(kind, JOB_ID, native)
    # Then: unknown remains observable and cannot be promoted to terminal success.
    assert result["data"]["phase"] == "unknown"
    assert result["data"]["terminal"] is False
    assert result["data"]["job"] is native["result"]["data"]


def test_projection_rejects_foreign_job_when_http_command_succeeds():
    # Given: a successful status query contains evidence for another native job.
    native = envelope("scenario", "succeeded")
    native["result"]["data"]["job_id"] = "b" * 32
    # When: the common adapter checks the selected job identity.
    result = wait_module.project_observation("scenario", JOB_ID, native)
    # Then: the transport envelope cannot bypass the owner job identity check.
    assert result["success"] is False
    assert result["data"]["reason"] == "job_observation_identity_mismatch"


@pytest.mark.asyncio
async def test_target_capture_uses_remaining_wait_budget_when_identity_read_is_slow(
    monkeypatch, native_status
):
    # Given: identity capture outlives the remaining Tasks/fallback observation budget.
    completed = []

    async def slow_capture(_ctx, *, deadline):
        await asyncio.sleep(0.05)
        completed.append(True)
        return wait_module.ObservationTarget("Fixture@owned", "session", "one", None)

    monkeypatch.setattr(wait_module, "capture_target", slow_capture)
    token = wait_module.test_job_wait_deadline.set(asyncio.get_running_loop().time() + 0.01)
    try:
        # When: the caller observes an existing scenario with that inherited deadline.
        result = await wait_module.wait_for_operation(AsyncMock(), "scenario", JOB_ID, 15)
    finally:
        wait_module.test_job_wait_deadline.reset(token)
    # Then: capture consumes only the remaining budget and no native status request is sent.
    assert completed == []
    assert result["data"]["reason"] == "observation_wait_expired_before_status"
    native_status.assert_not_awaited()


@pytest.mark.asyncio
async def test_wait_stops_when_captured_generation_changes(native_status, monkeypatch):
    # Given: an active job belongs to the original authenticated Editor generation.
    native_status.return_value = envelope("scenario", "running")
    monkeypatch.setattr(
        wait_module.PluginHub,
        "_read_identity",
        AsyncMock(
            side_effect=[
                SimpleNamespace(generation="one", user_id=None),
                SimpleNamespace(generation="two", user_id=None),
            ]
        ),
    )
    # When: the next observation sees a replacement connection generation.
    result = await wait_module.wait_for_operation(AsyncMock(), "scenario", JOB_ID, 15)
    # Then: it cannot poll a new owner, restart the scenario, or report old work complete.
    assert result["success"] is False
    assert result["data"]["reason"] == "observation_generation_changed"
    native_status.assert_awaited_once()


@pytest.mark.asyncio
async def test_zero_wait_returns_one_nonterminal_observation_when_command_succeeds(native_status):
    # Given: a successful query reports an active scenario.
    native_status.return_value = envelope("scenario", "running")
    # When: the caller explicitly requests one observation without a completion wait.
    result = await wait_module.wait_for_operation(AsyncMock(), "scenario", JOB_ID, 0)
    # Then: one poll returns progress without implying completion.
    assert result["data"]["wait_status"] == "observed"
    assert result["data"]["terminal"] is False
    native_status.assert_awaited_once()


@pytest.mark.asyncio
@pytest.mark.parametrize("kind", list(wait_module._COMMANDS))
@pytest.mark.parametrize("when", ["before", "after", "queue", "lost_generation"])
async def test_status_disconnect_retains_only_the_requested_job(kind, when):
    from transport.command_dispatch import CommandNotDispatchedError

    command = wait_module._COMMANDS[kind]

    async def boundary():
        if when == "before":
            raise CommandNotDispatchedError("closed")
        reasons = {
            "after": {"reason": "outcome_unknown", "cause": "disconnected", "command": command},
            "queue": {"reason": "operation_target_changed", "dispatch": "not_dispatched"},
            "lost_generation": {"reason": "observation_generation_changed"},
        }
        return {"success": False, "data": reasons[when]}

    reply = await wait_module._job_read(kind, JOB_ID, boundary())
    assert not reply["success"]
    data = reply["data"]
    assert (data["job_id"], data["kind"], data["status_frame_dispatched"]) == (
        JOB_ID,
        kind,
        when == "after",
    )
    assert data["next_read"]["arguments"] == {"kind": kind, "job_id": JOB_ID, "wait_timeout": 0}


def test_test_observation_rejects_contradictory_outer_metadata():
    from services.tools.wait_for_operation import project_observation

    row = {"success": True, "data": {"job_id": "A", "status": "succeeded"}}
    for outer in ({"status": "error"}, {"status": "success", "_mcp_status": "pending"}):
        assert not project_observation("test", "A", {**outer, "result": row})["success"]
    assert project_observation("test", "A", {"status": "success", "result": row})["success"]

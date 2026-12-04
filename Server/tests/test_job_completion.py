from types import SimpleNamespace
from unittest.mock import AsyncMock, Mock

import pytest

import services.job_completion as module
from services.tools.run_tests import RunTestsStartResponse


@pytest.mark.asyncio
async def test_initial_wait_preserves_start_and_failed_job_outcomes(monkeypatch):
    response = RunTestsStartResponse(success=True, data={"job_id": "a" * 32, "status": "running"})
    target = object()

    async def observe(ctx, kind, job_id, wait_timeout):
        assert module.operation_wait_target.get() is target
        assert kind == "test" and job_id == "a" * 32 and wait_timeout == 5
        return {
            "success": True,
            "data": {
                "job_status": "failed",
                "terminal": True,
                "phase": "terminal",
                "wait_status": "observed",
                "summary": {"error": "assertion failed"},
            },
        }

    monkeypatch.setattr(module, "wait_for_operation", observe)
    monkeypatch.setattr(module, "authorize_remote_operation", AsyncMock())
    result = await module.complete_job(None, target, "test", response, 5)
    assert result.success is True
    assert result.data.status == "running"
    assert result.data.completion["status"] == "failed"
    assert result.data.completion["complete"] is True
    assert module.operation_wait_target.get() is None


@pytest.mark.asyncio
@pytest.mark.parametrize("target", [None, object()])
async def test_unavailable_observation_preserves_known_start(monkeypatch, target):
    response = {"success": True, "data": {"job_id": "a" * 32}}
    observe = AsyncMock(side_effect=RuntimeError("unavailable"))
    monkeypatch.setattr(module, "wait_for_operation", observe)
    monkeypatch.setattr(module, "authorize_remote_operation", AsyncMock())
    result = await module.complete_job(None, target, "build", response, 5)
    assert result["success"] is True
    assert result["data"]["job_id"] == "a" * 32
    assert result["data"]["completion"]["complete"] is False
    if target is None:
        observe.assert_not_awaited()


@pytest.mark.asyncio
async def test_default_does_not_capture_or_poll(monkeypatch):
    capture = AsyncMock()
    observe = AsyncMock()
    monkeypatch.setattr(module, "capture_target", capture)
    monkeypatch.setattr(module, "wait_for_operation", observe)
    assert await module.prepare_wait(None, 0) is None
    response = {"success": True, "data": {"job_id": "job"}}
    assert await module.complete_job(None, None, "build", response, 0) is response
    capture.assert_not_awaited()
    observe.assert_not_awaited()


@pytest.mark.asyncio
async def test_package_completion_returns_bounded_observed_source_flags(monkeypatch):
    target = object()
    clock = Mock()
    clock.time.return_value = 10.0
    from contextlib import nullcontext

    monkeypatch.setattr(
        module,
        "asyncio",
        SimpleNamespace(get_running_loop=lambda: clock, timeout_at=lambda _: nullcontext()),
    )

    def authorize(*args, **kwargs):
        clock.time.return_value = 12.0

    monkeypatch.setattr(module, "authorize_remote_operation", AsyncMock(side_effect=authorize))
    monkeypatch.setattr(
        module,
        "wait_for_operation",
        AsyncMock(
            return_value={
                "success": True,
                "data": {
                    "job_status": "succeeded",
                    "terminal": True,
                    "phase": "terminal",
                    "wait_status": "observed",
                    "summary": {"result_version": "1.2.3"},
                },
            }
        ),
    )
    fetch = AsyncMock(
        return_value={
            "success": True,
            "data": {
                "compilation": {"is_compiling": True, "unknown": "large" * 1000},
                "assets": {"external_changes_dirty": False},
                "unrelated": [1] * 1000,
            },
        }
    )
    monkeypatch.setattr(module, "fetch_observation", fetch)
    result = await module.complete_job(
        None, target, "package", {"success": True, "data": {"job_id": "job"}}, 5
    )
    assert result["data"]["completion"]["complete"] is True
    assert result["data"]["completion"]["source_state"] == {
        "status": "observed",
        "scope": "editor_flags",
        "compilation": {"is_compiling": True},
        "assets": {"external_changes_dirty": False},
    }
    fetch.assert_awaited_once_with(target, "get_editor_state", {}, deadline=15.0)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "native,phase,complete,action",
    [
        ({"native_owner_retained": True}, "finalizing", False, "inspect_native_work"),
        (
            {"reason": "domain_reload_observer_lost"},
            "recovery_required",
            False,
            "inspect_native_work_then_restart_editor",
        ),
        (
            {
                "reason": "audit_invocation_failed",
                "results_unavailable_reason": "audit_completion_unobserved",
            },
            "recovery_required",
            False,
            "inspect_native_work_then_restart_editor",
        ),
        (
            {
                "reason": "domain_reload_before_start",
                "native_invoked": False,
                "recovery_required": False,
            },
            "terminal",
            True,
            None,
        ),
        ({"state": "completed", "reason": None}, "terminal", True, "inspect_native_work"),
    ],
)
async def test_compact_auditor_recovery_preserves_ownership(
    monkeypatch, native, phase, complete, action
):
    from services.tools import wait_for_operation as waiting

    audit_id = "a" * 32
    target = waiting.ObservationTarget("Project@audit", None, "generation", None)
    data = {
        "audit_id": audit_id,
        "state": "interrupted",
        "reason": "play_mode_transition",
        "native_invoked": True,
        "native_owner_retained": False,
        "recovery_required": True,
        **native,
    }
    monkeypatch.setattr(waiting, "capture_target", AsyncMock(return_value=target))
    poll = AsyncMock(return_value={"success": True, "data": data})
    monkeypatch.setattr(waiting, "fetch_status", poll)
    monkeypatch.setattr(module, "authorize_remote_operation", AsyncMock())
    result = await module.complete_job(
        None, target, "auditor", {"success": True, "data": {"audit_id": audit_id}}, 1
    )
    poll.assert_awaited_once_with(target, "auditor", audit_id)
    completion = result["data"]["completion"]
    assert completion["complete"] is complete
    assert completion["phase"] == phase
    assert completion["summary"].get("recovery_required", False) is bool(action)
    assert completion["summary"].get("recovery_action") == action


@pytest.mark.asyncio
async def test_expired_optional_authorization_preserves_receipt_and_never_reads(monkeypatch):
    import asyncio

    target = module.PreparedObservation(object(), asyncio.get_running_loop().time() + 0.03)

    async def blocked(*args, **kwargs):
        await asyncio.Event().wait()

    observe = AsyncMock()
    monkeypatch.setattr(module, "authorize_remote_operation", blocked)
    monkeypatch.setattr(module, "wait_for_operation", observe)
    reply = await asyncio.wait_for(
        module.complete_job(
            None, target, "build", {"success": True, "data": {"job_id": "owned"}}, 1
        ),
        0.5,
    )
    assert reply["data"]["job_id"] == "owned" and reply["data"]["completion"]["complete"] is False
    observe.assert_not_awaited()


@pytest.mark.asyncio
async def test_optional_wait_preserves_original_status_recovery_diagnostics(monkeypatch):
    from services.tools import wait_for_operation as waiting

    target = waiting.ObservationTarget("Project@audit", None, "generation", None)
    lost = waiting._lost_status(
        "build",
        "original",
        True,
        "observation_status_response_timeout",
        last_observation={"job_status": "building"},
    )
    monkeypatch.setattr(module, "authorize_remote_operation", AsyncMock())
    monkeypatch.setattr(module, "wait_for_operation", AsyncMock(return_value=lost))
    reply = await module.complete_job(
        None, target, "build", {"success": True, "data": {"job_id": "original"}}, 1
    )
    completion = reply["data"]["completion"]
    assert completion["status_frame_dispatched"] and completion["last_observation"] == {
        "job_status": "building"
    }
    assert (
        completion["next_read"]["arguments"]["job_id"] == "original" and not completion["complete"]
    )

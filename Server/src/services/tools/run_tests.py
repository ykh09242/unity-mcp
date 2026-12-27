"""Async Unity Test Runner jobs: start + poll."""

from __future__ import annotations

import asyncio
import contextvars
from collections import OrderedDict
from collections.abc import Callable
from dataclasses import dataclass
from functools import wraps
from itertools import count
import logging
import ntpath
import posixpath
from threading import Event
import time
from typing import Annotated, Any, Literal

from fastmcp import Context
from mcp.types import ToolAnnotations
from pydantic import BaseModel, ConfigDict, Field

from core.config import config
from models import MCPResponse
from models.native_recovery import NativeRecovery, RecoveryAction, parse_recovery, recovery_action
from services.registry import mcp_for_unity_tool
from services import test_start_timing as timing
from services.tools import get_unity_instance_from_context
from services.tools.preflight import RefreshIfDirty, TestImport, preflight
from services.tools.immutable_json import prepare_json_copy
from services.tools.shared_tool_reads import SharedToolReads
from services.tools.test_job_wait import lost_test_job_read, unobserved_test_job, wait_for_test_job
from services.test_selectors import (
    TERMINAL_TEST_STATUSES,
    normalize_requested_job,
    is_test_cleanup,
    native_control_matches,
    native_run_mode,
    validate_test_selectors,
)
import transport.unity_transport as unity_transport
from transport.legacy.unity_connection import (
    async_send_command_with_retry,
    get_authenticated_stdio_generation,
    run_discovery,
)
from transport.plugin_hub import PluginHub
from utils import focus_nudge
from utils.focus_nudge import nudge_unity_focus, should_nudge

logger = logging.getLogger(__name__)

# Strong references to background fire-and-forget tasks to prevent premature GC.
_background_tasks: set[asyncio.Task] = set()
_active_nudge_task: asyncio.Task | None = None
_MAX_JOB_NUDGES = 3
_NUDGE_STATE_TTL_S = 3600.0
_MAX_NUDGE_STATES = 256
_poll_observation_order = count()


@dataclass
class _PendingFocusReads:
    # The budget cache can expire or be full while a read is in flight.
    # Keep the ordering decision until the last waiter releases its copy.
    readers: int = 0
    latest_order: int = -1


_pending_focus_reads: dict[tuple[str, str, str, str], _PendingFocusReads] = {}


# Unity job responses are parsed at the public tool boundary below. Preserve
# transport errors and the original observation order while sharing raw reads.
def _prepare_status_copy(value: tuple[Any, int]) -> Callable[[], tuple[Any, int]] | None:
    response, order = value
    clone = prepare_json_copy(response)
    return None if clone is None else lambda: (clone(), order)


_job_status_reads: SharedToolReads[tuple[Any, int]] = SharedToolReads(
    freshness_s=2.0, copy_preparer=_prepare_status_copy
)


@dataclass
class _JobNudgeState:
    last_seen: float
    last_update: int = 0
    completed: int = 0
    test_started: int = 0
    test_finished: int = 0
    attempts: int = 0
    last_attempt: float | None = None
    task: asyncio.Task | None = None
    retire_nudge: Event | None = None
    revoke_restore: Event | None = None
    focused_at: int | None = None
    run_in_background: bool = False
    editor_is_focused: bool = True
    requires_inspection: bool = False
    editor_busy: bool = False
    latest_observation: int = -1
    retired_through: int = -1

    def observe_focus(self, focused: object, order: int) -> None:
        if self.revoke_restore is None or order <= self.latest_observation:
            return
        if focused is True:
            self.focused_at = max(self.focused_at if self.focused_at is not None else -1, order)
        elif focused is False and self.focused_at is not None and order > self.focused_at:
            # Leaving Unity permanently ends this hold's right to restore,
            # including when the last observation also finishes the job.
            self.revoke_restore.set()


_nudge_states: OrderedDict[tuple[str, str, str, str], _JobNudgeState] = OrderedDict()
_terminal_nudge_jobs: OrderedDict[tuple[str, str, str, str], float] = OrderedDict()


async def _get_unity_project_path(
    unity_instance: str | None, user_id: str | None = None
) -> str | None:
    """Get the project root path for a Unity instance (for focus nudging).

    Args:
        unity_instance: Unity instance hash or "Name@hash" format or None

    Returns:
        Exact absolute project root path, or None if the identity is unresolved.
    """
    if config.http_remote_hosted or not unity_instance:
        return None

    try:
        # Parse Name@hash format if present (middleware stores instances as "Name@hash")
        target_hash = unity_instance
        if "@" in target_hash:
            _, _, target_hash = target_hash.rpartition("@")
        if not target_hash:
            return None

        if unity_transport._is_http_transport():
            registry = PluginHub._registry
            if not registry or (config.http_remote_hosted and not user_id):
                return None
            session_id = await registry.get_session_id_by_hash(target_hash, user_id=user_id)
            session = await registry.get_session(session_id) if session_id else None
            path = session.project_path if session else None
        else:
            from transport.legacy.stdio_port_registry import stdio_port_registry

            instances = await run_discovery(stdio_port_registry.get_instances)
            matches = [
                instance
                for instance in instances
                if (instance.id == unity_instance or instance.hash == target_hash)
            ]
            path = matches[0].path if len(matches) == 1 else None
            # Stdio status files contain Application.dataPath, ending in Assets.
            if path:
                path_module = ntpath if ntpath.splitdrive(path)[0] or "\\" in path else posixpath
                path = path_module.normpath(path)
                if path_module.basename(path).lower() == "assets":
                    path = path_module.dirname(path)
        if not path:
            return None
        path_module = ntpath if ntpath.splitdrive(path)[0] or "\\" in path else posixpath
        if path_module is ntpath and not ntpath.splitdrive(path)[0]:
            return None
        return path_module.normpath(path) if path_module.isabs(path) else None

    except Exception as e:
        # Re-raise cancellation errors so task cancellation propagates
        if isinstance(e, asyncio.CancelledError):
            raise
        logger.debug(f"Could not get Unity project path: {e}")
        return None


def _observe_nudge(unity_instance, user_id, job_id, data, observation_order, *, passive=False):
    """Consume ordered evidence without ever starting desktop work."""
    if config.http_remote_hosted or not unity_instance:
        return
    if type(job_id) is not str or len(job_id) > 1024 or not isinstance(data, dict):
        return
    if not isinstance(data.get("status"), str):
        return
    updated = data.get("last_update_unix_ms")
    if updated is not None and (type(updated) is not int or not 0 <= updated < 2**63):
        return
    progress = data.get("progress")
    if progress is None:
        progress = {}
    if not isinstance(progress, dict) or any(
        progress.get(key) is not None and type(progress[key]) is not bool
        for key in ("editor_is_focused", "run_in_background")
    ):
        return
    try:
        TestJobProgress.model_validate(progress)
    except ValueError:
        # The public response validator reports the malformed payload.
        # It cannot reserve a nudge or establish a terminal tombstone.
        return
    if observation_order is None:
        observation_order = next(_poll_observation_order)
    instance_hash = unity_instance.rpartition("@")[2]
    key = (config.transport_mode, user_id or "", instance_hash, job_id)
    now = time.monotonic()
    for terminal_key, observed_at in list(_terminal_nudge_jobs.items()):
        if now - observed_at > _NUDGE_STATE_TTL_S:
            del _terminal_nudge_jobs[terminal_key]
    for old_key, old_state in list(_nudge_states.items()):
        if now - old_state.last_seen > _NUDGE_STATE_TTL_S and not (
            old_state.task and not old_state.task.done()
        ):
            del _nudge_states[old_key]
    pending = _pending_focus_reads.get(key)
    if passive and key not in _nudge_states and pending is None:
        return
    status = data["status"]
    if pending is not None and (status == "running" or status in TERMINAL_TEST_STATUSES):
        pending.latest_order = max(pending.latest_order, observation_order)
    if status in TERMINAL_TEST_STATUSES:
        _terminal_nudge_jobs[key] = now
        _terminal_nudge_jobs.move_to_end(key)
        while len(_terminal_nudge_jobs) > _MAX_NUDGE_STATES:
            _terminal_nudge_jobs.popitem(last=False)
        state = _nudge_states.get(key)
        if state and state.task and not state.task.done():
            # More terminal observations can arrive in this batch before
            # cancellation reaches the desktop worker's guarded restore.
            state.observe_focus(progress.get("editor_is_focused"), observation_order)
            state.latest_observation = max(state.latest_observation, observation_order)
            if state.retire_nudge is not None:
                state.retire_nudge.set()
            if not state.task.cancelling():
                state.task.cancel()
            if state.revoke_restore is not None:
                return
        # Only a live guarded restoration still needs observations.
        _nudge_states.pop(key, None)
        return
    if status != "running":
        return
    inspection = native_test_settlement(data).requires_inspection
    # Older Editors reported "editor_unfocused" first, even when the same
    # response recorded a compile or import in its diagnostics.
    diagnostics = data.get("diagnostics")
    causes = diagnostics.get("possible_causes") if isinstance(diagnostics, dict) else None
    busy = progress.get("blocked_reason") in ("compiling", "asset_import") or (
        isinstance(causes, list)
        and ("editor_compiling" in causes or "editor_importing_assets" in causes)
    )
    if passive:
        progress = dict(progress)
    else:
        data["progress"] = progress
    if key in _terminal_nudge_jobs:
        progress["focus_nudge_status"] = "terminal_already_observed"
        return
    state = _nudge_states.get(key)
    if state is None:
        if pending is not None and observation_order < pending.latest_order:
            return
        # Do not evict an observed running job: that would renew its spent budget.
        if len(_nudge_states) >= _MAX_NUDGE_STATES:
            progress["focus_nudge_status"] = "tracking_limit"
            return
        state = _JobNudgeState(last_seen=now)
        _nudge_states[key] = state
    state.last_seen = now
    _nudge_states.move_to_end(key)
    advanced = False
    for attr, value in (
        ("last_update", data.get("last_update_unix_ms")),
        ("completed", progress.get("completed")),
        ("test_started", progress.get("current_test_started_unix_ms")),
        ("test_finished", progress.get("last_finished_unix_ms")),
    ):
        if type(value) is int and getattr(state, attr) < value <= 2**63 - 1:
            setattr(state, attr, value)
            advanced = True
    if advanced:
        state.attempts = 0
        state.last_attempt = None
    # Focus can change without any test progress. Order UI observations by when
    # their polls started, not by test timestamps or by reply arrival order.
    if observation_order > state.latest_observation:
        state.observe_focus(progress.get("editor_is_focused"), observation_order)
        state.latest_observation = observation_order
        state.requires_inspection = inspection
        state.editor_busy = busy
        state.run_in_background = progress.get("run_in_background") is True
        state.editor_is_focused = progress.get("editor_is_focused") is not False
        if passive or state.run_in_background or state.editor_is_focused or inspection or busy:
            # A later passive observation can retire older polls, never authorize them.
            state.retired_through = max(state.retired_through, observation_order)
    # The desktop worker may still be resolving the original window or PID.
    # Retire only pending activation. A guarded restore must still run if the
    # activation has already started.
    if state.retire_nudge is not None and (
        advanced
        or state.run_in_background
        or state.editor_is_focused
        or state.requires_inspection
        or state.editor_busy
    ):
        state.retire_nudge.set()
    # Progress evidence can still advance monotonically from a late reply.
    # Only the most recent poll can authorize a desktop action.
    if (
        inspection
        or state.requires_inspection
        or observation_order != state.latest_observation
        or observation_order < state.retired_through
    ):
        return
    return state, key, now, observation_order, progress


def _passive_job_observer(instance, user_id, command, params):
    """Bind a passive read before dispatch. Do not add focus fields to its reply."""
    from services.test_selectors import normalize_job_probe, test_observation_member

    commands = (
        params.get("commands") if command in ("batch_execute", "batch_apply_preview") else None
    )
    # Reserve member order before I/O. A late batch must not supersede a newer poll.
    orders = (
        [next(_poll_observation_order) for _ in commands]
        if isinstance(commands, list)
        else [next(_poll_observation_order)]
    )
    owner = (config.transport_mode, user_id or "", instance.rpartition("@")[2])

    def observe(
        tool, arguments, raw, order, *, member=None, outcome=None, in_scope=True, aligned=True
    ):
        if (
            not isinstance(tool, str)
            or not isinstance(arguments, dict)
            or not isinstance(raw, dict)
        ):
            return
        tool = tool.lower()
        if tool in ("get_test_job", "cancel_test_job"):
            reply = normalize_requested_job(raw, arguments, command=tool)
        elif tool == "run_tests" and is_test_cleanup(arguments):
            reply = normalize_job_probe(raw)
        else:
            return
        if member is not None and not test_observation_member(
            member, reply, outcome, in_scope=in_scope, aligned=aligned
        ):
            return
        if reply.get("success") is not True:
            return
        if tool == "run_tests":
            data = reply.get("data")
            if isinstance(data, dict) and data.get("cleared") is True:
                # Legacy cleanup receipts have no job ID. Retire older attempts
                # on this Editor without declaring any particular job terminal.
                for key, pending in _pending_focus_reads.items():
                    if key[:3] == owner:
                        pending.latest_order = max(pending.latest_order, order)
                for key, state in _nudge_states.items():
                    if key[:3] == owner and state.latest_observation < order:
                        state.retired_through = max(order, state.retired_through)
                        if state.retire_nudge is not None:
                            state.retire_nudge.set()
            return
        data = reply["data"]
        _observe_nudge(instance, user_id, data["job_id"], dict(data), order, passive=True)

    def finish(raw):
        if config.transport_mode != owner[0] or config.http_remote_hosted:
            return
        if command not in ("batch_execute", "batch_apply_preview"):
            observe(command, params, raw, orders[0])
            return
        if not isinstance(raw, dict):
            return
        from models.unity_response import normalize_batch_envelope
        from services.batch_member_checks import (
            batch_member_in_scope,
            batch_not_dispatched,
            indexed_outcome_matches,
            legacy_batch_aligned,
        )

        envelope = normalize_batch_envelope(raw)
        if envelope.get("error") == "batch_result_not_confirmed" or batch_not_dispatched(
            envelope, raw
        ):
            return
        data = envelope.get("data")
        members = data.get("results") if isinstance(data, dict) else None
        if not isinstance(members, list) or not isinstance(commands, list):
            return
        outcomes = data.get("outcomes")
        legacy = all(isinstance(c, dict) for c in commands) and legacy_batch_aligned(
            envelope, commands, members, data
        )
        for index, (request, member, order) in enumerate(zip(commands, members, orders)):
            if not isinstance(request, dict) or not isinstance(member, dict):
                continue
            tool = request.get("tool")
            outcome = (
                outcomes[index] if isinstance(outcomes, list) and index < len(outcomes) else None
            )
            if not indexed_outcome_matches(outcome, index, tool):
                outcome = None
            observe(
                tool,
                request.get("params"),
                member.get("result"),
                order,
                member=member,
                outcome=outcome,
                in_scope=batch_member_in_scope(data, index, outcome, len(commands)),
                aligned=tool == member.get("tool") and (legacy or outcome is not None),
            )

    return finish


async def _update_job_nudge(
    unity_instance: str | None,
    user_id: str | None,
    job_id: str,
    data: dict[str, Any],
    *,
    wait: bool,
    deadline: float | None = None,
    observation_order: int | None = None,
) -> None:
    """Share a bounded, monotonic no-progress budget across every poll of a job."""
    global _active_nudge_task
    observed = _observe_nudge(unity_instance, user_id, job_id, data, observation_order)
    if observed is None:
        return
    state, key, now, observation_order, progress = observed
    progress["focus_nudge_attempts"] = state.attempts
    progress["focus_nudge_limit"] = _MAX_JOB_NUDGES
    if focus_nudge._is_disabled():
        progress["focus_nudge_status"] = "disabled"
        return
    if state.run_in_background:
        progress["focus_nudge_status"] = "background_execution_enabled"
        return
    if state.editor_is_focused:
        progress["focus_nudge_status"] = "editor_focused"
        return
    if state.editor_busy:
        progress["focus_nudge_status"] = "editor_busy"
        return
    if state.attempts >= _MAX_JOB_NUDGES:
        progress["stuck_suspected"] = True
        progress["focus_nudge_status"] = "attempt_limit_reached"
        return
    if not should_nudge(
        status="running",
        editor_is_focused=state.editor_is_focused,
        last_update_unix_ms=state.last_update or None,
        current_time_ms=int(time.time() * 1000),
    ):
        return
    if _active_nudge_task is not None and not _active_nudge_task.done():
        return
    interval = min(
        focus_nudge._BASE_NUDGE_INTERVAL_S * (2**state.attempts), focus_nudge._MAX_NUDGE_INTERVAL_S
    )
    if state.last_attempt is not None and now - state.last_attempt < interval:
        return
    observed_progress = (
        state.last_update,
        state.completed,
        state.test_started,
        state.test_finished,
    )
    observed_reservation = (state.attempts, state.last_attempt)
    project_path = await _get_unity_project_path(unity_instance, user_id)
    if not project_path:
        progress["focus_nudge_status"] = "project_path_unavailable"
        return
    # Resolution can await a registry lookup; recheck after another poll may
    # have completed the job, reported progress, or reserved the desktop.
    if (
        _nudge_states.get(key) is not state
        or observation_order != state.latest_observation
        or observation_order <= state.retired_through
        or observed_progress
        != (state.last_update, state.completed, state.test_started, state.test_finished)
        or observed_reservation != (state.attempts, state.last_attempt)
        or state.run_in_background
        or state.editor_is_focused
        or state.requires_inspection
        or state.editor_busy
        or (_active_nudge_task is not None and not _active_nudge_task.done())
    ):
        return
    retired = Event()
    revoke_restore = Event()
    progress["focus_nudge_attempts"] = state.attempts + 1
    progress["focus_nudge_status"] = "scheduled"

    def activated() -> None:
        if state.revoke_restore is revoke_restore:
            # A poll already in flight may still describe the pre-activation window.
            state.focused_at = next(_poll_observation_order)

    async def perform_nudge() -> None:
        try:
            if retired.is_set() or focus_nudge._is_disabled():
                return
            state.attempts += 1
            state.last_attempt = time.monotonic()
            await nudge_unity_focus(
                retired=retired,
                revoke_restore=revoke_restore,
                on_activated=activated,
                unity_project_path=project_path,
                force=True,
                focus_duration_s=focus_nudge._DEFAULT_FOCUS_DURATION_S,
            )
        finally:
            execution_owner.set(None)

    from services.execution_receipt_context import execution_owner, own_future

    receipt = execution_owner.get()
    receipt_pin = receipt.acquire_worker() if receipt is not None else None
    try:
        background = contextvars.Context()
        if deadline is not None:
            remaining = deadline - asyncio.get_running_loop().time()
            background.run(focus_nudge.wait_deadline.set, time.monotonic() + remaining)
        task = asyncio.create_task(perform_nudge(), context=background)
    except BaseException:
        if receipt_pin is not None:
            receipt_pin.close()
        raise
    if receipt_pin is not None:
        own_future(task, receipt_pin)
    state.task = task
    state.retire_nudge = retired
    state.focused_at = None
    state.revoke_restore = revoke_restore
    _active_nudge_task = task
    _background_tasks.add(task)

    def finish(done: asyncio.Task) -> None:
        global _active_nudge_task
        _background_tasks.discard(done)
        if _active_nudge_task is done:
            _active_nudge_task = None
        if state.task is done:
            state.task = None
            state.retire_nudge = None
            state.revoke_restore = None
            if key in _terminal_nudge_jobs and _nudge_states.get(key) is state:
                del _nudge_states[key]
        if not done.cancelled() and done.exception() is not None:
            logger.warning("Test job focus nudge failed: %s", done.exception())

    task.add_done_callback(finish, context=contextvars.Context())
    if wait:
        try:
            await asyncio.shield(task)
        except asyncio.CancelledError:
            # A terminal observation can cancel only the helper. A timeout or
            # request cancellation retires it without waiting beyond the poll
            # deadline for a running desktop process and its guarded restore.
            if asyncio.current_task().cancelling():
                retired.set()
                task.cancel()
                raise
        except Exception:
            # finish() observes and reports failures.
            pass


class RunTestsSummary(BaseModel):
    total: int
    passed: int
    failed: int
    skipped: int
    inconclusive: int | None = Field(default=None, exclude_if=lambda value: value is None)
    durationSeconds: float
    resultState: str


class RunTestsTestResult(BaseModel):
    name: str
    fullName: str
    testId: str | None = Field(default=None, exclude_if=lambda value: value is None)
    reloadIdentity: str | None = Field(default=None, exclude_if=lambda value: value is None)
    identityGeneration: int | None = Field(default=None, exclude_if=lambda value: value is None)
    state: str
    durationSeconds: float
    message: str | None = None
    stackTrace: str | None = None
    output: str | None = None
    truncated_fields: list[str] | None = Field(default=None, exclude_if=lambda value: value is None)
    original_field_bytes: dict[str, int] | None = Field(
        default=None, exclude_if=lambda value: value is None
    )


class RunTestsResult(BaseModel):
    mode: str
    summary: RunTestsSummary
    results: list[RunTestsTestResult] | None = None


class RunTestsStartData(BaseModel):
    job_id: str
    status: str
    mode: str | None = None
    scene_save_policy: str | None = Field(default=None, exclude_if=lambda value: value is None)
    include_details: bool | None = None
    include_failed_tests: bool | None = None
    source_token: str | None = Field(default=None, exclude_if=lambda value: value is None)
    completion: dict[str, Any] | None = Field(default=None, exclude_if=lambda value: value is None)
    source_freshness_required: bool | None = Field(
        default=None, exclude_if=lambda value: value is None
    )


class RunTestsStartResponse(MCPResponse):
    data: RunTestsStartData | None = None


class TestJobFailure(BaseModel):
    full_name: str | None = None
    message: str | None = None


class TestJobProgress(BaseModel):
    completed: int | None = None
    total: int | None = None
    current_test_full_name: str | None = None
    current_test_started_unix_ms: int | None = None
    last_finished_test_full_name: str | None = None
    last_finished_unix_ms: int | None = None
    stuck_suspected: bool | None = None
    editor_is_focused: bool | None = None
    run_in_background: bool | None = None
    focus_nudge_attempts: int | None = None
    focus_nudge_limit: int | None = None
    focus_nudge_status: str | None = None
    blocked_reason: str | None = None
    failures_so_far: list[TestJobFailure] | None = None
    failures_capped: bool | None = None


class TestJobDiagnostics(BaseModel):
    """Observed environment and possible causes; these never change job status."""

    model_config = ConfigDict(frozen=True)

    unity_version: str
    platform: str
    graphics_api: str
    last_progress_age_ms: int
    initialization_timeout_ms: int
    initialization_failed: bool
    stall_suspected: bool
    possible_causes: list[str]
    recommended_actions: list[str]


class NativeCleanupDiagnostics(BaseModel):
    """Cached scalar observations; no UTF reflection runs while serializing a poll."""

    model_config = ConfigDict(extra="ignore", frozen=True, strict=True)

    editor_update_count: int | None = Field(default=None, ge=0, le=2**63 - 1)
    editor_updates_since_final: int | None = Field(default=None, ge=0, le=2**63 - 1)
    last_editor_update_uptime: float | None = Field(default=None, ge=0, le=1e12)
    tick_count: int | None = Field(default=None, ge=0, le=2**63 - 1)
    ticks_since_final: int | None = Field(default=None, ge=0, le=2**63 - 1)
    final_witness_uptime: float | None = Field(default=None, ge=0, le=1e12)
    deferred_turn_seen: bool | None = None
    last_snapshot_uptime: float | None = Field(default=None, ge=0, le=1e12)
    registered_count: int | None = Field(default=None, ge=0, le=32)
    active_count: int | None = Field(default=None, ge=0, le=32)
    serialized_active_count: int | None = Field(default=None, ge=0, le=32)
    global_active: bool | None = None
    last_snapshot_error: str | None = Field(default=None, max_length=128)
    restored_after_reload: bool | None = None


class NoThrottleDiagnostics(BaseModel):
    """Cached preference ownership observations, separate from public job completion."""

    model_config = ConfigDict(extra="ignore", frozen=True, strict=True)

    test_run_active: bool | None = None
    settings_captured: bool | None = None
    maintenance_subscribed: bool | None = None
    last_acquire_uptime: float | None = Field(default=None, ge=0, le=1e12)
    last_acquire_succeeded: bool | None = None
    last_acquire_suppressed: bool | None = None


class GetTestJobData(BaseModel):
    job_id: str
    status: str
    observation: dict[str, Any] | None = Field(default=None, exclude_if=lambda value: value is None)
    mode: str | None = None
    scene_preparation: dict[str, Any] | None = Field(
        default=None, exclude_if=lambda value: value is None
    )
    started_unix_ms: int | None = None
    finished_unix_ms: int | None = None
    last_update_unix_ms: int | None = None
    progress: TestJobProgress | None = None
    error: str | None = None
    result: RunTestsResult | None = None
    diagnostics: TestJobDiagnostics | None = None
    result_truncated_count: int | None = None
    completion_kind: str | None = None
    result_availability: str | None = None
    result_page: dict[str, Any] | None = None
    native_control: dict[str, Any] | None = Field(
        default=None, exclude_if=lambda value: value is None
    )
    recovery: NativeRecovery | None = Field(default=None, exclude_if=lambda value: value is None)
    recovery_action: RecoveryAction | None = Field(
        default=None, exclude_if=lambda value: value is None
    )
    native_cleanup_pending: bool | None = Field(
        default=None, exclude_if=lambda value: value is None
    )
    native_cleanup_diagnostics: NativeCleanupDiagnostics | None = Field(
        default=None, exclude_if=lambda value: value is None
    )
    no_throttle_diagnostics: NoThrottleDiagnostics | None = Field(
        default=None, exclude_if=lambda value: value is None
    )


class GetTestJobResponse(MCPResponse):
    data: GetTestJobData | None = None


@dataclass(frozen=True, slots=True)
class NativeTestSettlement:
    cleanup_pending: bool | None
    recovery: NativeRecovery | None = None
    action: RecoveryAction | None = None

    @property
    def requires_inspection(self) -> bool:
        return self.recovery is not None and self.recovery.mode != "recoverable"


def native_test_settlement(data: dict[str, Any]) -> NativeTestSettlement:
    control = data.get("native_control")
    if control is None:
        return NativeTestSettlement(None)  # Older packages do not expose release evidence.
    if not native_control_matches(data):
        return NativeTestSettlement(True)
    if control.get("released") is True:
        return NativeTestSettlement(False)
    pending = data.get("status") in TERMINAL_TEST_STATUSES
    recovery = parse_recovery(data["recovery"]) if data.get("recovery") else None
    if recovery is None or recovery.source != "tests" or recovery.job_id != data.get("job_id"):
        return NativeTestSettlement(pending)
    recoverable = recovery.mode == "recoverable"
    action = recovery_action(
        "native_job_active" if recoverable else "recovery_required",
        recovery,
        data.get("recovery_action"),
    )
    return NativeTestSettlement(pending and recoverable, recovery, action)


def test_job_response(response: dict[str, Any]) -> GetTestJobResponse:
    data = dict(response.get("data") or {})
    settlement = native_test_settlement(data)
    data["native_cleanup_pending"] = settlement.cleanup_pending
    data["recovery"] = settlement.recovery
    data["recovery_action"] = settlement.action
    payload = {**response, "data": data}
    if settlement.requires_inspection:
        payload["hint"] = settlement.action
        payload["message"] = settlement.recovery.message
    elif settlement.cleanup_pending:
        payload["hint"] = "wait_for_native_cleanup"
        payload["message"] = (
            "Test results are available; Unity native cleanup is still pending. "
            "Poll get_test_job with wait_timeout=30 before issuing another Editor command."
        )
    return GetTestJobResponse(**payload)


def _trace_start(function):
    @wraps(function)
    async def wrapped(*args, **kwargs):
        if not config.phase_diagnostics:
            return await function(*args, **kwargs)
        from core import phase_diagnostics

        with timing.capture(time.monotonic, phase_diagnostics.offer):
            return await function(*args, **kwargs)

    return wrapped


@mcp_for_unity_tool(
    group="testing",
    description="Checks project changes and loaded sources before starting a Unity test job. "
    "Large local scans can take minutes and consume the initial wait_timeout observation budget. "
    "Poll get_test_job with the returned job_id.",
    annotations=ToolAnnotations(
        title="Run Tests",
        destructiveHint=True,
    ),
)
@_trace_start
async def run_tests(
    ctx: Context,
    mode: Annotated[Literal["EditMode", "PlayMode"], "Unity test mode to run"] = "EditMode",
    test_names: Annotated[list[str] | str, "Full names of specific tests to run"] | None = None,
    group_names: Annotated[list[str] | str, "Same as test_names, except it allows for Regex"]
    | None = None,
    category_names: Annotated[list[str] | str, "NUnit category names to filter by"] | None = None,
    assembly_names: Annotated[list[str] | str, "Assembly names to filter tests by"] | None = None,
    include_failed_tests: Annotated[
        bool, "Include details for failed/skipped tests only (default: false)"
    ] = False,
    include_details: Annotated[bool, "Include details for all tests (default: false)"] = False,
    init_timeout: Annotated[
        int | None,
        "Initialization timeout in milliseconds (1..2147483647). PlayMode tests may need longer "
        "due to domain reload (default: 120000; native maximum: 3600000).",
    ] = None,
    run_timeout_ms: Annotated[
        int | None,
        Field(strict=True, ge=1, le=86400000),
        "Opt-in native job deadline in milliseconds, including queue/setup. Requires exact supported native control; wait timeout does not cancel Unity.",
    ] = None,
    clear_stuck: Annotated[
        bool,
        "Clear an orphaned running job instead of starting a run. Use when a job "
        "was lost to a domain reload and is blocking every subsequent run.",
    ] = False,
    require_source_freshness: Annotated[
        bool,
        "Require source, compilation and loaded assembly evidence; upgraded native peers always recheck admission",
    ] = True,
    wait_timeout: Annotated[
        int, Field(strict=True, ge=0, le=60), "Optional initial status observation, in seconds."
    ] = 0,
    refresh_if_dirty: RefreshIfDirty = True,
    scene_save_policy: Annotated[
        Literal["save", "preserve"] | None,
        "preserve refuses dirty scenes; save writes named dirty scenes and refuses untitled edits. Omit for legacy named-scene saving. Poll scene_preparation for outcomes.",
    ] = None,
    case_id: Annotated[
        str | None,
        "Select one case from mcpforunity://tests using its mode and snapshot. Ambiguous cases are refused before execution.",
    ] = None,
    snapshot: Annotated[str | None, "Discovery snapshot returned with case_id."] = None,
) -> RunTestsStartResponse | MCPResponse:
    from services.job_completion import prepare_wait, complete_job

    if type(refresh_if_dirty) is not bool:
        return MCPResponse(success=False, message="refresh_if_dirty must be a boolean.")
    params: dict[str, Any] = {
        "mode": native_run_mode(
            mode, scene_save_policy=scene_save_policy, case_id=case_id, snapshot=snapshot
        )
    }
    if not clear_stuck:
        for wire_name, supplied in (
            ("testNames", test_names),
            ("groupNames", group_names),
            ("categoryNames", category_names),
            ("assemblyNames", assembly_names),
        ):
            if supplied is not None:
                params[wire_name] = (
                    [supplied]
                    if isinstance(supplied, str)
                    else [name.strip() for name in supplied if name.strip()]
                )
        if error := validate_test_selectors(params):
            return MCPResponse(success=False, error=error, data={"test_job_created": False})
    observation_target = await prepare_wait(ctx, wait_timeout)
    if clear_stuck and wait_timeout:
        return MCPResponse(success=False, error="wait_timeout requires starting a test job")
    started = time.monotonic()
    admission_deadline = started + 300.0
    if not clear_stuck:
        timing.begin(started, admission_deadline)
    unity_instance = await get_unity_instance_from_context(ctx)

    # Runs before both the init_timeout check and preflight on purpose: neither is relevant to
    # clearing, and requires_no_tests would reject the very call that exists to clear the
    # orphaned job blocking it.
    if clear_stuck:
        response = await unity_transport.send_with_unity_instance(
            async_send_command_with_retry,
            unity_instance,
            "run_tests",
            {"clear_stuck": True},
        )
        from services.test_selectors import normalize_job_probe

        if isinstance(response, MCPResponse):
            response = response.model_dump(exclude_none=True)
        return MCPResponse(**normalize_job_probe(response))

    if init_timeout is not None and not 0 < init_timeout <= 2**31 - 1:
        return MCPResponse(
            success=False,
            error="init_timeout must be a positive 32-bit integer (milliseconds) or None",
        )

    if run_timeout_ms is not None and (
        type(run_timeout_ms) is not int or not 1 <= run_timeout_ms <= 86400000
    ):
        return MCPResponse(success=False, error="run_timeout_ms must be 1..86400000 milliseconds")

    if type(require_source_freshness) is not bool:
        return MCPResponse(success=False, error="require_source_freshness must be a boolean")

    from services.state.external_changes_scanner import force_external_scan

    test_import = TestImport()
    with force_external_scan():
        gate = await preflight(
            ctx,
            requires_no_tests=True,
            wait_for_no_compile=True,
            refresh_if_dirty=refresh_if_dirty,
            scan_deadline=admission_deadline,
            **({"test_import": test_import} if refresh_if_dirty else {}),
        )
    if isinstance(gate, MCPResponse):
        return gate

    from services.source_freshness import ensure_source_freshness, target_changed
    from transport.native_arbitration import VerifiedNotDispatched, wait_for_dispatch

    timing.step("source")
    freshness = await ensure_source_freshness(
        ctx,
        instance=unity_instance,
        deadline=admission_deadline,
        refresh_policy="if_needed" if refresh_if_dirty and not test_import.uncertain else "never",
        imported_by=test_import.identity,
    )

    def target_refusal():
        identifier = freshness.requested_compile_id
        return MCPResponse(
            success=False,
            error="operation_target_changed",
            hint="select_instance",
            message=(
                "The Editor connection changed before test dispatch. Confirm the project in "
                "mcpforunity://instances and inspect the Editor state before retrying."
                + (f" Check get_compile_job with compile_id={identifier}." if identifier else "")
            ),
            data={
                "test_job_created": False,
                "reason": "operation_target_changed",
                "automatic_retry": False,
                "source_freshness": freshness.model_dump(by_alias=True),
            },
        )

    if freshness.reason in ("operation_target_changed", "editor_identity_changed"):
        return target_refusal()
    legacy_optional = (
        not require_source_freshness
        and freshness.status == "unavailable"
        and freshness.reason == "unsupported"
    )
    if freshness.status != "observed_current" and not legacy_optional:
        return MCPResponse(
            success=False,
            error="source_freshness_required",
            data={
                "test_job_created": False,
                "source_freshness": freshness.model_dump(by_alias=True),
            },
        )

    timing.step("pre_send")
    if freshness.status == "observed_current":
        params["source_token"] = freshness.source_token
        params["require_source_freshness"] = True
    from services.test_selectors import bind_test_start, project_test_start, test_start_recovery

    requested_id = None
    if freshness.status == "observed_current" and freshness.test_job_identity:
        params = bind_test_start(params, freshness.session_id)
        requested_id = params["mode"]["job_id"]
    if include_failed_tests:
        params["includeFailedTests"] = True
    if include_details:
        params["includeDetails"] = True
    if init_timeout is not None and init_timeout > 0:
        params["initTimeout"] = init_timeout
    if run_timeout_ms is not None:
        params["runTimeoutMs"] = run_timeout_ms

    def admission_expired():
        return MCPResponse(
            success=False,
            error="test_admission_deadline",
            message="Test admission expired before dispatch. No test job was started.",
            data={
                "reason": "command_deadline_exceeded",
                "phase": "test_admission",
                "test_job_created": False,
                "source_freshness": freshness.model_dump(by_alias=True),
            },
        )

    # Binding the job identity and waiting for transport admission both spend
    # the same budget as the source observation. Never replay a lost start.
    now = time.monotonic()
    remaining = admission_deadline - now
    if remaining <= 0:
        return admission_expired()
    timing.step("handoff", now)
    try:
        response = await wait_for_dispatch(
            unity_transport.send_with_unity_instance(
                async_send_command_with_retry,
                unity_instance,
                "run_tests",
                params,
                retry_on_reload=False,
                _preserve_queue_refusal=True,
                _deadline=admission_deadline,
            ),
            remaining,
            command="run_tests",
            starting=True,
            on_refusal=None,
            deadline=admission_deadline,
        )
    except (TimeoutError, ConnectionError):
        return MCPResponse(**test_start_recovery(requested_id, unity_instance))
    reply = response.model_dump() if isinstance(response, MCPResponse) else response
    if isinstance(response, VerifiedNotDispatched):
        timing.answer("not_dispatched")
        if target_changed(reply):
            return target_refusal()
        detail = reply.get("data")
        if reply.get("error") == "command_deadline_exceeded" or (
            isinstance(detail, dict) and detail.get("reason") == "command_deadline_exceeded"
        ):
            return admission_expired()
    reply = project_test_start(reply, requested_id, unity_instance)
    if not reply["success"]:
        if (
            not isinstance(response, VerifiedNotDispatched)
            and reply.get("error") != "test_start_not_confirmed"
        ):
            timing.answer("refused")
        return MCPResponse(**reply)

    timing.answer("acknowledged")
    if wait_timeout:
        timing.step("wait")
    start = response if isinstance(response, MCPResponse) else RunTestsStartResponse(**reply)
    return await complete_job(ctx, observation_target, "test", start, wait_timeout)


@mcp_for_unity_tool(
    group="testing",
    description="Polls an async Unity test job by job_id.",
    annotations=ToolAnnotations(
        title="Get Test Job",
        readOnlyHint=True,
        destructiveHint=False,
        idempotentHint=True,
        openWorldHint=False,
    ),
)
async def get_test_job(
    ctx: Context,
    job_id: Annotated[str, "Job id returned by run_tests"],
    include_failed_tests: Annotated[
        bool, "Include details for failed/skipped tests only (default: false)"
    ] = False,
    include_details: Annotated[bool, "Include details for all tests (default: false)"] = False,
    wait_timeout: Annotated[
        int | None,
        "If set, wait up to this many seconds for tests and native cleanup to complete. "
        "Reduces polling frequency and avoids client-side loop detection. "
        "Recommended: 30-60 seconds, or 300+ for large projects. Transient reload failures "
        "are observed within this one wait budget without restarting the job. On expiry results remain available with "
        "native_cleanup_pending and retry guidance. Native recovery requiring manual inspection returns immediately. Older packages without release evidence "
        "return on terminal test status.",
    ] = None,
    page_size: Annotated[
        int | None,
        Field(
            ge=1,
            le=100,
            description="Terminal detail page size; requires a detail flag. Running jobs return progress until results are available.",
        ),
    ] = None,
    cursor: Annotated[str | None, "Opaque next_cursor from a result page"] = None,
) -> GetTestJobResponse | MCPResponse:
    unity_instance = await get_unity_instance_from_context(ctx)
    user_id = await ctx.get_state("user_id") if config.http_remote_hosted else None

    params: dict[str, Any] = {"job_id": job_id}
    if include_failed_tests:
        params["includeFailedTests"] = True
    if include_details:
        params["includeDetails"] = True

    if (
        cursor is not None
        and page_size is None
        or page_size is not None
        and not (include_details or include_failed_tests)
    ):
        return MCPResponse(
            success=False, error="Paging requires page_size and an explicit detail selection"
        )
    if page_size is not None:
        params["page_size"] = page_size
    if cursor is not None:
        params["cursor"] = cursor

    async def _fetch_status() -> tuple[Any, int]:
        observation_order = next(_poll_observation_order)
        token = unity_transport.active_focus_poll.set(True)
        try:
            response = await unity_transport.send_job_observation(
                async_send_command_with_retry,
                unity_instance,
                "get_test_job",
                params,
                **({"user_id": user_id} if config.http_remote_hosted else {}),
            )
        finally:
            unity_transport.active_focus_poll.reset(token)
        if isinstance(response, MCPResponse):
            response = response.model_dump()
        if isinstance(response, dict):
            response = normalize_requested_job(response, params)
        return response, observation_order

    # Keep every waiter's interest through shared-copy and generation checks.
    # A newer passive observation must still fence the first pending result.
    key = None
    if (
        not config.http_remote_hosted
        and isinstance(unity_instance, str)
        and unity_instance
        and isinstance(job_id, str)
    ):
        key = (config.transport_mode, user_id or "", unity_instance.rpartition("@")[2], job_id)
        pending = _pending_focus_reads.setdefault(key, _PendingFocusReads())
        pending.readers += 1
    try:
        # Both ordinary execution and Tasks use this same existing wait loop.
        if wait_timeout and wait_timeout > 0:
            return await wait_for_test_job(
                ctx,
                unity_instance,
                user_id,
                job_id,
                include_failed_tests,
                include_details,
                wait_timeout,
                _fetch_status,
                page_size=page_size,
                cursor=cursor,
            )

        # No wait_timeout - return immediately (original behavior)
        response, observation_order = await _fetch_status()
        if isinstance(response, MCPResponse):
            response = response.model_dump()
        if not isinstance(response, dict):
            return MCPResponse(success=False, error=str(response))
        if not response.get("success", True):
            if lost_test_job_read(response.get("data")):
                return unobserved_test_job(
                    job_id,
                    {"error": "The test job status reply was lost.", "data": response["data"]},
                )
            return MCPResponse(**response)

        data = response.get("data", {})
        await _update_job_nudge(
            unity_instance,
            user_id,
            job_id,
            data,
            wait=False,
            observation_order=observation_order,
        )
        return test_job_response(response)
    finally:
        if key is not None:
            pending.readers -= 1
            if not pending.readers:
                del _pending_focus_reads[key]

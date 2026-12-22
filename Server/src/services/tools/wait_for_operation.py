"""Observe existing native job owners; never start, resume or cancel their work."""

from __future__ import annotations

import asyncio
from contextvars import ContextVar
from dataclasses import dataclass
from typing import Annotated, Literal

from fastmcp import Context
from mcp.types import ToolAnnotations
from pydantic import Field

from core.config import config
from models.models import MCPResponse
from models.response_lifetime import ResponsePollLifetime
from models.unity_response import normalize_unity_response
from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
from services.tools.test_job_wait import test_job_wait_deadline
from transport.legacy.unity_connection import (
    async_send_command_with_retry,
    get_authenticated_stdio_generation,
)
from transport.plugin_hub import PluginHub, http_request_budget
from transport.command_dispatch import CommandNotDispatchedError
from transport.command_budget import status_observation, _CommandBudget

JobKind = Literal["build", "package", "scenario", "recording", "auditor", "test"]
POLL_INTERVAL = 2.0
_status_read_deadline = ContextVar("status_read_deadline", default=None)
_COMMANDS = {
    "build": "manage_build",
    "package": "manage_packages",
    "scenario": "manage_play_scenario",
    "recording": "manage_recording",
    "auditor": "manage_project_auditor",
    "test": "get_test_job",
}
_TERMINAL = frozenset(
    {
        "succeeded",
        "failed",
        "cancelled",
        "skipped",
        "interrupted",
        "timed_out",
        "completed",
        "stopped",
        "unavailable",
    }
)


@dataclass(frozen=True, slots=True)
class ObservationTarget:
    instance: str
    session_id: str | None
    generation: str
    user_id: str | None


# Journal fallback stays bound to the same immutable observation identity.
operation_wait_target: ContextVar[ObservationTarget | None] = ContextVar(
    "operation_wait_target", default=None
)


def unavailable(reason: str) -> dict:
    response = {
        "success": False,
        "error": reason,
        "data": {"reason": reason, "native_job_unchanged": True},
    }
    if reason in {
        "observation_generation_changed",
        "observation_connection_unavailable_or_changed",
    }:
        response["hint"] = (
            "The observation connection changed. Re-select the same Unity instance and explicitly "
            "observe the same job_id again. This does not establish native job failure; do not "
            "restart or replay the operation."
        )
    return response


async def capture_target(
    ctx: Context, *, deadline: float | None = None
) -> ObservationTarget | None:
    instance = await get_unity_instance_from_context(ctx)
    if not isinstance(instance, str) or not instance:
        return None
    user_id = await ctx.get_state("user_id") if config.http_remote_hosted else None
    expected = await ctx.get_state("operation_wait_generation")
    session = (
        await ctx.get_state("unity_session_id") if config.transport_mode.lower() == "http" else None
    )
    original = await ctx.get_state("unity_discovered_endpoint")
    options = {}
    if original is not None and getattr(original, "id", None) == instance:
        if config.transport_mode.lower() == "http":
            session = getattr(original, "session_id", session)
        else:
            options["original"] = original
    target = await capture_observation_target(
        instance, session, user_id, deadline=deadline, **options
    )
    if target is None or expected is not None and expected != target.generation:
        return None
    captured = operation_wait_target.get()
    return target if captured is None or captured == target else None


async def capture_observation_target(
    instance: str,
    session: str | None,
    user_id: str | None,
    *,
    deadline: float | None = None,
    original=None,
) -> ObservationTarget | None:
    """Pin the authenticated generation for an already resolved instance and route."""
    if config.transport_mode.lower() == "http":
        identity = await PluginHub._read_identity(session) if isinstance(session, str) else None
        registry = PluginHub._registry
        registered = await registry.get_session(session) if identity and registry else None
        if (
            identity is None
            or identity.user_id != user_id
            or registered is None
            or registered.project_hash != instance.rpartition("@")[2]
        ):
            return None
        generation = identity.generation
    else:
        session = None
        generation = await get_authenticated_stdio_generation(
            instance, deadline=deadline, **({"original": original} if original is not None else {})
        )
    if not isinstance(generation, str) or not generation:
        return None
    return ObservationTarget(instance, session, generation, user_id)


async def fetch_status(target: ObservationTarget, kind: JobKind, job_id: str):
    command = _COMMANDS[kind]
    params = {"action": "status", "audit_id" if kind == "auditor" else "job_id": job_id}
    if kind == "test":
        params = {"job_id": job_id, "includeFailedTests": True, "page_size": 10}
    return await fetch_observation(target, command, params)


def _lost_status(
    kind, job_id, sent, reason="observation_connection_unavailable_or_changed", **details
):
    response = unavailable(reason)
    response["data"].update(kind=kind, job_id=job_id, status_frame_dispatched=sent, **details)
    response["data"]["next_read"] = {
        "tool": "wait_for_operation",
        "arguments": {"kind": kind, "job_id": job_id, "wait_timeout": 0},
    }
    return response


def expired_status(observation):
    dispatched = observation["status_frame_dispatched"]
    result = _lost_status(
        observation["kind"],
        observation["job_id"],
        dispatched,
        reason="observation_status_response_timeout"
        if dispatched
        else "observation_wait_expired_before_status",
        **{
            key: observation[key]
            for key in ("command_id", "session_id", "last_observation")
            if key in observation
        },
    )
    return result


async def _job_read(kind: JobKind, job_id: str, read) -> dict:
    marker = status_observation.get()
    if marker is not None:
        marker.update(status_frame_dispatched=False)
        marker.pop("command_id", None)
        marker.pop("session_id", None)
    try:
        native = await read
    except CommandNotDispatchedError:
        sent = False
        details = {}
    else:
        payload = (
            native.model_dump(exclude_none=True) if isinstance(native, MCPResponse) else native
        )
        data = payload.get("data") if isinstance(payload, dict) else None
        if (
            isinstance(data, dict)
            and payload.get("success") is False
            and (
                data.get("reason") == "observation_generation_changed"
                or data.get("reason") == "operation_target_changed"
                and data.get("dispatch") == "not_dispatched"
            )
        ):
            return _lost_status(kind, job_id, False, reason="observation_generation_changed")
        if (
            not isinstance(data, dict)
            or payload.get("success") is not False
            or data.get("command") != _COMMANDS[kind]
        ):
            return project_observation(kind, job_id, native)
        phase = data.get("reason")
        if (
            phase in {"command_deadline_exceeded", "command_not_dispatched"}
            or data.get("dispatch") == "not_dispatched"
        ):
            facts = {key: data[key] for key in ("command_id", "session_id", "phase") if key in data}
            if marker is not None and "last_observation" in marker:
                facts["last_observation"] = marker["last_observation"]
            return _lost_status(
                kind, job_id, False, reason=phase or "command_not_dispatched", **facts
            )
        if phase != "outcome_unknown":
            return project_observation(kind, job_id, native)
        sent = True
        details = {key: data[key] for key in ("command_id", "session_id", "phase") if key in data}
    if marker is not None and "last_observation" in marker:
        details["last_observation"] = marker["last_observation"]
    if sent and data.get("cause") == "timeout":
        return _lost_status(
            kind, job_id, sent, reason="observation_status_response_timeout", **details
        )
    return _lost_status(kind, job_id, sent, **details)


async def observe_status(target: ObservationTarget, kind: JobKind, job_id: str) -> dict:
    response = await _job_read(kind, job_id, fetch_status(target, kind, job_id))
    if (
        kind == "test"
        and response.get("success") is False
        and response.get("error") == "Test result page is unavailable or the cursor is invalid."
    ):
        # The wait selected the first failure page itself. Losing that optional
        # page does not invalidate the job's separately retained final summary.
        response = await _job_read(
            kind, job_id, fetch_observation(target, _COMMANDS[kind], {"job_id": job_id})
        )
        if response.get("success") and response["data"]["terminal"]:
            response["data"]["summary"]["result_page_available"] = False
    return response


async def fetch_observation(
    target: ObservationTarget, command: str, params: dict, *, deadline: float | None = None
):
    """Send one declared read against the captured authenticated generation."""
    from transport.unity_transport import capture_focus_observer

    observer = capture_focus_observer(target.instance, target.user_id, command, params)
    if deadline is None:
        deadline = _status_read_deadline.get()
    if target.session_id is not None:
        current = await PluginHub._read_identity(target.session_id)
        if (
            current is None
            or current.generation != target.generation
            or current.user_id != target.user_id
        ):
            return unavailable("observation_generation_changed")
        request = http_request_budget.get()
        timeout = PluginHub._command_timeouts(command, params)[1]
        budget = request.command_budget(command, timeout) if request else None
        if deadline is not None:
            budget = budget or _CommandBudget(deadline, command=command)
            budget.expires_at = min(budget.expires_at, deadline)
            if budget.remaining() <= 0:
                raise CommandNotDispatchedError("Status observation expired before dispatch")
        options = {"_budget": budget} if budget is not None else {}
        raw = await PluginHub.send_command(
            target.session_id, command, params, _expected_generation=target.generation, **options
        )
    else:
        raw = await async_send_command_with_retry(
            command,
            params,
            instance_id=target.instance,
            retry_on_reload=False,
            _expected_generation=target.generation,
            **({"_deadline": deadline} if deadline is not None else {}),
        )
    if observer is not None:
        observer(raw.model_dump() if isinstance(raw, MCPResponse) else raw)
    return raw


def project_observation(kind: JobKind, job_id: str, response) -> dict:
    if isinstance(response, MCPResponse):
        response = response.model_dump(exclude_none=True)
    # Direct HTTP reads retain the transport envelope; its success only
    # acknowledges the query, never completion of the enclosed native job.
    if kind == "test":
        from services.test_selectors import normalize_job_probe

        response = normalize_job_probe(response)
    else:
        response = normalize_unity_response(response)
    if not isinstance(response, dict):
        return unavailable("invalid_job_observation")
    data = response.get("data")
    if response.get("success") is not True:
        if (
            response.get("success") is False
            and kind == "package"
            and isinstance(data, dict)
            and data.get("job_id") == job_id
            and data.get("operation") in ("list_packages", "search_packages")
            and data.get("status") == "failed"
        ):
            # UPM query failures keep their direct ErrorResponse contract. A failed
            # identified job is still a successful observation of its native outcome.
            data = {**data, **{key: response[key] for key in ("error", "code") if key in response}}
        else:
            if isinstance(data, dict) and data.get("reason") == "observation_generation_changed":
                response = {
                    **response,
                    "hint": unavailable("observation_generation_changed")["hint"],
                }
            return response
    identity_key = "audit_id" if kind == "auditor" else "job_id"
    if not isinstance(data, dict) or data.get(identity_key) != job_id:
        return unavailable("job_observation_identity_mismatch")
    state = data.get("result" if kind == "build" else "state" if kind == "auditor" else "status")
    if not isinstance(state, str):
        return unavailable("invalid_job_observation")
    state = state.lower()
    test_settlement = None
    if kind == "test":
        from services.tools.run_tests import native_test_settlement

        test_settlement = native_test_settlement(data)
    scenario_cleanup_failed = (
        kind == "scenario"
        and data.get("phase") == "finished"
        and state in _TERMINAL
        and data.get("runner_resources_released") is False
    )
    batch_child_running = (
        kind == "build" and state == "cancelled" and bool(data.get("current_build"))
    )
    auditor_recovery = kind == "auditor" and data.get("recovery_required") is True
    auditor_observer_lost = (
        auditor_recovery
        and data.get("native_invoked") is True
        and data.get("native_owner_retained") is False
        and (
            data.get("reason") == "domain_reload_observer_lost"
            or data.get("results_unavailable_reason") == "audit_completion_unobserved"
        )
    )
    if test_settlement and test_settlement.requires_inspection or auditor_observer_lost:
        phase, terminal = "recovery_required", False
    elif (
        test_settlement
        and test_settlement.cleanup_pending
        or batch_child_running
        or data.get("phase") == "finalizing"
        or data.get("runner_resources_released") is False
        and state in _TERMINAL
        and not scenario_cleanup_failed
        or kind == "auditor"
        and data.get("native_owner_retained") is True
        and state in _TERMINAL
    ):
        phase, terminal = "finalizing", False
    elif (
        kind == "package"
        and data.get("operation") == "resolve"
        and isinstance(data.get("resolve"), dict)
        and data["resolve"].get("completion") == "unknown"
    ):
        phase, terminal = "unknown", False
    elif state in _TERMINAL or kind == "test" and state == "inconclusive":
        phase, terminal = "terminal", True
    elif state in {"pending", "queued", "starting", "waiting"}:
        phase, terminal = "waiting", False
    elif state in {"building", "running", "recording"}:
        phase, terminal = "running", False
    elif state == "unknown":
        phase, terminal = "unknown", False
    else:
        return unavailable("unsupported_job_observation")
    summary = terminal_summary(data, kind) if terminal or auditor_recovery else None
    if auditor_recovery:
        # This flag applies to the Editor. Only this job's own observer-loss
        # evidence establishes that it cannot settle without recovery.
        summary.update(
            recovery_required=True,
            recovery_action="inspect_native_work_then_restart_editor"
            if auditor_observer_lost
            else "inspect_native_work",
        )
    if test_settlement and test_settlement.requires_inspection:
        summary = {
            **terminal_summary(data, kind),
            "recovery": test_settlement.recovery.model_dump(exclude_none=True),
            "recovery_action": test_settlement.action,
        }
    if scenario_cleanup_failed:
        # The native owner has finished finalization. Polling cannot release its
        # retained resources; preserve its outcome and existing recovery semantics.
        summary["recovery"] = {
            "source": "play_scenario",
            "phase": "cleanup_failed",
            "reason": "scenario_resources_unreleased",
            "mode": "restart_required",
            "job_id": job_id,
            "message": (
                "The scenario finished without confirming release of its runner resources. "
                "Inspect the job's cleanup and report errors, then restart the Editor before "
                "starting native work."
            ),
        }
    return {
        "success": True,
        "data": {
            "kind": kind,
            "job_id": job_id,
            "phase": phase,
            "terminal": terminal,
            "job_status": state,
            "wait_status": "observed",
            "job": data,
            **({"summary": summary} if summary is not None else {}),
        },
    }


def terminal_summary(data: dict, kind: JobKind | None = None) -> dict:
    """Retain a compact sample from the observed terminal job without another read."""
    if kind == "scenario":
        from services.workflow_summaries import scenario_summary

        return scenario_summary(data)
    summary = {}
    if kind == "build" and data.get("recovery_required") is True:
        # The build owner sets this flag when a single build or any batch
        # child lost its native completion across reload. The job is terminal.
        summary.update(recovery_required=True, native_completion="unknown")
    for key in (
        "error",
        "reason",
        "output_path",
        "package_name",
        "package_version",
        "operation",
        "result_name",
        "result_version",
        "frames_recorded",
        "skipped_sample_slots",
        "elapsed_seconds",
        "diagnostic_count",
        "diagnostic_count_exact",
        "modules_failed",
        "modules_interrupted",
        "results_available",
        "result_availability",
        "observation_truncated",
        "clean",
    ):
        value = data.get(key)
        if type(value) in (str, bool, int, float):
            summary[key] = value[:1024] if isinstance(value, str) else value
    result = data.get("result")
    if isinstance(result, dict) and isinstance(result.get("summary"), dict):
        summary["counts"] = {
            key: result["summary"][key]
            for key in ("total", "passed", "failed", "skipped", "inconclusive", "durationSeconds")
            if type(result["summary"].get(key)) in (bool, int, float)
        }
    progress = data.get("progress")
    if isinstance(progress, dict) and isinstance(progress.get("failures_so_far"), list):
        failures = progress["failures_so_far"]
        summary["failures"] = [
            {
                key: row[key][:1024]
                for key in ("full_name", "message")
                if isinstance(row.get(key), str)
            }
            for row in failures[:10]
            if isinstance(row, dict)
        ]
        summary["failures_truncated"] = (
            len(failures) > 10 or progress.get("failures_capped") is True
        )
    return summary


@mcp_for_unity_tool(
    group="core",
    unity_target=None,
    description="Observe an existing test, build, package query/mutation/resolve, single scenario, recording, or Project Auditor job. "
    "Never starts, retries or cancels native work. wait_timeout bounds only this observation (0 is one poll). "
    "Reports waiting/running/finalizing/recovery_required/terminal/unknown with the original job evidence; a failed job is a valid observation. "
    "An authenticated connection is captured once; reload/disconnect requires a fresh explicit observation. "
    "Opt-in modern HTTP Tasks can durably retain this bounded wait; other clients receive ordinary polling results.",
    annotations=ToolAnnotations(
        title="Wait for Operation",
        readOnlyHint=True,
        destructiveHint=False,
        idempotentHint=True,
        openWorldHint=False,
    ),
)
async def wait_for_operation(
    ctx: Context,
    kind: JobKind,
    job_id: Annotated[str, Field(min_length=1, max_length=1024, pattern=r"^\S+$")],
    wait_timeout: Annotated[int, Field(strict=True, ge=0, le=60)] = 30,
) -> dict:
    if kind in {"scenario", "recording", "auditor", "test"} and (
        len(job_id) != 32 or any(c not in "0123456789abcdef" for c in job_id)
    ):
        return unavailable("invalid_scenario_job_id" if kind == "scenario" else "invalid_job_id")
    loop = asyncio.get_running_loop()
    deadline = test_job_wait_deadline.get()
    own_deadline = loop.time() + wait_timeout
    if deadline is None or wait_timeout and own_deadline < deadline:
        deadline = own_deadline
    marker = {
        "command": _COMMANDS[kind],
        "kind": kind,
        "job_id": job_id,
        "status_frame_dispatched": False,
    }
    if (request := http_request_budget.get()) is not None:
        request.budget.status_read = marker
    try:
        capture_deadline = deadline if wait_timeout else None
        async with asyncio.timeout_at(capture_deadline):
            target = await capture_target(ctx, deadline=capture_deadline)
    except TimeoutError:
        return expired_status(marker)
    if target is None:
        return _lost_status(kind, job_id, False)
    response = None
    async with ResponsePollLifetime() as lifetime:
        while True:
            remaining = deadline - loop.time()
            if wait_timeout > 0 and remaining <= 0:
                break
            token = _status_read_deadline.set(deadline if wait_timeout else None)
            dispatch_token = status_observation.set(marker)
            try:
                response = await lifetime.fetch(
                    observe_status(target, kind, job_id), remaining if wait_timeout else None
                )
            except TimeoutError:
                return expired_status(marker)
            finally:
                status_observation.reset(dispatch_token)
                _status_read_deadline.reset(token)
            if (
                not response.get("success")
                or not wait_timeout
                or response["data"]["phase"] in {"terminal", "unknown", "recovery_required"}
            ):
                return response
            # An outer deadline or a later transport failure can outlive this
            # poll's response reservation. Only keep bounded status facts there.
            marker["last_observation"] = {
                key: value
                for key in ("kind", "job_id", "phase", "terminal", "job_status", "wait_status")
                if isinstance((value := response["data"].get(key)), bool)
                or (isinstance(value, str) and len(value) <= 256)
            }
            remaining = deadline - loop.time()
            if remaining > 0:
                await asyncio.sleep(min(POLL_INTERVAL, remaining))
        if response is None:
            return expired_status(marker)
        response["data"]["wait_status"] = "expired"
        return response

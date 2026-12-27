from __future__ import annotations

import asyncio
import logging
import math
import os
import time
import uuid
from collections.abc import Awaitable, Callable
from utils.script_paths import observed_script_path, script_source_candidates, split_script_path
from typing import Annotated, Any, Literal

from fastmcp import Context
from mcp.types import ToolAnnotations
from pydantic import Field

from models import MCPResponse
from models.unity_response import (
    parse_editor_target,
    start_was_refused,
    result_delivery_uncertain,
    script_delivery_unconfirmed,
)
from models.response_lifetime import ResponsePollLifetime
from models.source_freshness import parse_freshness
from services.compile_projection import bind_refresh_dispatch, compile_targets_agree
from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
import transport.unity_transport as unity_transport
from transport.plugin_hub import extend_http_request_deadline
from transport.command_timeout import (
    MAX_COMMAND_TIMEOUT,
    configured_wait_timeout,
    stdio_request_deadline as refresh_request_deadline,
)
from transport.command_budget import command_outcome_unknown
from transport.native_arbitration import VerifiedNotDispatched, wait_for_dispatch
import transport.legacy.unity_connection as _legacy_conn
from services.state.external_changes_scanner import external_changes_scanner
import services.resources.editor_state as editor_state
from models.native_recovery import parse_coordination
from services.tools.get_compile_job import (
    compile_follow_up,
    observed_compile_cycle,
    reconcile_compile_history,
    parse_compile_job,
    read_compile_job,
    unknown_compile_job,
)

logger = logging.getLogger(__name__)

REFRESH_READY_TIMEOUT_SECONDS = 300.0


def refresh_selection_timeout() -> MCPResponse:
    return MCPResponse(
        success=False,
        error="Refresh observation budget expired before dispatch.",
        hint="retry",
        data={
            "reason": "command_deadline_exceeded",
            "phase": "selection",
            "dispatch": "not_dispatched",
        },
    )


class _EditorChanged(Exception):
    """The acknowledgement and follow-up refer to different Editor processes."""


class _ObservationUnavailable(Exception):
    """Reject a replacement without retaining its payload or losing prior evidence."""


def _in_pytest() -> bool:
    """Return True when running inside pytest to avoid polling unmocked resources."""
    return "PYTEST_CURRENT_TEST" in os.environ


async def wait_for_editor_ready(
    ctx: Context,
    timeout_s: float | None = None,
    *,
    expected_target: tuple[str, str] | None = None,
    on_observation: Callable[[dict[str, Any] | None], Awaitable[None]] | None = None,
) -> tuple[bool, float]:
    """Poll editor_state until Unity is ready for tool calls.

    Returns (ready, elapsed_seconds), stopping early on native recovery_required.
    Treats exceptions from
    get_editor_state as "not ready yet" so the loop survives transient
    connection errors during domain reload.
    """
    if timeout_s is None:
        timeout_s = configured_wait_timeout(
            "UNITY_MCP_EDITOR_READY_TIMEOUT", REFRESH_READY_TIMEOUT_SECONDS
        )
    if not math.isfinite(timeout_s) or timeout_s <= 0:
        return (False, 0.0)
    extend_http_request_deadline(timeout_s)
    if _in_pytest():
        return (True, 0.0)

    start = time.monotonic()
    deadline = start + timeout_s
    observation_timeout = None

    async def notify_observer(data, remaining):
        nonlocal observation_timeout
        if on_observation is None:
            return
        try:
            await asyncio.wait_for(on_observation(data), timeout=remaining)
        except TimeoutError as error:
            if data is None or data["advice"].get("ready_for_tools") is not True:
                observation_timeout = error
            # Optional evidence collection cannot erase observed readiness.

    async def read_state():
        try:
            response = await asyncio.wait_for(
                editor_state.get_editor_state_authoritative(
                    ctx, **({"expected_target": expected_target} if expected_target else {})
                ),
                timeout=max(0.0, deadline - time.monotonic()),
            )
            state = response.model_dump() if hasattr(response, "model_dump") else response
            if (
                expected_target
                and isinstance(state, dict)
                and state.get("error") == "editor_generation_mismatch"
            ):
                raise _EditorChanged()
            data = (
                state.get("data")
                if isinstance(state, dict) and state.get("success") is True
                else None
            )
            if not isinstance(data, dict) or not isinstance(data.get("advice"), dict):
                raise _ObservationUnavailable()
        except _EditorChanged:
            raise
        except Exception:
            raise _ObservationUnavailable() from None
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise _ObservationUnavailable()
        # Commit replacement ownership only once the observer has consumed the
        # state. Expired replies must not release the summary still being delivered.
        await notify_observer(data, remaining)
        return data

    async with ResponsePollLifetime() as observations:
        try:
            while time.monotonic() < deadline:
                data = advice = None
                try:
                    # read_state bounds both awaits with the same absolute deadline.
                    data = await observations.fetch(read_state(), timeout=None)
                except _ObservationUnavailable:
                    remaining = deadline - time.monotonic()
                    if remaining <= 0:
                        break
                    await notify_observer(None, remaining)
                if observation_timeout is not None:
                    # Adopt consumed evidence before the caller handles this timeout.
                    break
                advice = data.get("advice") if isinstance(data, dict) else None
                observed_ready = isinstance(advice, dict) and advice.get("ready_for_tools") is True
                if isinstance(advice, dict) and "recovery_required" in (
                    advice.get("blocking_reasons") or []
                ):
                    return (False, time.monotonic() - start)
                if observed_ready:
                    return (True, time.monotonic() - start)
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                await asyncio.sleep(min(0.25, remaining))
        finally:
            if on_observation is None:
                observations.discard()

    if observation_timeout is not None:
        raise observation_timeout
    return (False, time.monotonic() - start)


def is_reloading_rejection(resp: Any) -> bool:
    """Recognize a reported refusal for conservative acknowledgement decisions.

    Handler dictionaries are not proof of zero dispatch; retry requires the
    separate typed local-preflight check.
    """
    if isinstance(resp, MCPResponse):
        return (
            not resp.success
            and isinstance(resp.data, dict)
            and resp.data.get("reason") == "reloading"
            and resp.hint == "retry"
        )
    if not isinstance(resp, dict) or resp.get("success"):
        return False
    data = resp.get("data") or {}
    return (
        isinstance(data, dict) and data.get("reason") == "reloading" and resp.get("hint") == "retry"
    )


def _is_preflight_reload(resp: Any) -> bool:
    # Handler data can conservatively prevent acknowledgement, but never prove
    # zero dispatch. Only the transport's in-process preflight model can retry.
    return isinstance(resp, MCPResponse) and is_reloading_rejection(resp)


def _refused(response: Any) -> bool:
    value = response.model_dump() if isinstance(response, MCPResponse) else response
    return (
        isinstance(value, dict)
        and value.get("success") is False
        and (start_was_refused(value) or is_reloading_rejection(value))
    )


def is_connection_lost_after_send(resp: Any) -> bool:
    """True when a mutation's response indicates TCP was lost after command was sent.

    Script mutations trigger domain reload which kills the TCP connection.
    The mutation was likely executed but the response was lost.
    """
    if _refused(resp):
        return False
    if isinstance(resp, dict):
        if resp.get("success"):
            return False
        err = (resp.get("error") or resp.get("message") or "").lower()
    else:
        if getattr(resp, "success", None):
            return False
        err = (getattr(resp, "error", "") or "").lower()
    return "connection closed" in err or "disconnected" in err or "aborted" in err


async def send_mutation(
    ctx: Context,
    unity_instance: str | None,
    command: str,
    params: dict[str, Any],
    *,
    verify_after_disconnect: Callable[[], Awaitable[dict | None]] | None = None,
) -> dict | Any:
    from services.reference_graph.mutation_tracking import tracked_mutation

    return await tracked_mutation(
        ctx,
        unity_instance,
        command,
        params,
        lambda: _send_mutation(
            ctx, unity_instance, command, params, verify_after_disconnect=verify_after_disconnect
        ),
    )


async def _send_mutation(
    ctx: Context,
    unity_instance: str | None,
    command: str,
    params: dict[str, Any],
    *,
    verify_after_disconnect: Callable[[], Awaitable[dict | None]] | None = None,
) -> dict | Any:
    """Send a non-idempotent mutation with reload recovery.

    Handles the full retry/recovery pattern for script mutations:
    1. Send with retry_on_reload=False (don't re-send if Unity is reloading)
    2. If a typed local transport preflight refused before dispatch → wait + retry once
    3. If connection lost after send → wait + verify via callback
    4. Wait for editor readiness after successful or disconnected mutations

    Args:
        verify_after_disconnect: read-only async callable returning a replacement
            response dict if the mutation was verified after connection loss,
            or None to keep the original error response.
    """
    resp = await unity_transport.send_with_unity_instance(
        _legacy_conn.async_send_command_with_retry,
        unity_instance,
        command,
        params,
        retry_on_reload=False,
        _preserve_local_response=True,
    )
    if _is_preflight_reload(resp):
        ready, _ = await wait_for_editor_ready(ctx)
        if not ready:
            return resp
        resp = await unity_transport.send_with_unity_instance(
            _legacy_conn.async_send_command_with_retry,
            unity_instance,
            command,
            params,
            retry_on_reload=False,
            _preserve_local_response=True,
        )
    if (
        isinstance(resp, dict)
        and resp.get("success") is False
        and resp.get("hint") == "select_instance"
        and isinstance(resp.get("data"), dict)
        and resp["data"].get("reason") == "instance_selection_required"
    ):
        # Selection failed before dispatch; polling cannot select an instance.
        return resp
    if _refused(resp) and not is_reloading_rejection(resp):
        return resp
    raw_error = str(
        (resp.get("error") or resp.get("message") or "")
        if isinstance(resp, dict)
        else getattr(resp, "error", "")
    ).lower()
    if is_connection_lost_after_send(resp) or "timeout" in raw_error or "timed out" in raw_error:
        from services.reference_graph.mutation_tracking import mark_uncertain_dispatch

        mark_uncertain_dispatch()
    if is_connection_lost_after_send(resp) and verify_after_disconnect:
        ready, _ = await wait_for_editor_ready(ctx)
        verified = await verify_after_disconnect()
        if verified is not None:
            resp = verified
            if ready and verified.get("success") is True:
                # Verification only reads state; it cannot schedule another reload.
                return resp
    failed = (
        resp.get("success") is False
        if isinstance(resp, dict)
        else (isinstance(resp, MCPResponse) and resp.success is False)
    )
    error = (
        (resp.get("error") or resp.get("message") or "")
        if isinstance(resp, dict)
        else (getattr(resp, "error", "") or getattr(resp, "message", "") or "")
    )
    timed_out = "timeout" in error.lower() or "timed out" in error.lower()
    if (
        failed
        and not timed_out
        and not is_connection_lost_after_send(resp)
        and not is_reloading_rejection(resp)
    ):
        # Return definitive tool errors without delaying them behind an
        # unrelated readiness poll. Timeouts can occur after a mutation was
        # sent, so keep their readiness wait alongside reload/disconnect recovery.
        return resp
    await wait_for_editor_ready(ctx)
    return resp


async def prepare_edit_recovery(
    unity_instance: str | None,
    params: dict[str, Any],
    send_preview: Callable[[dict[str, Any]], Awaitable[Any]],
) -> tuple[str | None, str | None] | dict[str, Any]:
    """Retain only exact native digests, inside the caller's existing request budget.

    Preparation is read-only and uses the same native engine/options as the write.
    Older editors may not support it; their original edit route stays available,
    but a lost write response cannot be confirmed without a complete proposal.
    Cancellation propagates so preparation cannot admit a write after cancellation.
    """
    from services.tools.script_apply_edits import _prepared_handoff

    try:
        preview = {
            **params,
            "action": "preview_text_edits"
            if params["action"] == "apply_text_edits"
            else "preview_edit",
            "options": {**(params.get("options") or {}), "preview": True},
        }
        response = await send_preview(preview)
        if script_delivery_unconfirmed(response):
            # The compatibility fallback is for unsupported previews. An explicit
            # refusal or uncertain delivery must not authorize another dispatch.
            if isinstance(response, dict) and response.get("success") is False:
                return response
            return {"success": False, "error": "unconfirmed_script_preview"}
        prepared = await _prepared_handoff(
            response,
            unity_instance,
            script_source_candidates(params["name"], params["path"]),
            include_diff=False,
        )
        if prepared.get("code") == "ambiguous_script_signature":
            return prepared
        if prepared.get("success"):
            data = prepared["data"]
            original = data["original_sha256"]
            precondition = params.get("precondition_sha256")
            if precondition is None or original == precondition.lower():
                # Pin the write and its recovery read to the file selected by the native preview.
                params["name"], params["path"] = split_script_path(data["path"])
                return original, data["candidate_sha256"]
    except Exception as exc:
        logger.debug("Exact edit recovery preparation unavailable: %r", exc)
    return None, None


async def verify_edit_by_sha(
    unity_instance: str | None,
    name: str,
    path: str,
    pre_sha: str | None,
    *,
    expected_sha: str | None = None,
) -> bool:
    """Confirm the expected result, never infer ownership from an arbitrary change."""
    if not pre_sha or not expected_sha:
        return False
    try:
        verify = await unity_transport.send_with_unity_instance(
            _legacy_conn.async_send_command_with_retry,
            unity_instance,
            "manage_script",
            {"action": "get_sha", "name": name, "path": path},
        )
        if isinstance(verify, dict) and verify.get("success"):
            new_sha = (verify.get("data") or {}).get("sha256")
            return bool(
                observed_script_path(name, path, verify)
                and new_sha
                and new_sha == expected_sha
                and new_sha != pre_sha
            )
    except Exception as exc:
        logger.debug(
            "Failed to verify edit after disconnect for %s at %s: %r",
            name,
            path,
            exc,
        )
    return False


@mcp_for_unity_tool(
    description=(
        "Refresh assets and optionally request compilation. Reports no_op when nothing was dispatched, "
        "compilation.status and last_successful_compilation separately from Editor readiness. "
        "wait_for_ready waits for native readiness, not background scan coverage or source-revision proof. "
        "Timeout retains the latest evidence and its age; it does not replay or cancel native work."
    ),
    annotations=ToolAnnotations(
        title="Refresh Unity",
        destructiveHint=True,
    ),
)
async def refresh_unity(
    ctx: Context,
    mode: Annotated[Literal["if_dirty", "force"], "Refresh mode"] = "if_dirty",
    scope: Annotated[Literal["assets", "scripts", "all"], "Refresh scope"] = "all",
    compile: Annotated[Literal["none", "request"], "Whether to request compilation"] = "none",
    force_recompile: Annotated[
        bool, "Request a clean compilation; requires scope=scripts and compile=request"
    ] = False,
    wait_for_ready: Annotated[
        bool,
        "If true, wait until mcpforunity://editor/state reports data.advice.ready_for_tools true",
    ] = True,
    timeout_seconds: Annotated[
        float,
        Field(strict=True, ge=1, le=MAX_COMMAND_TIMEOUT, allow_inf_nan=False),
        "Total refresh/readiness observation budget in seconds; expiry does not undo native work",
    ] = REFRESH_READY_TIMEOUT_SECONDS,
) -> MCPResponse | dict[str, Any]:
    if type(force_recompile) is not bool or (
        force_recompile and (scope != "scripts" or compile != "request")
    ):
        return MCPResponse(
            success=False, error="force_recompile requires scope=scripts and compile=request"
        )
    if (
        isinstance(timeout_seconds, bool)
        or not isinstance(timeout_seconds, (int, float))
        or not 1 <= timeout_seconds <= MAX_COMMAND_TIMEOUT
        or not math.isfinite(timeout_seconds)
    ):
        return MCPResponse(
            success=False, error="timeout_seconds must be a finite number from 1 to 86400."
        )
    deadline = time.monotonic() + timeout_seconds
    request_deadline = refresh_request_deadline.get()
    if request_deadline is not None:
        deadline = min(deadline, request_deadline)
    extend_http_request_deadline(timeout_seconds + 5.0)

    async def select_instance():
        selected = await get_unity_instance_from_context(ctx)
        dirty = selected or await editor_state.infer_single_instance_id(ctx)
        return selected, dirty

    try:
        unity_instance, dirty_instance = await asyncio.wait_for(
            select_instance(), timeout=max(0.0, deadline - time.monotonic())
        )
    except TimeoutError:
        return refresh_selection_timeout()
    dirty_snapshot = (
        external_changes_scanner.capture_dirty_state(dirty_instance) if dirty_instance else None
    )

    remaining = deadline - time.monotonic()
    if remaining <= 0:
        return refresh_selection_timeout()
    params: dict[str, Any] = {
        "mode": mode,
        "scope": scope,
        "compile": compile,
        # Explicit compilation needs the native start barrier. For an asset refresh,
        # wait on the server instead: the native wait cannot survive domain reload
        # while a server-side wait can reconnect to the original Editor.
        "wait_for_ready": bool(wait_for_ready and compile == "request"),
        "timeout_seconds": remaining,
    }

    compile_id = uuid.uuid4().hex if compile == "request" else None
    if force_recompile:
        params["force_recompile"] = True
    if compile_id is not None:
        params["compile_id"] = compile_id
    compilation = unknown_compile_job(compile_id, "tracking_unsupported") if compile_id else None
    compilation_observed_at = None
    compilation_observation_error = None
    observed_source = None
    readiness = None
    resulting_state = None
    native_coordination = None

    def with_compilation(value):
        payload = value.model_dump() if isinstance(value, MCPResponse) else dict(value)
        data = dict(payload["data"]) if isinstance(payload.get("data"), dict) else {}
        # Derive the goal from the identity-checked cycle before interpreting no-op status.
        if compile_id is not None:
            data["compilation_goal_satisfied"] = observed_compile_cycle(compilation)
        if (
            payload.get("success") is True
            and data.get("refresh_triggered") is False
            and data.get("compile_requested") is False
            and data.get("compilation_goal_satisfied") is not True
        ):
            data["no_op"] = True
            data.setdefault(
                "reason",
                "scripts_scope_without_compile_request"
                if scope == "scripts" and compile == "none"
                else "no_work_dispatched",
            )
            payload["message"] = "No refresh or compilation was dispatched."
        if readiness is not None:
            data["readiness"] = readiness
            if native_coordination is not None:
                data["native_coordination"] = native_coordination
            if resulting_state is not None:
                data["resulting_state"] = resulting_state
            if readiness["ready"]:
                data["hint"] = (
                    "Editor is ready for tools. Inspect compilation.status for compiler status; "
                    "readiness does not confirm a source revision."
                    if compile_id is not None
                    else "Editor is ready for tools."
                )
        if compile_id is not None:
            reconcile_compile_history(compilation)
            data["last_successful_compilation"] = compilation["last_successful_compilation"]
            data["compilation"] = compilation
            if observed_source is not None:
                data["source_freshness"] = observed_source.model_dump(by_alias=True)
            native = data.get("native_coordination")
            requires_recovery = (
                data.get("reason") == "recovery_required"
                or (
                    isinstance(native, dict)
                    and "recovery_required" in (native.get("phase"), native.get("reason"))
                )
                or "recovery_required" in ((readiness or {}).get("blocking_reasons") or [])
            )
            if compilation["reason"] == "not_dispatched" and not requires_recovery:
                data.pop("follow_up", None)
            else:
                data["follow_up"] = compile_follow_up(
                    compilation,
                    unity_instance or dirty_instance,
                    recovery_required=requires_recovery,
                    source=parse_freshness(data["source_freshness"])
                    if data.get("source_freshness") is not None
                    else None,
                )
            data["source_revision_confirmed"] = False
            if native_coordination is None and compilation["native_coordination"] is not None:
                data["native_coordination"] = compilation["native_coordination"]
            data["compilation_observation_age_seconds"] = (
                max(0.0, time.monotonic() - compilation_observed_at)
                if compilation_observed_at is not None
                else None
            )
            if compilation_observation_error is not None:
                data["compilation_observation_error"] = compilation_observation_error
        if compile_id is not None and dirty_snapshot is not None:
            current = external_changes_scanner.capture_dirty_state(dirty_instance)
            if current is not None and dirty_snapshot.observed_change(current):
                data["concurrent_external_changes"] = True
        payload["data"] = data
        return MCPResponse(**payload)

    recovered_from_disconnect = False
    # Response grace cannot authorize a late import. Keep the original deadline
    # through the final write and never replay a refresh on reload (issue #577).
    try:
        response = await wait_for_dispatch(
            unity_transport.send_with_unity_instance(
                _legacy_conn.async_send_command_with_retry,
                unity_instance,
                "refresh_unity",
                params,
                retry_on_reload=False,
                _deadline=deadline,
            ),
            timeout=max(0.0, deadline - time.monotonic()),
            command="refresh_unity",
            starting=True,
            on_refusal=None,
            deadline=deadline,
        )
    except TimeoutError:
        # Expiry bounds observation, not native side effects. Never replay the write.
        if compile_id is not None:
            compilation = unknown_compile_job(compile_id, "observation_unavailable")
        return with_compilation(
            MCPResponse(
                **command_outcome_unknown(
                    "refresh_unity",
                    "observation deadline expired",
                    cause="timeout",
                    phase="dispatch",
                )
            )
        )

    # A domain reload may lose the response after dispatch. Recover readiness
    # without replaying the refresh; execution remains unconfirmed in that case.
    # Convert MCPResponse to dict if needed
    response_dict = (
        response
        if isinstance(response, dict)
        else (response.model_dump() if hasattr(response, "model_dump") else response.__dict__)
    )
    response_dict = bind_refresh_dispatch(response_dict, response_dict)
    native_data = response_dict.get("data")
    target = parse_editor_target(native_data)
    if compile_id and target is None:
        target = parse_editor_target(response_dict)

    def identity_error():
        nonlocal compilation, compilation_observed_at
        if compile_id:
            compilation = unknown_compile_job(compile_id, "observation_unavailable")
            compilation_observed_at = None
        return with_compilation(
            MCPResponse(
                success=False,
                error="refresh_editor_identity_unverified",
                message="Refresh was acknowledged, but the original Editor could not be verified. Inspect its state before retrying.",
                data={
                    **(native_data if not compile_id and isinstance(native_data, dict) else {}),
                    "reason": "editor_generation_mismatch",
                },
            )
        )

    # A prior or contradictory ledger entry cannot acknowledge a refused start.
    failed = not response_dict.get("success", True)
    refused = (
        isinstance(response, VerifiedNotDispatched)
        or start_was_refused(response_dict)
        or is_reloading_rejection(response_dict)
    )
    uncertain = failed and result_delivery_uncertain(native_data)
    if compile_id and not compile_targets_agree(dirty_instance, response_dict):
        if not refused and not failed:
            return identity_error()
        # Keep a refusal or lost delivery distinct from an acknowledgement.
        # No foreign target may be used to resume readiness or job observation.
        detail = dict(native_data) if isinstance(native_data, dict) else {}
        for key in ("editor_target", "unity_instance", "source_freshness", "native_coordination"):
            detail.pop(key, None)
        response_dict = {**response_dict, "data": detail}
        uncertain = True
    if refused or uncertain:
        if compile_id:
            compilation = unknown_compile_job(
                compile_id, "not_dispatched" if refused else "observation_unavailable"
            )
        return with_compilation({**response_dict, "success": False})
    if compile_id and isinstance(native_data, dict):
        compilation = parse_compile_job(
            native_data.get("compilation"),
            compile_id,
            last_successful_compilation=native_data.get("last_successful_compilation"),
        )
        if compilation["reason"] != "tracking_unsupported":
            compilation_observed_at = time.monotonic()
    if failed:
        err = (response_dict.get("error") or response_dict.get("message") or "").lower()
        is_connection_lost = is_connection_lost_after_send(response_dict) or (
            ("timeout" in err or "timed out" in err) and compile == "request"
        )
        if (
            compile_id is not None
            and is_connection_lost
            and not is_reloading_rejection(response_dict)
            and compilation["reason"] == "tracking_unsupported"
        ):
            compilation = unknown_compile_job(compile_id, "observation_unavailable")
        # A rejected command never ran. Later readiness cannot prove refresh success.
        # Only an ambiguous lost response may recover, without replaying the write.
        if is_reloading_rejection(response_dict) or not wait_for_ready or not is_connection_lost:
            return with_compilation(MCPResponse(**response_dict))
        recovered_from_disconnect = True

    if (
        not compile_id
        and wait_for_ready
        and isinstance(native_data, dict)
        and "editor_target" in native_data
    ):
        if target is None or (
            dirty_instance and "@" in dirty_instance and dirty_instance != target[0]
        ):
            return identity_error()
    compile_polled = False
    last_compile_poll = None

    async def read_observed_compile():
        evidence = {}
        observed = await read_compile_job(
            target[0] if target else unity_instance,
            compile_id,
            evidence=evidence,
            expected_target=target,
        )
        if (
            target
            and compilation["session_id"]
            and observed["session_id"]
            and observed["session_id"] != compilation["session_id"]
        ):
            raise _EditorChanged()
        if (
            observed["outcome"] == "unknown"
            and observed["state"] == "finished"
            and observed["session_id"] is None
        ):
            raise _ObservationUnavailable(observed["reason"])
        source = evidence.get("source_freshness")
        if source is not None and source.session_id and source.session_id != observed["session_id"]:
            source = None
        return observed, source

    async def observe_refresh(state):
        nonlocal compilation, compilation_observed_at, compilation_observation_error
        nonlocal readiness, resulting_state, compile_polled, last_compile_poll
        nonlocal native_coordination, observed_source
        advice = state.get("advice") if isinstance(state, dict) else None
        observed_ready = isinstance(advice, dict) and advice.get("ready_for_tools") is True
        if isinstance(advice, dict):
            native = parse_coordination(state.get("native_coordination"))
            native_coordination = native.model_dump() if native is not None else None
            readiness = {
                "ready": observed_ready,
                "blocking_reasons": advice.get("blocking_reasons"),
                "warnings": advice.get("warnings", []),
            }
            if native is not None and native.recovery_action is not None:
                readiness["next_action"] = native.recovery_action
            if "recovery_required" in (advice.get("blocking_reasons") or []):
                readiness["next_action"] = (
                    native.recovery_action if native is not None else None
                ) or "inspect_native_work"
            activity = state.get("activity")
            phase = activity.get("phase") if isinstance(activity, dict) else None
            if isinstance(phase, str) and phase:
                resulting_state = phase
        if (
            compile_id is None
            or (not recovered_from_disconnect and compilation["reason"] == "tracking_unsupported")
            # A compiler finish can precede native release. At the ready edge,
            # observe that status once more within the same remaining budget.
            or (not observed_ready and compile_polled and compilation["state"] == "finished")
            or (
                not observed_ready
                and last_compile_poll is not None
                and time.monotonic() - last_compile_poll < 1.0
            )
        ):
            return
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            return
        last_compile_poll = time.monotonic()
        # Also retain this marker if the outer readiness budget cancels the read.
        compilation_observation_error = "observation_unavailable"
        try:
            observed, source = await compile_observations.fetch(
                read_observed_compile(), timeout=min(1.0, remaining)
            )
            reconcile_compile_history(observed, compilation)
            compilation = observed
            observed_source = source
            compilation_observed_at = time.monotonic()
            compilation_observation_error = None
            compile_polled = True
        except _EditorChanged:
            raise
        except _ObservationUnavailable as error:
            compilation_observation_error = str(error)
        except Exception:
            # A failed read cannot erase previously observed compiler evidence.
            compilation_observation_error = "observation_unavailable"

    async with ResponsePollLifetime() as compile_observations:
        # Optional server-side wait loop (defensive): if Unity tool doesn't wait or returns quickly,
        # poll the canonical editor_state resource until ready or timeout.
        ready_confirmed = False
        if wait_for_ready:
            readiness = {"ready": False, "blocking_reasons": None, "warnings": []}
            remaining = deadline - time.monotonic()
            if remaining > 0:
                try:
                    from services.state.external_changes_scanner import force_external_scan

                    with force_external_scan():
                        ready_confirmed, _ = await wait_for_editor_ready(
                            ctx,
                            timeout_s=remaining,
                            on_observation=observe_refresh,
                            **({"expected_target": target} if target else {}),
                        )
                except _EditorChanged:
                    return identity_error()
                except TimeoutError:
                    pass  # The observer shares the readiness deadline; never extend it.
            readiness["ready"] = ready_confirmed

            if not ready_confirmed and "recovery_required" in (
                readiness.get("blocking_reasons") or []
            ):
                native_detail = (native_coordination or {}).get("recovery") or {}
                return with_compilation(
                    MCPResponse(
                        success=False,
                        error="recovery_required",
                        message=native_detail.get("message")
                        or "Editor readiness is blocked by native work requiring inspection. Do not repeat the refresh.",
                        data={
                            **(native_data if isinstance(native_data, dict) else {}),
                            "reason": "recovery_required",
                            "timeout": False,
                            "retryable": False,
                            "recovery_action": readiness["next_action"],
                        },
                    )
                )

            # If we timed out without confirming readiness, log and return failure
            if not ready_confirmed:
                logger.warning(
                    "refresh_unity: Timed out after %ss waiting for editor to become ready",
                    timeout_seconds,
                )
                return with_compilation(
                    MCPResponse(
                        success=False,
                        message=f"Timed out after {timeout_seconds:g}s waiting for editor readiness; inspect dispatch and compilation evidence.",
                        data={
                            **(native_data if isinstance(native_data, dict) else {}),
                            "timeout": True,
                            "wait_seconds": timeout_seconds,
                        },
                    )
                )

        if (
            compile_id
            and wait_for_ready
            and not compile_polled
            and (recovered_from_disconnect or compilation["reason"] != "tracking_unsupported")
        ):
            try:
                await observe_refresh(None)
            except _EditorChanged:
                return identity_error()

        # A dispatch-only response does not confirm import. Acknowledge only the edits
        # observed before dispatch, leaving concurrent or subsequently sampled edits dirty.
        response_data = response_dict.get("data")
        refresh_performed = (
            response_dict.get("success") is True
            and scope in ("assets", "all")
            and (
                not isinstance(response_data, dict)
                or response_data.get("refresh_triggered") is not False
            )
        )
        if ready_confirmed and refresh_performed and dirty_snapshot is not None:
            external_changes_scanner.clear_dirty(dirty_instance, expected=dirty_snapshot)

        if recovered_from_disconnect:
            return with_compilation(
                MCPResponse(
                    success=True,
                    message="Editor is ready after the refresh response was lost; refresh execution is unconfirmed.",
                    data={"recovered_from_disconnect": True},
                )
            )

        return with_compilation(
            MCPResponse(**response_dict) if isinstance(response, dict) else response
        )

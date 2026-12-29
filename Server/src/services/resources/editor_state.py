import asyncio
import logging
import os
import time
from pathlib import Path
from typing import Literal, Any

from fastmcp import Context
from pydantic import BaseModel, Field, StrictBool

from core.config import config
from models import MCPResponse
from models.unity_response import parse_editor_target
from models.native_recovery import NativeRecovery, parse_coordination
from models.response_limits import response_limit_error
from services.registry import mcp_for_unity_resource
from services.registry.action_catalog import OBSERVATION_META, EDITOR_STATE_OBSERVATION
from services.tools import get_unity_instance_from_context
from services.tools.immutable_json import prepare_json_copy
from services.tools.shared_tool_reads import SharedReadCapacityError, SharedToolReads
from services.state.external_changes_scanner import external_changes_scanner
import transport.unity_transport as unity_transport
from transport.editor_state_store import EditorStateClock
from transport.legacy.unity_connection import (
    async_send_command_with_retry,
    get_authenticated_stdio_generation,
    run_discovery,
)
from transport.plugin_hub import PluginHub
from transport.local_http_target import configured_default, select_local_session
from transport.local_project_context import selected_project_matches

logger = logging.getLogger("mcp-for-unity-server")

# Ordinary stdio resources may share an authenticated raw snapshot for 1s.
# Authoritative preflight always bypasses and invalidates this bounded cache.
_stdio_state_reads: SharedToolReads[Any] = SharedToolReads(
    freshness_s=1.0, retention_s=1.0, max_entries=128, copy_preparer=prepare_json_copy
)


class EditorStateUnity(BaseModel):
    instance_id: str | None = None
    unity_version: str | None = None
    project_id: str | None = None
    platform: str | None = None
    is_batch_mode: bool | None = None


class EditorStatePlayMode(BaseModel):
    is_playing: bool | None = None
    is_paused: bool | None = None
    is_changing: bool | None = None


class EditorStateActiveScene(BaseModel):
    path: str | None = None
    guid: str | None = None
    name: str | None = None
    handle: int | None = None
    lifetime_epoch: str | None = None


class EditorStateEditor(BaseModel):
    is_focused: bool | None = None
    play_mode: EditorStatePlayMode | None = None
    active_scene: EditorStateActiveScene | None = None


class EditorStateActivity(BaseModel):
    phase: str | None = None
    since_unix_ms: int | None = None
    reasons: list[str] | None = None


class EditorStateCompileSummary(BaseModel):
    tracking_schema: str | None = None
    session_id: str | None = None
    generation: int | None = None
    outcome: Literal["success", "failed", "unknown"] = "unknown"
    state: str | None = None
    reason: str | None = None
    assembly_count: int | None = None
    collection_complete: bool | None = None
    started_at_unix_ms: int | None = None
    finished_at_unix_ms: int | None = None
    error_count: int = 0
    warning_count: int = 0


class EditorStateCompilation(BaseModel):
    latest_job: EditorStateCompileSummary | None = None
    is_compiling: StrictBool | None = None
    is_domain_reload_pending: bool | None = None
    last_compile_started_unix_ms: int | None = None
    last_compile_finished_unix_ms: int | None = None
    last_domain_reload_before_unix_ms: int | None = None
    last_domain_reload_after_unix_ms: int | None = None


class EditorStateRefresh(BaseModel):
    is_refresh_in_progress: bool | None = None
    last_refresh_requested_unix_ms: int | None = None
    last_refresh_finished_unix_ms: int | None = None


class EditorStateAssets(BaseModel):
    is_updating: bool | None = None
    external_changes_dirty: bool | None = None
    external_changes_scan_complete: bool | None = None
    external_changes_scan_limited: bool | None = None
    external_changes_scan_in_progress: bool | None = None
    external_changes_scan_limited_reason: str | None = None
    external_changes_scan_started_unix_ms: int | None = None
    external_changes_scan_processed_entries: int | None = None
    external_changes_scan_processed_bytes: int | None = None
    external_changes_scan_elapsed_ms: int | None = None
    external_changes_scan_retry_after_ms: int | None = None

    external_changes_last_seen_unix_ms: int | None = None
    external_changes_dirty_since_unix_ms: int | None = None
    external_changes_last_cleared_unix_ms: int | None = None
    refresh: EditorStateRefresh | None = None


class EditorStateLastRun(BaseModel):
    finished_unix_ms: int | None = None
    result: str | None = None
    counts: Any | None = None


class EditorStateTests(BaseModel):
    is_running: bool | None = None
    native_control_unreleased: bool | None = None
    mode: str | None = None
    current_job_id: str | None = None
    started_unix_ms: int | None = None
    started_by: str | None = None
    last_run: EditorStateLastRun | None = None


class EditorStateTransport(BaseModel):
    unity_bridge_connected: bool | None = None
    last_message_unix_ms: int | None = None


class EditorStateNativeCoordination(BaseModel):
    blocked: bool | None = None
    reason: str | None = None
    retryable: bool | None = None
    recovery_action: str | None = None
    recovery: NativeRecovery | None = Field(default=None, exclude_if=lambda value: value is None)


class EditorStateSettings(BaseModel):
    batch_execute_max_commands: int | None = None


class EditorStateAdvice(BaseModel):
    ready_for_tools: bool | None = None
    blocking_reasons: list[str] | None = None
    warnings: list[str] | None = None
    recommended_retry_after_ms: int | None = None
    recommended_next_action: str | None = None


class EditorStateStaleness(BaseModel):
    age_ms: int | None = None
    is_stale: bool | None = None


class EditorStateDiagnostics(BaseModel):
    status: str
    heartbeat_age_ms: int | None
    activity_age_ms: int | None = None
    modal_detection: str = "unavailable"
    possible_causes: list[str] = []
    suggested_actions: list[str] = []


class EditorStateData(BaseModel):
    schema_version: str
    observed_at_unix_ms: int
    sequence: int
    unity: EditorStateUnity | None = None
    editor: EditorStateEditor | None = None
    activity: EditorStateActivity | None = None
    compilation: EditorStateCompilation | None = None
    assets: EditorStateAssets | None = None
    tests: EditorStateTests | None = None
    native_coordination: EditorStateNativeCoordination | None = None
    command_ownership: dict | None = None
    command_resume: dict | None = None
    transport: EditorStateTransport | None = None
    settings: EditorStateSettings | None = None
    advice: EditorStateAdvice | None = None
    staleness: EditorStateStaleness | None = None
    diagnostics: EditorStateDiagnostics | None = None
    source_freshness: dict | None = None
    source_observation_age_ms: int | None = None
    source_recovery: dict | None = None


def _now_unix_ms() -> int:
    return int(time.time() * 1000)


def _in_pytest() -> bool:
    # Avoid instance-discovery side effects during the Python integration test suite.
    return bool(os.environ.get("PYTEST_CURRENT_TEST"))


async def infer_single_instance_id(ctx: Context) -> str | None:
    """
    Best-effort: return the local default or the sole visible connected Unity instance.
    This makes editor_state outputs self-describing even when no explicit active instance is set.
    """
    logger.info("Resolving the implicit Unity instance for Editor state.")

    transport = (config.transport_mode or "stdio").lower()

    if transport == "http" or config.http_remote_hosted:
        # HTTP/WebSocket transport: derive from PluginHub sessions.
        try:
            # In remote-hosted mode, filter sessions by user_id
            user_id = (await ctx.get_state("user_id")) if config.http_remote_hosted else None
            sessions_data = await PluginHub.get_sessions(user_id=user_id)
            _, session = select_local_session(sessions_data, None, default=configured_default())
            if session:
                project = getattr(session, "project", None)
                project_hash = getattr(session, "hash", None)
                if project and project_hash:
                    return f"{project}@{project_hash}"
        except Exception:
            return None
        return None

    # Stdio/TCP transport: derive from connection pool discovery.
    try:
        from transport.legacy.unity_connection import get_unity_connection_pool

        pool = get_unity_connection_pool()
        instance = await run_discovery(pool.resolve_instance)
        return instance.id
    except Exception:
        return None


async def _local_project_root(instance_id: str) -> str | None:
    """Resolve a selected local instance from server session/discovery provenance."""
    if config.http_remote_hosted:
        return None
    if (config.transport_mode or "stdio").lower() == "http":
        registry = PluginHub._registry
        if registry is None:
            return None
        session_id = await registry.get_session_id_by_hash(instance_id.rsplit("@", 1)[-1])
        session = await registry.get_session(session_id) if session_id else None
        return session.project_path if session and selected_project_matches(session) else None
    from transport.legacy.unity_connection import get_unity_connection_pool

    pool = get_unity_connection_pool()
    # Sending the command has already selected and verified this cached instance.
    for instance in pool._known_instances.values():
        if instance.id == instance_id or instance.hash == instance_id:
            root = Path(instance.path)
            return str(root.parent if root.name.lower() == "assets" else root)
    return None


def _enrich_advice_and_staleness(
    state_v2: dict[str, Any],
    editor_clock: EditorStateClock | None = None,
    *,
    direct_reply: bool = True,
) -> dict[str, Any]:
    now_ms = _now_unix_ms()
    editor_now_ms = editor_clock.now_ms(time.monotonic()) if editor_clock is not None else now_ms
    from models.source_freshness import parse_freshness

    source = parse_freshness(state_v2.get("source_freshness"))
    state_v2["source_freshness"] = source.model_dump(by_alias=True)
    state_v2["source_observation_age_ms"] = (
        max(0, editor_now_ms - source.observed_at_unix_ms)
        if source.observed_at_unix_ms is not None
        else None
    )
    # Older Editors omit the observation time. A direct reply proves responsiveness,
    # but its receipt time cannot date the scene or compilation facts inside it.
    missing_timestamp = "observed_at_unix_ms" not in state_v2
    observed = state_v2.get("observed_at_unix_ms", editor_now_ms if direct_reply else 0)
    observed_ms = observed if type(observed) is int else 0
    age_ms = max(0, editor_now_ms - observed_ms) if observed_ms > 0 else None
    # Conservative default: treat >2s as stale (covers common unfocused-editor throttling).
    is_stale = age_ms is None or age_ms > 2000 or observed_ms > editor_now_ms + 5000

    compilation = state_v2.get("compilation") or {}
    tests = state_v2.get("tests") or {}
    if (
        isinstance(tests, dict)
        and tests.get("is_running") is False
        and tests.get("started_by") == "unknown"
    ):
        # Older packages emitted this placeholder even with no active test.
        state_v2["tests"] = tests = {**tests, "started_by": None}
    assets = state_v2.get("assets") or {}
    refresh = (assets.get("refresh") or {}) if isinstance(assets, dict) else {}

    blocking: list[str] = []
    native = state_v2.get("native_coordination")
    recovery_required = False
    native_action = None
    if native is not None:
        # Derive bounded guidance from the same native admission reason, never
        # from an arbitrary peer-provided action or a coerced boolean.
        known_reasons = {
            "recovery_required",
            "native_job_active",
            "editor_compiling",
            "editor_importing",
        }
        blocked = native.get("blocked") if isinstance(native, dict) else None
        reason = native.get("reason") if isinstance(native, dict) else None
        if blocked is True and isinstance(reason, str) and reason in known_reasons:
            blocking.append(reason)
            recovery_required = reason == "recovery_required"
            normalized = parse_coordination(native)
            native_action = normalized.recovery_action if normalized is not None else None
            state_v2["native_coordination"] = {
                "blocked": True,
                "reason": reason,
                "retryable": not recovery_required,
                "recovery_action": native_action,
            }
            if normalized is not None and normalized.recovery is not None:
                state_v2["native_coordination"]["recovery"] = normalized.recovery.model_dump()
        elif blocked is False and reason is None:
            state_v2["native_coordination"] = {"blocked": False, "reason": None, "retryable": False}
        else:
            blocking.append("native_coordination_unknown")
            state_v2["native_coordination"] = {
                "blocked": None,
                "reason": "unknown",
                "retryable": None,
            }
    editor = state_v2.get("editor") or {}
    play_mode = editor.get("play_mode") or {}
    # CLI consumes this advice before model validation. A coerced blocker must
    # never appear alongside a recommendation to proceed.
    for section, keys in (
        (compilation, ("is_compiling", "is_domain_reload_pending")),
        (tests, ("is_running", "native_control_unreleased")),
        (refresh, ("is_refresh_in_progress",)),
        (assets, ("is_updating",)),
        (play_mode, ("is_changing",)),
    ):
        if any(section.get(k) is not None and type(section[k]) is not bool for k in keys):
            blocking.append("invalid_editor_state")
            break
    if compilation.get("is_compiling") is True:
        blocking.append("compiling")
    if compilation.get("is_domain_reload_pending") is True:
        blocking.append("domain_reload")
    if tests.get("is_running") is True:
        blocking.append("running_tests")
    if tests.get("native_control_unreleased") is True:
        blocking.append("native_test_cleanup")
    if refresh.get("is_refresh_in_progress") is True:
        blocking.append("asset_refresh")
    if assets.get("is_updating") is True:
        blocking.append("asset_import")
    # Filesystem coverage is independent of native command admission. A large
    # baseline can take minutes while the Editor is already responsive and idle.
    warnings: list[str] = []
    if assets.get("external_changes_scan_limited") is True:
        warnings.append("external_changes_scan_limited")
    elif assets.get("external_changes_scan_complete") is not True and not (
        config.http_remote_hosted and assets.get("external_changes_scan_complete") is None
    ):
        warnings.append(
            "external_changes_scan_pending"
            if assets.get("external_changes_scan_in_progress") is True
            else "external_changes_scan_unknown"
        )
    activity = state_v2.get("activity") or {}
    phase = activity.get("phase")
    if phase == "playmode_transition" or play_mode.get("is_changing") is True:
        blocking.append("playmode_transition")
    if is_stale:
        blocking.append("stale_status")

    ready_for_tools = len(blocking) == 0
    try:
        activity_age_ms = max(0, editor_now_ms - int(activity.get("since_unix_ms")))
    except (TypeError, ValueError, OverflowError):
        activity_age_ms = None
    # A missing heartbeat cannot distinguish a native dialog, a blocked editor,
    # background throttling or a transport interruption. Never dismiss dialogs.
    unresponsive = age_ms is not None and age_ms >= 30_000
    prolonged = (
        phase in {"compiling", "domain_reload", "asset_import", "playmode_transition"}
        and activity_age_ms is not None
        and activity_age_ms >= 60_000
    )
    status = (
        "unresponsive"
        if unresponsive
        else "stale"
        if is_stale
        else "prolonged_activity"
        if prolonged
        else "responsive"
    )
    inspect_editor = unresponsive or prolonged
    state_v2["diagnostics"] = {
        "status": status,
        "heartbeat_age_ms": age_ms,
        "activity_age_ms": activity_age_ms,
        "modal_detection": "unavailable",
        "possible_causes": [
            "modal_dialog",
            "editor_main_thread_blocked",
            "background_throttling",
            "transport_delay",
        ]
        if unresponsive
        else [],
        "suggested_actions": [
            "Inspect the Unity Editor for save, reload or import dialogs and resolve them manually.",
            "Check Editor.log and the connection status before retrying; do not repeat mutations blindly.",
        ]
        if inspect_editor
        else [],
    }

    state_v2["advice"] = {
        "ready_for_tools": ready_for_tools,
        "blocking_reasons": blocking,
        "warnings": warnings,
        "recommended_retry_after_ms": None
        if recovery_required
        or ready_for_tools
        and any(
            reason in warnings
            for reason in ("external_changes_scan_limited", "external_changes_scan_unknown")
        )
        else 500
        if ready_for_tools and "external_changes_scan_pending" in warnings
        else 0
        if ready_for_tools
        else 5000
        if inspect_editor
        else 500,
        "recommended_next_action": native_action or "inspect_native_work"
        if recovery_required
        else native_action
        if native_action is not None
        else "inspect_editor"
        if inspect_editor
        else "inspect_scan_scope"
        if ready_for_tools
        and any(
            reason in warnings
            for reason in ("external_changes_scan_limited", "external_changes_scan_unknown")
        )
        else "wait_for_external_changes_scan"
        if ready_for_tools and "external_changes_scan_pending" in warnings
        else "none"
        if ready_for_tools
        else "retry_later",
    }
    state_v2["staleness"] = {
        "age_ms": None if missing_timestamp else age_ms,
        "is_stale": missing_timestamp or is_stale,
    }
    from services.source_recovery_diagnostics import RecoveryObservations, classify_source_recovery

    state_v2["source_recovery"] = classify_source_recovery(
        RecoveryObservations(
            observed_at_unix_ms=now_ms,
            connection_status="connected",
            native_bound=True,
            remote_hosted=config.http_remote_hosted,
            state=state_v2,
        )
    ).model_dump(mode="json")
    return {**state_v2, "observed_at_unix_ms": 0 if missing_timestamp else observed_ms}


@mcp_for_unity_resource(
    uri="mcpforunity://editor/state",
    name="editor_state",
    catalog_observation=True,
    read_scope="editor",
    meta={OBSERVATION_META: EDITOR_STATE_OBSERVATION},
    description=(
        "Read current Play Mode, active scene, compilation and Editor readiness. Includes advice, server-computed staleness, "
        "and native_coordination from native admission. recovery_required blocks readiness "
        "even when compilation is idle; follow its recovery action instead of polling blindly. "
        "Also includes assets.external_changes_scan_complete/limited coverage. scan_in_progress "
        "distinguishes a routine recheck from verified coverage. Pending, limited or unknown "
        "local coverage is reported in advice.warnings without blocking native readiness; "
        "test admission requires verified local coverage. Only active scans suggest waiting; "
        "limited or unknown scans require inspection. ready_for_tools does not certify "
        "that all external changes were scanned or imported. "
        "Unknown remote coverage remains null."
        "\n\nURI: mcpforunity://editor/state"
    ),
)
async def get_editor_state(ctx: Context) -> MCPResponse:
    return await _read_editor_state(ctx, require_fresh=False)


async def get_editor_state_authoritative(
    ctx: Context,
    *,
    command_deadline: float | None = None,
    expected_target: tuple[str, str] | None = None,
) -> MCPResponse:
    """Read through the editor RPC for strict preflight and mutation workflows."""
    return await _read_editor_state(
        ctx, require_fresh=True, command_deadline=command_deadline, expected_target=expected_target
    )


def unavailable_editor_state(response: dict) -> MCPResponse:
    from transport.command_budget import unavailable_observation

    response = unavailable_observation(response, "retry_editor_state")
    detail = response["data"]
    return MCPResponse.model_validate(
        {
            **response,
            "message": (
                "A current Editor state snapshot could not be obtained. This is an observation "
                "failure, not evidence that the Editor or compilation failed. Retry only "
                "mcpforunity://editor/state after reconnect/reload; if it persists, inspect "
                "the Editor and Editor.log. Do not repeat preceding mutations."
            ),
            "data": {
                **detail,
                "observation": {
                    "status": "unavailable",
                    "editor_health": "unknown",
                    "next_action": "retry_editor_state",
                    "retry_after_ms": detail.get("retry_after_ms", 500),
                },
            },
        }
    )


async def _read_editor_state(
    ctx: Context,
    *,
    require_fresh: bool,
    command_deadline: float | None = None,
    expected_target: tuple[str, str] | None = None,
) -> MCPResponse:
    unity_instance = (
        expected_target[0] if expected_target else await get_unity_instance_from_context(ctx)
    )

    editor_clock = None

    def capture_clock(clock: EditorStateClock) -> None:
        nonlocal editor_clock
        editor_clock = clock

    response = None
    direct_reply = False
    stdio_key = None
    if (
        (config.transport_mode or "stdio").lower() != "http"
        and not config.http_remote_hosted
        and unity_instance
    ):
        generation = await get_authenticated_stdio_generation(unity_instance)
        if generation:
            stdio_key = (unity_instance, generation)
        if require_fresh:
            await _stdio_state_reads.invalidate(stdio_key)
    if (
        not require_fresh
        and (config.transport_mode or "stdio").lower() == "http"
        and PluginHub.is_configured()
    ):
        user_id = await ctx.get_state("user_id") if config.http_remote_hosted else None
        cached = await PluginHub.get_cached_editor_state(
            unity_instance,
            user_id=user_id,
            **({"on_clock": capture_clock} if config.http_remote_hosted else {}),
        )
        if cached is not None:
            response = {"success": True, "data": cached}
    if response is None:

        async def fetch_state() -> Any:
            read_options = {}
            if (config.transport_mode or "stdio").lower() == "http":
                read_options["editor_state_read_mode"] = (
                    "authoritative" if require_fresh else "ordinary"
                )
                if config.http_remote_hosted:
                    read_options["on_editor_state_clock"] = capture_clock
            elif command_deadline is not None:
                read_options["_deadline"] = command_deadline
            if command_deadline is not None or expected_target is not None:
                read_options["retry_on_reload"] = False
            value = await unity_transport.send_with_unity_instance(
                async_send_command_with_retry,
                unity_instance,
                "get_editor_state",
                {"expected_editor_generation": expected_target[1]} if expected_target else {},
                **read_options,
            )
            return value.model_dump() if isinstance(value, MCPResponse) else value

        if stdio_key is not None and not require_fresh:

            def observe_flight(task: asyncio.Task) -> None:
                nonlocal direct_reply
                direct_reply = not task.done()

            try:
                async with _stdio_state_reads.session(stdio_key) as shared_read:
                    response = await shared_read.fetch(fetch_state, on_flight=observe_flight)
                if stdio_key[1] != await get_authenticated_stdio_generation(unity_instance):
                    await _stdio_state_reads.invalidate(stdio_key)
            except SharedReadCapacityError:
                return MCPResponse(**response_limit_error("result_capacity"))
        else:
            response = await fetch_state()
            direct_reply = True

    if isinstance(response, MCPResponse):
        response = response.model_dump()

    # If Unity returns a structured retry hint or error, surface it directly.
    if isinstance(response, dict) and not response.get("success", True):
        await _stdio_state_reads.invalidate(stdio_key)
        detail = response.get("data")
        reason = detail.get("reason") if isinstance(detail, dict) else None
        if isinstance(reason, str) and reason in {
            "command_deadline_exceeded",
            "job_observation_timeout",
            "operation_target_changed",
            "no_unity_session",
            "stale_connection",
            "read_invalidated",
            "reloading",
            "editor_not_ready",
            "outcome_unknown",
        }:
            return unavailable_editor_state(response)
        return MCPResponse(**response)

    if not isinstance(response, dict) or not isinstance(response.get("data"), dict):
        await _stdio_state_reads.invalidate(stdio_key)
        return MCPResponse(
            success=False,
            error="invalid_editor_state",
            message="Editor state response must contain a data object.",
        )

    if expected_target and parse_editor_target(response["data"]) != expected_target:
        return MCPResponse(success=False, error="editor_generation_mismatch")
    state_v2 = dict(response["data"])
    state_v2.setdefault("schema_version", "unity-mcp/editor_state@2")
    state_v2.setdefault("sequence", 0)

    # Ensure the returned snapshot is clearly associated with the targeted instance.
    unity_section = state_v2.get("unity")
    if not isinstance(unity_section, dict):
        unity_section = {}
        state_v2["unity"] = unity_section
    current_instance_id = unity_section.get("instance_id")
    instance_id = unity_instance
    if not instance_id and current_instance_id in (None, ""):
        instance_id = await infer_single_instance_id(ctx)
    if current_instance_id in (None, "") and instance_id:
        unity_section["instance_id"] = instance_id

    # Host-local change detection never consumes remote plugin metadata.
    try:
        if (
            not config.http_remote_hosted
            and not instance_id
            and current_instance_id not in (None, "")
        ):
            instance_id = await infer_single_instance_id(ctx)
        if not config.http_remote_hosted and isinstance(instance_id, str) and instance_id.strip():
            try:
                project_root = await _local_project_root(instance_id)
            except Exception:
                project_root = None
            external_changes_scanner.set_project_root(instance_id, project_root)

            ext = await external_changes_scanner.update_and_get_async(instance_id)

            assets = state_v2.get("assets")
            if not isinstance(assets, dict):
                assets = {}
                state_v2["assets"] = assets
            assets["external_changes_dirty"] = bool(ext.get("external_changes_dirty", False))
            assets["external_changes_scan_complete"] = ext.get("external_changes_scan_complete")
            assets["external_changes_scan_limited"] = ext.get("external_changes_scan_limited")
            assets["external_changes_scan_in_progress"] = ext.get(
                "external_changes_scan_in_progress"
            )
            assets["external_changes_scan_limited_reason"] = ext.get(
                "external_changes_scan_limited_reason"
            )
            for suffix in (
                "started_unix_ms",
                "processed_entries",
                "processed_bytes",
                "elapsed_ms",
                "retry_after_ms",
            ):
                name = "external_changes_scan_" + suffix
                assets[name] = ext.get(name)
            assets["external_changes_last_seen_unix_ms"] = ext.get(
                "external_changes_last_seen_unix_ms"
            )
            assets["external_changes_dirty_since_unix_ms"] = ext.get("dirty_since_unix_ms")
            assets["external_changes_last_cleared_unix_ms"] = ext.get("last_cleared_unix_ms")
    except Exception:
        pass

    try:
        state_v2 = _enrich_advice_and_staleness(state_v2, editor_clock, direct_reply=direct_reply)
        if hasattr(EditorStateData, "model_validate"):
            validated = EditorStateData.model_validate(state_v2)
        else:
            validated = EditorStateData.parse_obj(state_v2)  # type: ignore[attr-defined]
        data = validated.model_dump() if hasattr(validated, "model_dump") else validated.dict()
    except Exception as e:
        return MCPResponse(
            success=False,
            error="invalid_editor_state",
            message=f"Editor state payload failed validation: {e}",
            data={"raw": state_v2},
        )

    return MCPResponse(success=True, message="Retrieved editor state.", data=data)

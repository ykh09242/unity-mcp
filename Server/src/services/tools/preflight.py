from __future__ import annotations

import asyncio
from dataclasses import dataclass
import os
import time
from typing import Annotated, Any

from pydantic import Field, StrictBool

from core.config import config
from models import MCPResponse
from models.native_recovery import parse_coordination
from models.response_lifetime import ResponsePollLifetime
from services import test_start_timing as timing
from services.operation_permissions import remote_operation_allowed


RefreshIfDirty = Annotated[
    StrictBool,
    Field(
        description="Set false to skip optional asset refreshes before this command. "
        "True preserves the operation's existing refresh policy and permissions."
    ),
]


def _in_pytest() -> bool:
    # Integration tests in this repo stub transports and do not run against a live Unity editor.
    # Preflight must be a no-op in that environment to avoid breaking the existing test suite.
    return bool(os.environ.get("PYTEST_CURRENT_TEST"))


def _busy(reason: str, retry_after_ms: int) -> MCPResponse:
    return MCPResponse(
        success=False,
        error="busy",
        message=reason,
        hint="retry",
        data={"reason": reason, "retry_after_ms": int(retry_after_ms)},
    )


def _unresponsive(data: dict[str, Any]) -> MCPResponse | None:
    diagnostics = data.get("diagnostics")
    if isinstance(diagnostics, dict) and diagnostics.get("status") == "unresponsive":
        return MCPResponse(
            success=False,
            error="editor_unresponsive",
            message="No recent editor heartbeat. Inspect Unity for dialogs, blocked work or a disconnected transport before retrying.",
            hint="inspect_editor",
            data={"diagnostics": diagnostics},
        )
    return None


@dataclass
class TestImport:
    """A single test request may import assets in either admission phase."""

    identity: tuple[str, str] | None = None
    uncertain: bool = False


def _source_identity(data):
    from models.source_freshness import parse_freshness

    source = parse_freshness(data.get("source_freshness"))
    if source.project_id and source.session_id:
        return source.project_id, source.session_id
    return None


async def preflight(
    ctx,
    *,
    requires_no_tests: bool = False,
    wait_for_no_compile: bool = False,
    refresh_if_dirty: bool = False,
    max_wait_s: float = 30.0,
    test_import: TestImport | None = None,
    scan_deadline: float | None = None,
) -> MCPResponse | None:
    """
    Server-side preflight guard used by tools so they behave safely even if the client never reads resources.

    Returns:
      - MCPResponse busy/retry payload when the tool should not proceed right now
      - None when the tool should proceed normally
    """
    if type(refresh_if_dirty) is not bool:
        return MCPResponse(success=False, message="refresh_if_dirty must be a boolean.")
    if _in_pytest():
        return None

    # These are optional observations/refreshes. A test/edit/run grant does not
    # imply read, and read must never acquire importing/compilation authority.
    if not await remote_operation_allowed("get_editor_state", {}, ctx=ctx):
        return None
    if refresh_if_dirty and not await remote_operation_allowed("refresh_unity", {}, ctx=ctx):
        refresh_if_dirty = False

    async with ResponsePollLifetime() as observations:
        result = await _preflight(
            ctx,
            observations,
            requires_no_tests=requires_no_tests,
            wait_for_no_compile=wait_for_no_compile,
            refresh_if_dirty=refresh_if_dirty,
            max_wait_s=max_wait_s,
            test_import=test_import,
            scan_deadline=scan_deadline,
        )
        # Only an unresponsive diagnostic is derived from the last observation.
        # Keep its ownership through delivery; internal snapshots and local busy
        # replies can be discarded without touching sibling or refresh responses.
        if result is None or result.error != "editor_unresponsive":
            observations.discard()
        return result


async def _preflight(
    ctx,
    observations: ResponsePollLifetime,
    *,
    requires_no_tests: bool,
    wait_for_no_compile: bool,
    refresh_if_dirty: bool,
    max_wait_s: float,
    test_import: TestImport | None = None,
    scan_deadline: float | None = None,
) -> MCPResponse | None:
    if requires_no_tests and wait_for_no_compile:
        return await _preflight_test_run(
            ctx, observations, refresh_if_dirty, max_wait_s, scan_deadline, test_import
        )

    # Load canonical editor state (server enriches advice + staleness).
    try:
        from services.resources.editor_state import get_editor_state_authoritative

        state_resp = await observations.fetch(get_editor_state_authoritative(ctx), timeout=None)
        state = state_resp.model_dump() if hasattr(state_resp, "model_dump") else state_resp
    except Exception:
        # If we cannot determine readiness, fall back to proceeding (tools already contain retry logic).
        return None

    if not isinstance(state, dict) or not state.get("success", False):
        # Unknown state; proceed rather than blocking (avoids false positives when Unity is reachable but status isn't).
        return None

    data = state.get("data")
    if not isinstance(data, dict):
        return None

    unresponsive = _unresponsive(data)
    if unresponsive is not None:
        return unresponsive

    # Tests running: fail fast before issuing an optional refresh.
    if requires_no_tests:
        tests = data.get("tests")
        if isinstance(tests, dict) and tests.get("is_running") is True:
            return _busy("tests_running", 5000)

    # Optional refresh-if-dirty
    if refresh_if_dirty:
        assets = data.get("assets")
        if isinstance(assets, dict) and assets.get("external_changes_dirty") is True:
            try:
                from services.tools.refresh_unity import refresh_unity

                # Refresh imports changed scripts itself. An explicit compile also
                # reloads the domain for ordinary asset changes or already-imported edits.
                refreshed = await refresh_unity(
                    ctx, mode="if_dirty", scope="all", compile="none", wait_for_ready=True
                )
                refresh_result = (
                    refreshed.model_dump() if hasattr(refreshed, "model_dump") else refreshed
                )
                if isinstance(refresh_result, dict) and refresh_result.get("success") is False:
                    # This diagnostic belongs to refresh, not the editor snapshot,
                    # even if it uses the same editor_unresponsive error code.
                    observations.discard()
                    return MCPResponse(**refresh_result)
                if (
                    not isinstance(refresh_result, dict)
                    or refresh_result.get("success") is not True
                ):
                    return MCPResponse(
                        success=False,
                        error="refresh_failed",
                        message="Preflight refresh did not confirm success.",
                    )
            except Exception as exc:
                return MCPResponse(
                    success=False,
                    error="refresh_failed",
                    message=f"Preflight refresh failed: {exc}",
                )

    # Compilation: optionally wait for a bounded time.
    if wait_for_no_compile:
        deadline = time.monotonic() + float(max_wait_s)
        while True:
            unresponsive = _unresponsive(data)
            if unresponsive is not None:
                return unresponsive
            # Tests may have started while compilation was being awaited.
            if requires_no_tests:
                tests = data.get("tests")
                if isinstance(tests, dict) and tests.get("is_running") is True:
                    return _busy("tests_running", 5000)
            compilation = data.get("compilation") if isinstance(data, dict) else None
            is_compiling = isinstance(compilation, dict) and compilation.get("is_compiling") is True
            is_domain_reload_pending = (
                isinstance(compilation, dict)
                and compilation.get("is_domain_reload_pending") is True
            )
            if not is_compiling and not is_domain_reload_pending:
                break
            if time.monotonic() >= deadline:
                return _busy("compiling", 500)
            await asyncio.sleep(0.25)

            # Refresh state for the next loop iteration.
            try:
                from services.resources.editor_state import get_editor_state_authoritative

                state_resp = await observations.fetch(
                    get_editor_state_authoritative(ctx), timeout=None
                )
                state = state_resp.model_dump() if hasattr(state_resp, "model_dump") else state_resp
                data = state.get("data") if isinstance(state, dict) else None
                if not isinstance(data, dict):
                    return None
            except Exception:
                return None

    # Staleness: if the snapshot is stale, proceed (tools will still run), but callers that read resources can back off.
    # In future we may make this strict for some tools.
    return None


def _scan_progress(assets: dict) -> tuple[int, int, int] | None:
    started = assets.get("external_changes_scan_started_unix_ms")
    entries = assets.get("external_changes_scan_processed_entries")
    size = assets.get("external_changes_scan_processed_bytes")
    if all(type(value) is int and value >= 0 for value in (started, entries, size)):
        return started, entries, size
    return None


def _scan_advanced(previous: tuple[int, int, int], current: tuple[int, int, int]) -> bool:
    _, entries, size = previous
    return current[1] >= entries and current[2] >= size and current != previous


async def _preflight_test_run(
    ctx, observations, refresh_if_dirty, max_wait_s, scan_deadline, test_import=None
):
    """Require a fresh, stable native-ready window before admitting a new test run."""
    from services.resources.editor_state import get_editor_state_authoritative

    timing.step("scan")
    deadline = time.monotonic() + max_wait_s
    if scan_deadline is not None:
        deadline = min(deadline, scan_deadline)
    progress: tuple[int, int, int] | None = None
    pending_scan = None
    scan_delay = 0.5
    stable_since = None
    stable_identity = None
    refreshed = False
    imported_by = None
    reason = "editor_state_unavailable"
    first = True
    while first or time.monotonic() < deadline:
        # A zero wait budget still performs one bounded observation, as before;
        # it disables subsequent polling rather than fabricating an unknown state.
        timeout = 1.0 if first and max_wait_s <= 0 else max(0.0, deadline - time.monotonic())
        if scan_deadline is not None:
            timeout = min(timeout, scan_deadline - time.monotonic())
            if timeout <= 0:
                break
        first = False
        poll_delay = 0.25
        data = None
        try:
            response = await observations.fetch(
                get_editor_state_authoritative(ctx), timeout=timeout
            )
            value = response.model_dump() if hasattr(response, "model_dump") else response
            if (
                isinstance(value, dict)
                and value.get("success") is False
                and isinstance(value.get("data"), dict)
                and value["data"].get("reason") == "instance_selection_required"
            ):
                return MCPResponse(**value)
            if isinstance(value, dict) and value.get("success") is True:
                data = value.get("data")
        except Exception:
            pass  # Reload may temporarily disconnect observation; it never grants admission.
        ready = False
        pending_scan = None
        reason = "editor_state_unavailable"
        if isinstance(data, dict):
            unresponsive = _unresponsive(data)
            if unresponsive is not None:
                return unresponsive
            tests = data.get("tests") if isinstance(data.get("tests"), dict) else {}
            if tests.get("is_running") is True:
                return _busy("tests_running", 5000)
            compilation = data.get("compilation")
            assets = data.get("assets") if isinstance(data.get("assets"), dict) else {}
            advice = data.get("advice") if isinstance(data.get("advice"), dict) else {}
            blocking = advice.get("blocking_reasons") or []
            if "recovery_required" in blocking:
                refusal = {"reason": "recovery_required", "retryable": False}
                coordination = parse_coordination(data.get("native_coordination"))
                if (
                    coordination is not None
                    and coordination.blocked is True
                    and coordination.reason == "recovery_required"
                    and coordination.retryable is False
                ):
                    refusal["native_coordination"] = coordination.model_dump(exclude_none=True)
                return MCPResponse(
                    success=False,
                    error="recovery_required",
                    hint="inspect_editor",
                    data=refusal,
                )
            known = isinstance(compilation, dict) and all(
                type(compilation.get(key)) is bool
                for key in ("is_compiling", "is_domain_reload_pending")
            )
            ready = (
                known
                and not compilation["is_compiling"]
                and not compilation["is_domain_reload_pending"]
                and advice.get("ready_for_tools") is True
            )
            staleness = data.get("staleness")
            if ready and not (isinstance(staleness, dict) and staleness.get("is_stale") is False):
                return _busy("editor_state_freshness_unverified", 500)
            reason = (
                blocking[0]
                if isinstance(blocking, list) and blocking
                else "editor_state_unavailable"
            )
            coverage = assets.get("external_changes_scan_complete")
            # Hosted servers deliberately cannot traverse the remote Editor's disk.
            remote_coverage = config.http_remote_hosted and coverage is None
            if ready and coverage is not True and not remote_coverage:
                ready = False
                if assets.get("external_changes_scan_limited") is True:
                    reason = "external_changes_scan_limited"
                elif assets.get("external_changes_scan_in_progress") is True:
                    reason = "external_changes_scan_pending"
                    if scan_deadline is not None and not config.http_remote_hosted:
                        pending_scan = {
                            key: value
                            for key, value in assets.items()
                            if key.startswith("external_changes_scan_")
                        }
                        # The scanner owns its worker between observations. Give a
                        # moving pass time within the existing test admission budget,
                        # without extending on elapsed time or a restart alone.
                        current = _scan_progress(assets)
                        if current and progress and current[0] == progress[0]:
                            if _scan_advanced(progress, current):
                                deadline = min(scan_deadline, time.monotonic() + max_wait_s)
                                progress = current
                        else:
                            progress = current
                        poll_delay = scan_delay
                        scan_delay = min(2.0, scan_delay * 2)
                else:
                    reason = "external_changes_scan_unknown"
                if reason != "external_changes_scan_pending":
                    return MCPResponse(
                        success=False,
                        error=reason,
                        message=(
                            "Test admission requires verified local scan coverage. Inspect the "
                            "project path, scan scope and filesystem access; resolve the reported "
                            "coverage issue before retrying. Waiting alone may not resolve it."
                        ),
                        hint="inspect_scan_scope",
                        data={
                            "reason": reason,
                            "retryable": False,
                            "next_action": "inspect_scan_scope",
                            "scan": {
                                key: value
                                for key, value in assets.items()
                                if key.startswith("external_changes_scan_")
                            },
                        },
                    )
            if ready and refresh_if_dirty and assets.get("external_changes_dirty") is True:
                if refreshed:
                    return _busy("external_changes_after_refresh", 500)
                from services.tools.refresh_unity import refresh_request_deadline, refresh_unity

                # The short window bounds stalled observations. A verified dirty pass
                # can spend the remaining test admission budget on its one import.
                now = time.monotonic()
                import_deadline = scan_deadline if scan_deadline is not None else deadline
                outer = refresh_request_deadline.get()
                if outer is not None:
                    import_deadline = min(import_deadline, outer)
                remaining = import_deadline - now
                if now >= deadline or remaining < 1:
                    return _busy("external_changes_dirty", 500)
                token = refresh_request_deadline.set(import_deadline)
                try:
                    timing.step("import")
                    result = await refresh_unity(
                        ctx,
                        mode="if_dirty",
                        scope="all",
                        compile="none",
                        wait_for_ready=True,
                        timeout_seconds=remaining,
                    )
                    result = result.model_dump() if hasattr(result, "model_dump") else result
                    if not isinstance(result, dict) or result.get("success") is not True:
                        observations.discard()
                        return (
                            MCPResponse(**result)
                            if isinstance(result, dict)
                            else MCPResponse(
                                success=False,
                                error="refresh_failed",
                            )
                        )
                except Exception as exc:
                    return MCPResponse(success=False, error="refresh_failed", message=str(exc))
                finally:
                    refresh_request_deadline.reset(token)
                timing.step("scan")
                if test_import is not None and isinstance(result.get("data"), dict):
                    outcome = result["data"]
                    if outcome.get("recovered_from_disconnect") is True:
                        test_import.uncertain = True
                    elif outcome.get("refresh_triggered") is True and not outcome.get("no_op"):
                        imported_by = _source_identity(outcome)
                refreshed = True
                stable_since = None
                progress = None
                scan_delay = 0.5
                # Always observe again: the snapshot preceding refresh cannot admit tests.
                if scan_deadline is not None:
                    deadline = min(scan_deadline, time.monotonic() + max_wait_s)
                continue
            if ready:
                latest = compilation.get("latest_job") or {}
                identity = (
                    (data.get("unity") or {}).get("instance_id"),
                    latest.get("session_id"),
                    latest.get("generation"),
                    compilation.get("last_compile_started_unix_ms"),
                    compilation.get("last_compile_finished_unix_ms"),
                    compilation.get("last_domain_reload_after_unix_ms"),
                )
                if stable_since is None or identity != stable_identity:
                    stable_since = time.monotonic()
                    stable_identity = identity
                elif time.monotonic() - stable_since >= 0.75:
                    if imported_by is not None and test_import is not None:
                        if imported_by != _source_identity(data):
                            return MCPResponse(
                                success=False,
                                error="operation_target_changed",
                                hint="select_instance",
                                message="Confirm the current Editor instance after refresh. No test job was started.",
                                data={
                                    "reason": "editor_identity_changed",
                                    "test_job_created": False,
                                    "automatic_retry": False,
                                },
                            )
                        if coverage is True and assets.get("external_changes_dirty") is False:
                            test_import.identity = imported_by
                    return None
                reason = "editor_stabilizing"
        if pending_scan is None:
            progress = None
            scan_delay = 0.5
        if not ready:
            stable_since = None
            stable_identity = None
        remaining = deadline - time.monotonic()
        if remaining > 0:
            await asyncio.sleep(min(poll_delay, remaining))
    if pending_scan is not None:
        return MCPResponse(
            success=False,
            error="busy",
            message=(
                "Local change scan still pending. No test job was created. "
                "Inspect scan progress before retrying. Each new run requires a fresh scan."
            ),
            hint="inspect_editor_state",
            data={"reason": reason, "test_job_created": False, "scan": pending_scan},
        )
    return _busy(reason, 500)

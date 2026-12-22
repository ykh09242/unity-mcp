from __future__ import annotations

import os
import json
import time
import asyncio
import threading
from collections import OrderedDict
from contextlib import contextmanager
from contextvars import Context, ContextVar
from dataclasses import dataclass, field, replace
from itertools import count
import logging
from pathlib import Path
from typing import Awaitable, Callable, Iterable
from urllib.request import url2pathname

from core.config import config
from services.state.external_changes_walk import ScanCursor, content_digest


# One clock for request and pass order, independent of wall-clock resolution.
_scan_order = count()


@dataclass
class ScanRequest:
    """Only a verified pass started after admission can satisfy this request."""

    after: int = field(default_factory=lambda: next(_scan_order), init=False)
    pending: bool = True


_force_scan: ContextVar[ScanRequest | None] = ContextVar("force_external_scan", default=None)


@contextmanager
def force_external_scan(request: ScanRequest | None = None):
    """A refresh nested in test admission also advances its caller's coverage floor."""
    if request is None:
        request = ScanRequest()
        parent = _force_scan.get()
        if parent is not None:
            # A ready Editor may return from refresh before its scan finishes.
            # Stabilization must then wait for that pass, not the pre-import one.
            parent.after = request.after
            parent.pending = True
    token = _force_scan.set(request)
    try:
        yield
    finally:
        _force_scan.reset(token)


logger = logging.getLogger("mcp-for-unity-server")

_EMPTY_RESULT = {
    "external_changes_dirty": False,
    "external_changes_last_seen_unix_ms": None,
    "dirty_since_unix_ms": None,
    "last_cleared_unix_ms": None,
    "external_changes_scan_complete": None,
    "external_changes_scan_limited": None,
    "external_changes_scan_in_progress": None,
    "external_changes_scan_limited_reason": None,
    "external_changes_scan_started_unix_ms": None,
    "external_changes_scan_processed_entries": None,
    "external_changes_scan_processed_bytes": None,
    "external_changes_scan_elapsed_ms": None,
    "external_changes_scan_retry_after_ms": None,
}


def _now_unix_ms() -> int:
    return int(time.time() * 1000)


def _in_pytest() -> bool:
    # Keep scanner inert during the Python integration suite unless explicitly invoked.
    return bool(os.environ.get("PYTEST_CURRENT_TEST"))


@dataclass
class ExternalChangesState:
    project_root: str | None = None
    suspended: bool = False
    binding: object | None = None
    last_scan_unix_ms: int | None = None
    routine_delay_ms: int = 0
    last_seen_mtime_ns: int | None = None
    dirty: bool = False
    dirty_since_unix_ms: int | None = None
    external_changes_last_seen_unix_ms: int | None = None
    last_cleared_unix_ms: int | None = None
    # Resolved file: dependency paths; directory existence is checked on each scan.
    extra_roots: list[str] | None = None
    manifest_content_hash: bytes | None = None
    manifest_limited_reason: str | None = None
    cursor: ScanCursor | None = None
    scan_roots: tuple[Path, ...] | None = None
    fingerprint: tuple[int, int] | None = None
    revision: int = 0
    # Coverage is unknown until a verified local project root is available.
    scan_complete: bool | None = None
    pass_order: int = -1
    follow_up: bool = False
    verified_order: int = -1
    scan_limited: bool | None = None
    scan_limited_reason: str | None = None
    scan_started_unix_ms: int | None = None
    scan_updated_unix_ms: int | None = None
    scan_processed_entries: int = 0
    scan_processed_bytes: int = 0


@dataclass(frozen=True)
class ExternalChangesSnapshot:
    state: ExternalChangesState
    last_seen_mtime_ns: int | None
    revision: int = 0

    def observed_change(self, other: "ExternalChangesSnapshot") -> bool:
        # Only the first binding of this exact unbound state may establish
        # a clean baseline. A replacement project or an eviction is different.
        if (
            (
                (self.state.project_root is None and other.state.binding is self.state)
                or (
                    self.state is other.state
                    and self.last_seen_mtime_ns is None
                    and self.revision == 0
                )
            )
            and not other.state.dirty
            and other.revision == 0
        ):
            return False
        return not self.matches(other)

    def matches(self, other: "ExternalChangesSnapshot") -> bool:
        return (
            self.state is other.state
            and self.last_seen_mtime_ns == other.last_seen_mtime_ns
            and self.revision == other.revision
        )


class ExternalChangesScanner:
    """Detect external changes with resumable traversal and complete-pass fingerprints.

    Entry, time and byte budgets bound each call. Partial coverage is explicit;
    file deletion, rename and timestamp-preserving edits change the fingerprint.
    """

    def __init__(
        self,
        *,
        scan_interval_ms: int = 1500,
        max_entries: int = 20000,
        max_states: int = 32,
        state_ttl_ms: int = 900000,
        max_scan_seconds: float = 0.25,
        max_manifest_bytes: int = 1024 * 1024,
        max_extra_roots: int = 256,
        max_scan_bytes: int = 16 * 1024 * 1024,
    ):
        self._states: OrderedDict[str, ExternalChangesState] = OrderedDict()
        self._last_access: dict[str, int] = {}
        self._scan_interval_ms = int(scan_interval_ms)
        self._max_entries = int(max_entries)
        self._max_states = max(1, int(max_states))
        self._state_ttl_ms = max(1, int(state_ttl_ms))
        self._max_scan_seconds = max(0.001, float(max_scan_seconds))
        self._max_manifest_bytes = max(1, int(max_manifest_bytes))
        self._max_extra_roots = max(1, int(max_extra_roots))
        self._max_scan_bytes = max(1, int(max_scan_bytes))
        self._scan_state: ExternalChangesState | None = None
        self._scan_lock = threading.Lock()
        self._state_lock = threading.RLock()
        self._active_stop: threading.Event | None = None
        self._scan_deadline = 0.0
        self._progress_task: asyncio.Task[None] | None = None
        self._worker_future: asyncio.Future | None = None

    def _get_state(self, instance_id: str) -> ExternalChangesState:
        now = _now_unix_ms()
        with self._state_lock:
            expired = [
                key
                for key in self._states
                if now - self._last_access.get(key, now) >= self._state_ttl_ms
            ]
            for key in expired:
                self._release_state(self._states.pop(key))
                self._last_access.pop(key, None)
            st = self._states.pop(instance_id, None)
            if st is None:
                if len(self._states) >= self._max_states:
                    key, retired = self._states.popitem(last=False)
                    self._release_state(retired)
                    self._last_access.pop(key, None)
                st = ExternalChangesState()
            self._last_access[instance_id] = now
            self._states[instance_id] = st
            return st

    def set_project_root(self, instance_id: str, project_root: str | None) -> None:
        if config.http_remote_hosted:
            return
        if len(instance_id) > 256:
            return
        valid = (
            isinstance(project_root, str)
            and 0 < len(project_root) <= 4096
            and "\0" not in project_root
            and Path(project_root).is_absolute()
        )
        with self._state_lock:
            st = self._get_state(instance_id)
            if not valid:
                if st.project_root and not st.suspended:
                    # Revoke acknowledgement and retire the active traversal.
                    # Keep dirty evidence only for a verified rebind to this root.
                    self._release_state(st)
                    self._states[instance_id] = replace(
                        st,
                        suspended=True,
                        cursor=None,
                        # The worker may be between decoding a new manifest
                        # and publishing its associated roots.
                        manifest_content_hash=None,
                        manifest_limited_reason=None,
                        extra_roots=None,
                        binding=None,
                        last_scan_unix_ms=None,
                        scan_complete=None,
                        scan_limited=None,
                        scan_limited_reason=None,
                    )
                return
            if st.suspended and Path(st.project_root) == Path(project_root):
                self._states[instance_id] = replace(
                    st, suspended=False, scan_complete=False, scan_limited=False
                )
                return
            if project_root and (
                st.project_root is None or Path(st.project_root) != Path(project_root)
            ):
                # Cached package paths, timestamps and dirty state belong to this project.
                self._release_state(st)
                self._states[instance_id] = ExternalChangesState(
                    project_root=project_root,
                    scan_complete=False,
                    scan_limited=False,
                    binding=st if st.project_root is None else None,
                )

    def capture_dirty_state(self, instance_id: str) -> ExternalChangesSnapshot | None:
        """Capture the observed edits before dispatch, without scanning or advancing them."""
        if config.http_remote_hosted or len(instance_id) > 256:
            return None
        with self._state_lock:
            st = self._get_state(instance_id)
            return ExternalChangesSnapshot(st, st.last_seen_mtime_ns, st.revision)

    def clear_dirty(
        self, instance_id: str, *, expected: ExternalChangesSnapshot | None = None
    ) -> bool:
        """Acknowledge edits, optionally only if the pre-dispatch snapshot still matches."""
        if config.http_remote_hosted or len(instance_id) > 256:
            return False
        with self._state_lock:
            st = self._get_state(instance_id)
            if st.suspended:
                return False
            if expected is not None and not expected.matches(
                ExternalChangesSnapshot(st, st.last_seen_mtime_ns, st.revision)
            ):
                return False
            st.dirty = False
            st.dirty_since_unix_ms = None
            st.last_cleared_unix_ms = _now_unix_ms()
            # Preserve the watermark so an edit not yet sampled remains detectable.
            return True

    def _release_state(self, state: ExternalChangesState) -> None:
        state.follow_up = False
        if state is self._scan_state and self._active_stop is not None:
            self._active_stop.set()
        elif state.cursor is not None:
            state.cursor.close()
            state.cursor = None

    def close(self) -> None:
        """Retire cached cursors; an active worker cooperatively closes its own handles."""
        if self._progress_task is not None:
            self._progress_task.cancel()
        with self._state_lock:
            for state in self._states.values():
                self._release_state(state)
            self._states.clear()
            self._last_access.clear()

    def begin_shutdown(self) -> Callable[[], Awaitable[None]]:
        """Retire this generation now and return its independently owned async drain."""
        owners = (self._progress_task, self._worker_future)
        self.close()
        self._progress_task = None
        self._worker_future = None

        async def drain() -> None:
            cancelled = False
            for owner in owners:
                while owner is not None:
                    try:
                        await asyncio.shield(owner)
                    except asyncio.CancelledError:
                        if owner.cancelled():
                            break
                        cancelled = True
                        continue
                    except Exception:
                        logger.warning("External-change scan shutdown owner failed", exc_info=True)
                    break
            if cancelled:
                raise asyncio.CancelledError

        return drain

    def _scan_paths_max_mtime_ns(self, roots: Iterable[Path]) -> int | None:
        # Keep the existing scan boundary for callers and controlled cancellation tests.
        state = self._scan_state
        cursor = state.cursor if state is not None else None
        roots = tuple(roots)
        if state is not None and state.scan_roots != roots:
            if cursor is not None:
                cursor.close()
                state.cursor = cursor = None
            state.scan_roots = roots
            state.scan_complete = False
        if cursor is None:
            watched = (
                Path(state.project_root) / "Packages/manifest.json"
                if state is not None and state.project_root
                else None
            )
            cursor = ScanCursor(roots, watched)
            if state is not None:
                state.cursor = cursor
                state.scan_started_unix_ms = _now_unix_ms()
                state.scan_processed_entries = 0
                state.scan_processed_bytes = 0
        cursor.advance(self._max_entries, self._max_scan_bytes, self._scan_stopped)
        if state is not None:
            state.scan_updated_unix_ms = _now_unix_ms()
            state.scan_processed_entries = cursor.count
            state.scan_processed_bytes += cursor.bytes_read
        if state is None:
            cursor.close()
        elif self._active_stop is None or not self._active_stop.is_set():
            # Coverage belongs to the last verified pass. Routine rechecks do not
            # revoke it; a changed scope or incomplete traversal does.
            state.scan_limited_reason = state.manifest_limited_reason or (
                cursor.limit_reason or "filesystem_coverage_limited" if cursor.limited else None
            )
            state.scan_limited = state.scan_limited_reason is not None
            if state.scan_limited:
                state.scan_complete = False
        return cursor.newest

    def _scan_stopped(self) -> bool:
        return (
            config.http_remote_hosted
            or (self._active_stop is not None and self._active_stop.is_set())
            or (self._scan_deadline > 0 and time.monotonic() >= self._scan_deadline)
        )

    @staticmethod
    def _existing_directory_roots(roots: Iterable[str]) -> list[Path]:
        existing = []
        for root in roots:
            candidate = Path(root)
            try:
                if candidate.is_dir():
                    existing.append(candidate)
            except OSError:
                continue
        return existing

    def _resolve_manifest_extra_roots(
        self, project_root: Path, st: ExternalChangesState
    ) -> list[Path]:
        """
        Parse Packages/manifest.json for local file: dependencies and resolve them to absolute paths.
        Returns a list of Paths that exist and are directories.
        """
        manifest_path = project_root / "Packages" / "manifest.json"
        if self._scan_stopped():
            st.manifest_limited_reason = "manifest_scan_budget"
            return []
        try:
            stat = manifest_path.stat()
        except FileNotFoundError:
            st.extra_roots = []
            st.manifest_content_hash = None
            st.manifest_limited_reason = None
            return []
        except OSError:
            st.manifest_limited_reason = "manifest_unreadable"
            return []

        cached = st.manifest_limited_reason is None
        st.manifest_limited_reason = None
        try:
            if stat.st_size > self._max_manifest_bytes:
                st.manifest_limited_reason = "manifest_byte_limit"
                raise ValueError("Local package manifest exceeds scanner budget")
            # Bound the read itself, including a file that grows after stat.
            with manifest_path.open("rb") as source:
                raw = source.read(self._max_manifest_bytes + 1)
            if len(raw) > self._max_manifest_bytes:
                st.manifest_limited_reason = "manifest_byte_limit"
                raise ValueError("Local package manifest exceeds scanner budget")
            digest = content_digest(raw).digest()
            if cached and st.extra_roots is not None and st.manifest_content_hash == digest:
                return self._existing_directory_roots(st.extra_roots)
            st.manifest_content_hash = digest
            doc = json.loads(raw)
        except (OSError, ValueError, UnicodeError):
            st.manifest_limited_reason = (
                st.manifest_limited_reason or "manifest_unreadable_or_invalid"
            )
            st.extra_roots = []
            return []

        deps = doc.get("dependencies") if isinstance(doc, dict) else None
        if not isinstance(deps, dict):
            if deps is not None or not isinstance(doc, dict):
                st.manifest_limited_reason = "manifest_invalid_dependencies"
            st.extra_roots = []
            return []

        roots: list[str] = []
        base_dir = manifest_path.parent

        for _, ver in deps.items():
            if self._scan_stopped():
                st.manifest_limited_reason = "manifest_scan_budget"
                break
            if not isinstance(ver, str):
                continue
            v = ver.strip()
            if not v.startswith("file:"):
                continue
            suffix = v[len("file:") :].strip()
            if not suffix or len(suffix) > 4096:
                continue
            # Decode explicit file:/// URIs, including Windows drives.
            # Keep absolute native and relative file: paths literal (they may contain '%').
            if suffix.startswith("///"):
                candidate = Path(url2pathname(suffix))
            elif suffix.startswith("/"):
                candidate = Path(suffix)
            else:
                candidate = (base_dir / suffix).resolve()
            if len(roots) >= self._max_extra_roots:
                st.manifest_limited_reason = "local_package_root_limit"
                break
            roots.append(str(candidate))

        # De-dupe, preserve order
        deduped: list[str] = []
        seen = set()
        for r in roots:
            if r not in seen:
                seen.add(r)
                deduped.append(r)

        st.extra_roots = deduped
        return self._existing_directory_roots(deduped)

    def _needs_pass(self, instance_id: str, request: ScanRequest | None) -> bool:
        if request is None:
            return False
        with self._state_lock:
            st = self._states.get(instance_id)
            return st is None or st.scan_complete is not True or st.verified_order <= request.after

    def _admission_result(
        self, instance_id: str, request: ScanRequest
    ) -> dict[str, int | bool | str | None]:
        # Publish the generation and its dirty bit together. Routine observations
        # retain the previous complete pass while a new one is in progress.
        with self._state_lock:
            result = self._cached_result(instance_id)
            request.pending = self._needs_pass(instance_id, request)
            st = self._states.get(instance_id)
            if (
                request.pending
                and st is not None
                and not st.suspended
                and st.project_root
                and st.pass_order >= 0
                and st.pass_order <= request.after
                and not st.scan_limited
            ):
                # A poll may finish an older cursor and be the last observation
                # of a refresh. Own the fresh pass even without another poll.
                st.follow_up = True
            if request.pending and result["external_changes_scan_complete"] is True:
                result.update(
                    external_changes_scan_complete=False,
                    external_changes_scan_in_progress=True,
                    external_changes_scan_retry_after_ms=500,
                )
            return result

    def update_and_get(self, instance_id: str) -> dict[str, int | bool | str | None]:
        """Run one bounded local scan, or return cached state when another is active."""
        if config.http_remote_hosted or len(instance_id) > 256:
            return _EMPTY_RESULT.copy()
        request = _force_scan.get()
        if self._scan_lock.acquire(blocking=False):
            result = self._run_update_locked(
                instance_id, threading.Event(), self._needs_pass(instance_id, request)
            )
        else:
            result = self._cached_result(instance_id)
        return result if request is None else self._admission_result(instance_id, request)

    async def update_and_get_async(self, instance_id: str) -> dict[str, int | bool | str | None]:
        """Offload local traversal; cancellation requests cooperative worker stop."""
        if config.http_remote_hosted or len(instance_id) > 256:
            return _EMPTY_RESULT.copy()
        request = _force_scan.get()
        force = self._needs_pass(instance_id, request)
        while not self._scan_lock.acquire(blocking=False):
            if not force:
                return (
                    self._cached_result(instance_id)
                    if request is None
                    else self._admission_result(instance_id, request)
                )
            # Only a strict admission waits, inside the caller's observation timeout.
            await asyncio.sleep(0.01)
            if config.http_remote_hosted:
                return _EMPTY_RESULT.copy()
        # A throttled read needs no filesystem work. Avoid queuing its cached
        # snapshot behind unrelated commands in the shared executor, while
        # retaining the same state expiry and LRU updates as a worker read.
        with self._state_lock:
            st = self._get_state(instance_id)
            force = st.follow_up or self._needs_pass(instance_id, request)
            if (
                st.last_scan_unix_ms is not None
                and st.cursor is None
                and not force
                and _now_unix_ms() - st.last_scan_unix_ms
                < max(self._scan_interval_ms, st.routine_delay_ms)
            ):
                self._scan_lock.release()
                return (
                    self._cached_result(instance_id)
                    if request is None
                    else self._admission_result(instance_id, request)
                )
        stop = threading.Event()
        try:
            from services.execution_receipt_context import submit_owned_executor

            future = submit_owned_executor(
                asyncio.get_running_loop(),
                None,
                self._run_update_locked,
                instance_id,
                stop,
                force,
            )
            self._worker_future = future
        except BaseException:
            self._scan_lock.release()
            raise
        try:
            result = await asyncio.shield(future)
            if request is not None:
                result = self._admission_result(instance_id, request)
            self._continue_pending_scan()
            return result
        finally:
            stop.set()

    def _continue_pending_scan(self) -> None:
        """Own continuation independently of request polling and request Context."""
        if self._progress_task is not None and not self._progress_task.done():
            return
        with self._state_lock:
            if any(state.cursor is not None or state.follow_up for state in self._states.values()):
                self._progress_task = asyncio.create_task(
                    self._finish_pending_scans(), context=Context()
                )

    async def _finish_pending_scans(self) -> None:
        """Finish pending passes fairly; advancing a state moves it to the LRU tail."""
        state = None
        try:
            while not config.http_remote_hosted:
                with self._state_lock:
                    pending = next(
                        (
                            (key, value)
                            for key, value in self._states.items()
                            if value.cursor is not None or value.follow_up
                        ),
                        None,
                    )
                if pending is None:
                    break
                instance_id, state = pending
                await asyncio.sleep(0.01)
                if self._states.get(instance_id) is not state or (
                    state.cursor is None and not state.follow_up
                ):
                    continue
                await self.update_and_get_async(instance_id)
        except asyncio.CancelledError:
            # The request waiter may stop immediately; this scanner-owned task
            # drains its cooperative worker before retiring the continuation.
            future = self._worker_future
            while future is not None:
                try:
                    await asyncio.shield(future)
                except asyncio.CancelledError:
                    if future.cancelled():
                        break
                    continue
                except Exception:
                    logger.warning(
                        "External-change scan worker failed during shutdown", exc_info=True
                    )
                break
            raise
        except Exception:
            # This is a detached task boundary: retain failure evidence for the next read.
            if state is not None:
                state.scan_complete = False
                state.scan_limited = True
                state.scan_limited_reason = "scan_worker_failed"
                self._release_state(state)
            logger.warning("External-change scan continuation failed", exc_info=True)
        finally:
            if config.http_remote_hosted:
                with self._state_lock:
                    for state in self._states.values():
                        self._release_state(state)
                        state.scan_complete = False
            if self._progress_task is asyncio.current_task():
                self._progress_task = None

    @staticmethod
    def _scan_progress(st: ExternalChangesState) -> dict[str, int | None]:
        started = st.scan_started_unix_ms
        end = _now_unix_ms() if st.cursor is not None else st.scan_updated_unix_ms
        return {
            "external_changes_scan_started_unix_ms": started,
            "external_changes_scan_processed_entries": st.scan_processed_entries
            if started is not None
            else None,
            "external_changes_scan_processed_bytes": st.scan_processed_bytes
            if started is not None
            else None,
            "external_changes_scan_elapsed_ms": max(0, end - started)
            if end is not None and started is not None
            else None,
            "external_changes_scan_retry_after_ms": 500
            if st.cursor is not None
            else 0
            if st.scan_complete is True
            else None,
        }

    def _cached_result(self, instance_id: str) -> dict[str, int | bool | str | None]:
        with self._state_lock:
            st = self._states.get(instance_id)
            if st is None or st.suspended:
                return _EMPTY_RESULT.copy()
            return {
                "external_changes_dirty": st.dirty,
                "external_changes_last_seen_unix_ms": st.external_changes_last_seen_unix_ms,
                "dirty_since_unix_ms": st.dirty_since_unix_ms,
                "last_cleared_unix_ms": st.last_cleared_unix_ms,
                "external_changes_scan_complete": st.scan_complete,
                "external_changes_scan_limited": st.scan_limited,
                "external_changes_scan_in_progress": st.cursor is not None,
                "external_changes_scan_limited_reason": st.scan_limited_reason,
                **self._scan_progress(st),
            }

    def _run_update_locked(
        self, instance_id: str, stop: threading.Event, force: bool = False
    ) -> dict[str, int | bool | str | None]:
        self._active_stop = stop
        self._scan_deadline = time.monotonic() + self._max_scan_seconds
        try:
            if config.http_remote_hosted:
                return _EMPTY_RESULT.copy()
            return self._update_and_get(instance_id, force=force)
        finally:
            state = self._scan_state
            if (
                state is not None
                and state.cursor is not None
                and (
                    stop.is_set()
                    or config.http_remote_hosted
                    or self._states.get(instance_id) is not state
                )
            ):
                state.cursor.close()
                state.cursor = None
                state.last_scan_unix_ms = None
                if config.http_remote_hosted or self._states.get(instance_id) is not state:
                    state.scan_complete = False
            self._scan_state = None
            self._active_stop = None
            self._scan_deadline = 0.0
            self._scan_lock.release()

    def _update_and_get(
        self, instance_id: str, *, force: bool = False
    ) -> dict[str, int | bool | str | None]:
        """
        Returns a small dict suitable for embedding in editor_state_v2.assets:
          - external_changes_dirty
          - external_changes_last_seen_unix_ms
          - dirty_since_unix_ms
          - last_cleared_unix_ms
        """
        st = self._get_state(instance_id)
        if st.suspended:
            return _EMPTY_RESULT.copy()

        if _in_pytest():
            return {
                "external_changes_dirty": st.dirty,
                "external_changes_last_seen_unix_ms": st.external_changes_last_seen_unix_ms,
                "dirty_since_unix_ms": st.dirty_since_unix_ms,
                "last_cleared_unix_ms": st.last_cleared_unix_ms,
                "external_changes_scan_complete": st.scan_complete,
                "external_changes_scan_limited": st.scan_limited,
                "external_changes_scan_in_progress": st.cursor is not None,
                "external_changes_scan_limited_reason": st.scan_limited_reason,
                **self._scan_progress(st),
            }

        now = _now_unix_ms()
        if (
            st.last_scan_unix_ms is not None
            and st.cursor is None
            and not force
            and not st.follow_up
            and (now - st.last_scan_unix_ms) < max(self._scan_interval_ms, st.routine_delay_ms)
        ):
            return {
                "external_changes_dirty": st.dirty,
                "external_changes_last_seen_unix_ms": st.external_changes_last_seen_unix_ms,
                "dirty_since_unix_ms": st.dirty_since_unix_ms,
                "last_cleared_unix_ms": st.last_cleared_unix_ms,
                "external_changes_scan_complete": st.scan_complete,
                "external_changes_scan_limited": st.scan_limited,
                "external_changes_scan_in_progress": st.cursor is not None,
                "external_changes_scan_limited_reason": st.scan_limited_reason,
                **self._scan_progress(st),
            }

        st.last_scan_unix_ms = now

        project_root = st.project_root
        if not project_root:
            return {
                "external_changes_dirty": st.dirty,
                "external_changes_last_seen_unix_ms": st.external_changes_last_seen_unix_ms,
                "dirty_since_unix_ms": st.dirty_since_unix_ms,
                "last_cleared_unix_ms": st.last_cleared_unix_ms,
                "external_changes_scan_complete": st.scan_complete,
                "external_changes_scan_limited": st.scan_limited,
                "external_changes_scan_in_progress": st.cursor is not None,
                "external_changes_scan_limited_reason": st.scan_limited_reason,
                **self._scan_progress(st),
            }

        started_order = next(_scan_order)
        root = Path(project_root)
        paths = [root / "Assets", root / "ProjectSettings", root / "Packages"]
        # Include any local package roots referenced by file: deps in Packages/manifest.json
        with self._state_lock:
            if self._states.get(instance_id) is not st:
                return self._cached_result(instance_id)
            self._scan_state = st
        previous_digest = st.manifest_content_hash
        selection = replace(st)
        try:
            paths.extend(self._resolve_manifest_extra_roots(root, selection))
        except Exception:
            selection.manifest_limited_reason = "manifest_resolution_failed"
        with self._state_lock:
            if self._states.get(instance_id) is not st or (
                self._active_stop is not None and self._active_stop.is_set()
            ):
                st.last_scan_unix_ms = None
                return self._cached_result(instance_id)
            st.manifest_content_hash = selection.manifest_content_hash
            st.manifest_limited_reason = selection.manifest_limited_reason
            st.extra_roots = selection.extra_roots
        if previous_digest != st.manifest_content_hash and st.cursor is not None:
            st.cursor.close()
            st.cursor = None
            st.scan_complete = False
        if st.cursor is None:
            st.pass_order = started_order
            st.follow_up = False
        newest = self._scan_paths_max_mtime_ns(paths)
        with self._state_lock:
            if (
                self._states.get(instance_id) is not st
                or config.http_remote_hosted
                or (self._active_stop is not None and self._active_stop.is_set())
            ):
                return self._cached_result(instance_id)
            cursor = st.cursor
            if cursor is not None and cursor.complete:
                finished = _now_unix_ms()
                elapsed = max(0, finished - (st.scan_started_unix_ms or finished))
                st.last_scan_unix_ms = finished
                st.routine_delay_ms = (
                    min(120_000, elapsed * 4)
                    if self._scan_interval_ms > 0 and not st.scan_limited
                    else 0
                )
                current = (cursor.count, cursor.digest)
                if (
                    not st.manifest_limited_reason
                    and cursor.watched_digest != st.manifest_content_hash
                ):
                    # The walker observed different package selection bytes.
                    # Never advance the dirty watermark for a mixed traversal.
                    st.scan_complete = False
                    st.last_scan_unix_ms = None
                    cursor.close()
                    st.cursor = None
                    return self._cached_result(instance_id)
                changed = st.scan_limited or (
                    st.fingerprint is not None and current != st.fingerprint
                )
                if not st.scan_limited:
                    st.fingerprint = current
                    st.scan_complete = True
                    st.verified_order = st.pass_order
                if newest is not None:
                    st.last_seen_mtime_ns = (
                        newest
                        if st.last_seen_mtime_ns is None
                        else max(st.last_seen_mtime_ns, newest)
                    )
                if changed:
                    st.revision += 1
                    st.external_changes_last_seen_unix_ms = now
                    if not st.dirty:
                        st.dirty = True
                        st.dirty_since_unix_ms = now
                cursor.close()
                st.cursor = None

        return {
            "external_changes_dirty": st.dirty,
            "external_changes_last_seen_unix_ms": st.external_changes_last_seen_unix_ms,
            "dirty_since_unix_ms": st.dirty_since_unix_ms,
            "last_cleared_unix_ms": st.last_cleared_unix_ms,
            "external_changes_scan_complete": st.scan_complete,
            "external_changes_scan_limited": st.scan_limited,
            "external_changes_scan_in_progress": st.cursor is not None,
            "external_changes_scan_limited_reason": st.scan_limited_reason,
            **self._scan_progress(st),
        }


# Global singleton (simple, process-local)
external_changes_scanner = ExternalChangesScanner()

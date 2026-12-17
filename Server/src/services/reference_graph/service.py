"""Server-owned graph sessions. Tool input never selects a user or database."""

from __future__ import annotations

import asyncio
from contextlib import AsyncExitStack, ExitStack, asynccontextmanager, contextmanager
import contextvars
import weakref
from dataclasses import dataclass, field
import getpass
import json
import os
from pathlib import Path
import re
import sqlite3
import sys
import threading
import time

from core.config import config
from services.credential_lease import (
    CredentialLease,
    CredentialLeaseError,
    bind_credential_lease,
    current_credential_lease,
    require_credential_lease,
)
from services.operation_permissions import OperationPermissionError, authorize_operation
from services.reference_graph.action_options import GRAPH_ACTION_OPTIONS
from services.reference_graph.analysis import ANALYSIS_VERSION, validate_rule
from services.reference_graph import commit_evidence
from services.reference_graph.collection_protocol import integer, text
from services.reference_graph.external import ExternalSource
from services.reference_graph.reconcile import (
    Reconciler,
    RequestedAssetChanged,
    cancellable_thread,
    drained_thread,
)
from services.reference_graph.response_budget import GraphResponseTooLarge, require_response
from services.reference_graph.storage_budget import LiveScope
from services.reference_graph.store import (
    Edge,
    GraphScope,
    GraphStore,
    InvalidGraphRequest,
    RevisionConflict,
    _hash,
    _json,
    check_owned_path,
)
from services.reference_graph.workspace import GraphWorkspace
from services.tools import get_unity_instance_from_context
from transport.legacy.unity_connection import async_send_command_with_retry
from transport.unity_transport import send_with_unity_instance
from transport.command_timeout import configured_wait_timeout


_exploration_stop = contextvars.ContextVar("reference_graph_exploration_stop", default=None)


def _check_exploration_stop() -> None:
    stop = _exploration_stop.get()
    if stop is not None and stop.is_set():
        raise InterruptedError("Exploration validation cancelled")


class ScopeChanged(RevisionConflict):
    """A watcher cannot follow a replacement Editor into another graph."""


class ReferenceCollectionError(OSError):
    """The native collector could not read the requested evidence."""


def _is_unity_asset_page(page: dict) -> bool:
    # Empty pages also have no external grants, manual endpoints or runtime paths to check.
    return not page.get("coverage") and all(
        edge["provider"] == "unity"
        and edge["owner"].startswith("asset:")
        and isinstance(edge.get("target"), str)
        and edge["target"].startswith("asset:")
        for edge in page["edges"]
    )


def state_root() -> Path:
    override = os.environ.get("UNITY_MCP_REFERENCE_GRAPH_DIR")
    if override:
        if not Path(override).is_absolute():
            raise ValueError("Reference graph directory must be absolute")
        return Path(override)
    if sys.platform == "win32":
        base = Path(os.environ.get("LOCALAPPDATA", str(Path.home() / "AppData/Local")))
    elif sys.platform == "darwin":
        base = Path.home() / "Library/Application Support"
    else:
        base = Path(os.environ.get("XDG_STATE_HOME", str(Path.home() / ".local/state")))
    if not base.is_absolute():
        raise ValueError("OS state directory must be absolute")
    return base / "unity-mcp/reference-graphs"


def local_user() -> str:
    # Resolved only from the server process, never request state or a tool field.
    uid = str(os.getuid()) if hasattr(os, "getuid") else getpass.getuser()
    return "local:" + _hash((uid, str(Path.home().absolute())))


def _native_matches_progress(progress: dict, editor: dict) -> bool:
    return bool(
        progress.get("initialized", False)
        and progress.get("epoch") == editor.get("epoch")
        and progress.get("after") == editor.get("revision")
        and progress.get("editor", {}).get("compilation_context")
        == editor.get("compilation_context")
        and progress.get("phase") == "idle"
        and not any(
            editor.get(key)
            for key in ("compiling", "importing", "compilation_failed", "addressables_event_error")
        )
    )


def _native_current(matches_editor, ignore_verified, status, counts, analysis_pending, providers):
    return (
        matches_editor
        and ignore_verified
        and status["queue_idle"]
        and not counts["dirty_assets"]
        and not analysis_pending
        and not providers["addressables"]["errors"]
    )


def _observe_saved_status(root: Path, scope: GraphScope, editor: dict) -> dict:
    # Resolve no workspace ownership, migration, admission, or reconciliation on this path.
    store = GraphStore(root / (scope.key + ".sqlite"), scope, read_only=True)
    if not store.path.exists():
        if any(Path(str(store.path) + suffix).exists() for suffix in ("-wal", "-shm", "-journal")):
            raise RuntimeError("Stored graph is unavailable")
        return {
            "initialized": False,
            "revision": 0,
            "ready": 0,
            "pending": 0,
            "errors": 0,
            "current": False,
            "native_current": False,
            "coverage": "partial_static",
            "providers": {},
            "progress": {"phase": "not_initialized"},
        }
    workspace = GraphWorkspace(store)
    try:
        with store.read_snapshot(), store._connect() as db:
            if not store._validate_identity(db):
                raise RuntimeError("Stored graph requires initialization")
            status = store.status()
            counts = workspace.counts()
            providers = workspace.provider_status(bounded=True)
            progress = workspace.progress(bounded=True)
            admission_current = workspace.ignore_current(editor, bounded=True)
            analysis_pending = (
                workspace.state("analysis_version", bounded=True) != ANALYSIS_VERSION
                or workspace.state("analysis_dirty", False, bounded=True)
                or not store._rule_guards_installed(db)
                or not store._configuration_guards_installed(db)
            )
            policy_pending = workspace._policy_pending(db)
    except sqlite3.DatabaseError as error:
        raise RuntimeError("Stored graph status is unavailable") from error
    native_current = _native_current(
        editor.get("native_inputs_observed") is True and _native_matches_progress(progress, editor),
        admission_current and not policy_pending,
        status,
        counts,
        analysis_pending,
        providers,
    )
    return {
        **status,
        **counts,
        "progress": progress,
        "providers": providers,
        "coverage": "partial_static",
        "current": native_current
        and "external_summary" not in providers
        and not any(key.startswith("external:") for key in providers),
        "native_current": native_current,
        "analysis_pending": bool(analysis_pending),
        "policy_choice_required": policy_pending,
    }


def _partial_proof_current(entry: Entry, editor: dict, fence: tuple) -> bool:
    proof = entry.engine.partial_proof
    return bool(
        proof
        and entry.engine._gate.locked()
        and proof[0] == fence[1:]
        and all(
            editor.get(key) == proof[1].get(key)
            for key in (
                "epoch",
                "revision",
                "ignore_state",
                "ignore_revision",
                "compilation_context",
            )
        )
        and not any(
            editor.get(key)
            for key in ("compiling", "importing", "compilation_failed", "addressables_event_error")
        )
    )


def _catalog_matches_editor(progress: dict, editor: dict) -> bool:
    return bool(
        progress.get("initialized")
        and not progress.get("census")
        and progress.get("epoch") == editor.get("epoch")
        and progress.get("after") == editor.get("revision")
    )


def _collection_hint(graph: dict, matches_editor: bool) -> str | None:
    progress = graph["progress"]
    phase = progress.get("phase")
    if (
        phase == "error"
        or graph["worker_error"]
        or graph["errors"]
        or graph["failed_assets"]
        or progress.get("external_errors")
        or progress.get("external_error_count")
        or graph["providers"]["addressables"]["errors"]
    ):
        return "Collection reported an error. References may be missing. Check graph status before retrying."
    if graph.get("analysis_pending"):
        return (
            "Reference analysis is being refreshed. More references may appear after it finishes."
        )
    if phase == "idle" and matches_editor and graph["queue_idle"] and not graph["dirty_assets"]:
        return None
    if phase == "waiting_for_editor":
        return "Collection is waiting for the Editor. More references may appear after it resumes."
    if phase in {"not_initialized", "changes_pending", "idle"}:
        return "Reference collection is pending. More references may appear after it finishes."
    return "Reference collection is in progress. More references may appear. Run the query again after collection finishes."


async def native_send(instance: str, params: dict) -> dict:
    result = await send_with_unity_instance(
        async_send_command_with_retry,
        instance,
        "manage_reference_graph",
        params,
        retry_on_reload=False,
    )
    if hasattr(result, "model_dump"):
        result = result.model_dump()
    if (
        not isinstance(result, dict)
        or result.get("success") is not True
        or not isinstance(result.get("data"), dict)
    ):
        reason = (
            result.get("error", "Reference collector unavailable")
            if isinstance(result, dict)
            else "Invalid collector response"
        )
        if reason == "reference_scope_changed":
            raise ScopeChanged("The selected Editor instance or project changed")
        if params.get("action") == "inventory" and (
            reason == "reference_inventory_snapshot_invalid"
            or reason == "reference_collection_unavailable"
            # Earlier Editors report an invalid inventory cursor only in the message.
            and result.get("message")
            in (
                "Inventory snapshot expired; restart the census.",
                "Inventory continuation requires its snapshot.",
                "Inventory offset is past the snapshot.",
            )
        ):
            raise RevisionConflict(
                str(result.get("message") or "Inventory snapshot is no longer valid")
            )
        if reason == "reference_collection_unavailable":
            if (
                "asset_guard" in params
                and result.get("message") == "Unsupported reference collection fields."
            ):
                raise RequestedAssetChanged
            raise ReferenceCollectionError(str(result.get("message", reason)))
        raise RuntimeError(str(reason))
    return result["data"]


@dataclass
class Entry:
    workspace: GraphWorkspace
    instance: str
    collect: object
    check: object
    engine: Reconciler
    task: asyncio.Task | None = None
    wake: asyncio.Event = field(default_factory=asyncio.Event)
    force: bool = False
    full_external: bool = False
    error: str | None = None
    leases: list[tuple[CredentialLease, float]] = field(default_factory=list, repr=False)
    last_used: float = field(default_factory=time.monotonic)
    active_requests: int = 0
    request_tasks: set[asyncio.Task] = field(default_factory=set, repr=False)
    requests_drained: asyncio.Event = field(default_factory=asyncio.Event)
    retired: bool = False
    watching: bool = True
    combined_ignore_status: bool = False
    combined_ignore_needed: bool = False
    drain: asyncio.Task | None = None
    idle_check: asyncio.TimerHandle | None = None

    def __post_init__(self):
        self.requests_drained.set()

    @property
    def watcher_running(self) -> bool:
        return self.watching and self.task is not None and not self.task.done()


@dataclass
class _WatchProgress:
    failures: int = 0
    caught_up: bool = False


@dataclass
class _Route:
    users: int = 0
    sequence: int = 0
    observed: int = -1
    scope: str | None = None

    def observe(self, ticket: int, scope: str) -> None:
        if ticket > self.observed:
            self.observed, self.scope = ticket, scope
        self.check(scope)

    def check(self, scope: str) -> None:
        if self.scope != scope:
            raise ScopeChanged("A newer request resolved a replacement Editor; retry the request")


# Set only by the write wrapper. Native tool options cannot opt in.
automatic_preparation = contextvars.ContextVar("automatic_preparation", default=None)
automatic_admission_seconds = contextvars.ContextVar("automatic_admission_seconds", default=1.0)


class ReferenceGraphService:
    POLL_SECONDS = 5
    RETRY_SECONDS = 30
    PARK_FAILURES = 3
    IDLE_SECONDS = 300

    def __init__(self, root: Path | None = None, *, send=native_send):
        self.root = root
        self.send = send
        self.entries: dict[str, Entry] = {}
        self.tasks: set[asyncio.Task] = set()
        self.closed = False
        self._close_task: asyncio.Task | None = None
        self.lock = asyncio.Lock()
        self._coordination: dict[str, tuple[asyncio.Lock, int]] = {}
        self._routes: dict[str, _Route] = {}
        self._live_scopes: dict[str, LiveScope] = {}
        self._resolving = 0
        self._resolve_tasks: set[asyncio.Task] = set()
        self._resolved = asyncio.Event()
        self._resolved.set()

    @staticmethod
    def _now() -> float:
        return time.monotonic()

    @asynccontextmanager
    async def _coordinate(self, key: str):
        # Count waiters as well as holders so cancellation cannot split a lock.
        lock, users = self._coordination.get(key, (asyncio.Lock(), 0))
        self._coordination[key] = (lock, users + 1)
        try:
            async with lock:
                yield
        finally:
            _, users = self._coordination[key]
            if users == 1:
                del self._coordination[key]
            else:
                self._coordination[key] = (lock, users - 1)

    @staticmethod
    def _selector(user, instance):
        return _hash((user, instance.rsplit("@", 1)[-1]))

    @contextmanager
    def _route(self, user: str, instance: str):
        # The transport accepts both Name@hash and hash. Keep the original selector
        # for native dispatch, but order replacement observations across both spellings.
        key = self._selector(user, instance)
        route = self._routes.setdefault(key, _Route())
        route.users += 1
        route.sequence += 1
        try:
            yield route, route.sequence
        finally:
            route.users -= 1
            if not route.users:
                self._routes.pop(key)

    @contextmanager
    def _resolving_request(self):
        if self.closed:
            raise RuntimeError("Reference graph service is stopping")
        self._resolving += 1
        request = asyncio.current_task()
        self._resolve_tasks.add(request)
        self._resolved.clear()
        try:
            yield
        finally:
            self._resolving -= 1
            self._resolve_tasks.discard(request)
            if not self._resolving:
                self._resolved.set()

    async def resolve(self, ctx, action: str, *, combined: bool = False) -> tuple[Entry, dict]:
        with self._resolving_request():
            entry, status = await self._resolve(ctx, action, combined=combined)
            # Cached queries verify the persisted gate inside their existing
            # SQLite snapshot. Avoid opening an additional graph connection.
            deferred = combined and action == "query" and not entry.workspace.restart_policy_pending
            if not deferred and action not in {
                "status",
                "policy",
                "set_policy",
                "import_config",
            }:
                await drained_thread(entry.workspace.require_restart_policy)
            return entry, status

    async def observe_status(self, ctx) -> dict:
        """Read the authenticated Editor's graph without acquiring or extending a worker lease."""
        with self._resolving_request():
            instance = ctx.instance
            expected_editor, expected_project = ctx.reference_graph_expected_scope
            lease = await require_credential_lease() if config.http_remote_hosted else None
            user = "remote:" + lease.user_id if lease else local_user()
            with self._route(user, instance) as (route, ticket):
                editor = await self.send(
                    instance,
                    {
                        "action": "status",
                        "observe_only": True,
                        "expected_instance_id": expected_editor,
                        "expected_project_id": expected_project,
                    },
                )
                if (editor.get("instance_id"), editor.get("project_id")) != (
                    expected_editor,
                    expected_project,
                ):
                    raise ScopeChanged("The diagnostic bundle belongs to another Editor or project")
                if editor.get("observe_only") is not True:
                    raise RuntimeError("The Editor does not support passive graph observation")
                scope = GraphScope(user, expected_editor, expected_project)
                route.observe(ticket, scope.key)
                async with self._coordinate(scope.key):
                    route.check(scope.key)
                    graph = await drained_thread(
                        _observe_saved_status, self.root or state_root(), scope, editor
                    )
                    if lease:
                        await lease.check()
                    route.check(scope.key)
                    entry = self.entries.get(scope.key)
                    graph["watching"] = entry is not None and entry.watcher_running
                    return {"success": True, "data": {"scope": scope.key, "graph_status": graph}}

    async def _resolve(self, ctx, action: str, *, combined: bool = False) -> tuple[Entry, dict]:
        instance = await get_unity_instance_from_context(ctx)
        if not isinstance(instance, str) or not instance:
            raise ValueError("Select a Unity instance before using its reference graph")
        lease = await require_credential_lease() if config.http_remote_hosted else None
        if lease is not None:
            authorize_operation(lease.permissions, "manage_reference_graph", {"action": action})
        user = "remote:" + lease.user_id if lease else local_user()
        with self._route(user, instance) as (route, ticket):
            return await self._resolve_scope(
                instance,
                lease,
                user,
                route,
                ticket,
                getattr(ctx, "reference_graph_expected_scope", None),
                combined=combined,
            )

    async def _resolve_scope(
        self,
        instance: str,
        lease: CredentialLease | None,
        user: str,
        route: _Route,
        ticket: int,
        expected_scope=None,
        *,
        combined: bool = False,
    ) -> tuple[Entry, dict]:

        async def request_check():
            if lease is not None:
                await lease.check()

        await request_check()
        # The optional request contains no cached scope, snapshot, or policy.
        combined_candidate = combined and any(
            not entry.retired
            and entry.instance == instance
            and entry.workspace.store.scope.user_id == user
            and entry.combined_ignore_status
            and entry.combined_ignore_needed
            for entry in self.entries.values()
        )
        params = {"action": "status"}
        if combined_candidate:
            params["validate_ignore_current"] = True
        try:
            status = await self.send(instance, params)
        except ReferenceCollectionError:
            if not combined_candidate:
                raise
            # A route may have been replaced by an older Editor.
            status = await self.send(instance, {"action": "status"})
        await request_check()
        scope = GraphScope(user, status.get("instance_id"), status.get("project_id"))
        if expected_scope is not None and expected_scope != (scope.instance_id, scope.project_id):
            raise ScopeChanged("The operations panel belongs to another Editor or project")
        route.observe(ticket, scope.key)
        # Installation and retirement for one scope must not hold the global
        # registry lock while SQLite, native collection or cancellation drains.
        async with self._coordinate(scope.key):
            route.check(scope.key)
            async with self.lock:
                if self.closed:
                    raise RuntimeError("Reference graph service is stopping")
                selector = self._selector(user, instance)
                previous = self._live_scopes.get(selector)
                if previous is not None and previous.scope != scope.key:
                    # Positive replacement of the same transport route, not an idle timeout.
                    self._live_scopes.pop(selector).release()
                # Do not pin the retired store in a loop variable across
                # admission of its successor. Other live readers retain theirs.
                drains = [
                    self._retire(old_entry)
                    for old_key, old_entry in list(self.entries.items())
                    if old_entry.workspace.store.scope.user_id == scope.user_id
                    and (
                        old_key != scope.key
                        and self._selector(user, old_entry.instance) == selector
                        or old_key == scope.key
                        and old_entry.instance != instance
                    )
                ]
            if drains:
                await self._join(drains)
            entry = self.entries.get(scope.key)
            if entry is None:
                from services.reference_graph.restart import open_workspace

                workspace = await drained_thread(open_workspace, self.root or state_root(), scope)
                await request_check()
                async with self.lock:
                    if self.closed:
                        raise RuntimeError("Reference graph service is stopping")
                    route.check(scope.key)
                    entry = self._entry(workspace, instance)
                    self.entries[scope.key] = entry
                    if selector not in self._live_scopes:
                        self._live_scopes[selector] = LiveScope(workspace.store)
                entry.last_used = self._now()
                self._schedule_idle_check(entry)
            await request_check()
            route.check(scope.key)
            if entry.retired or self.entries.get(scope.key) is not entry:
                raise RevisionConflict(
                    "Reference graph request ownership changed; retry the request"
                )
            now = self._now()
            entry.last_used = now
            entry.combined_ignore_status = (
                type(status.get("ignore_current_validation")) is int
                and status.get("ignore_current_validation") == 1
                and status.get("ignore_watchers") is False
            )
            entry.leases = [
                (candidate, used)
                for candidate, used in entry.leases
                if candidate is not lease
                and not candidate.retired
                and now - used < self.IDLE_SECONDS
            ]
            if lease is not None:
                entry.leases.append((lease, now))
        return entry, status

    def _entry(self, workspace: GraphWorkspace, instance: str) -> Entry:
        scope = workspace.store.scope

        def active_lease():
            if entry.retired or self.closed:
                raise RevisionConflict(
                    "Reference graph request ownership changed; retry the request"
                )
            if not scope.user_id.startswith("remote:"):
                return None
            candidate = current_credential_lease()
            if candidate is None or scope.user_id != "remote:" + candidate.user_id:
                raise CredentialLeaseError()
            return candidate

        async def check():
            candidate = active_lease()
            if candidate is not None:
                await candidate.check()
            active_lease()

        def check_now():
            candidate = active_lease()
            if candidate is not None:
                candidate.check_now()

        async def send_requested_page(
            parameters: dict, lease: CredentialLease | None, probe_admission=None
        ):
            from services.operation_policy import OperationMode
            from services.registry import operation_invocation as invocation

            target = await invocation.capture_target(
                instance, user_id=lease.user_id if lease else None
            )
            if target is None:
                if probe_admission is not None:
                    raise RevisionConflict("Editor target changed before native mutation probe")
                raise RequestedAssetChanged
            admission = invocation.admission_for(target, OperationMode.EXCLUSIVE, expires_at=None)
            # A public policy replacement may already own the Editor. Wait for
            # Editor admission before checking the durable lease and path, then
            # dispatch under this same owner. Hold no SQLite lock while waiting.
            async with invocation.operation_session(admission):
                with ExitStack() as gate:
                    await drained_thread(gate.enter_context, workspace.requested_page_guard())
                    await check()
                    if probe_admission is not None:
                        await drained_thread(workspace.check_probe_admission, probe_admission)
                        return await self.send(instance, parameters)
                    proof = entry.engine.partial_proof
                    eligible = await drained_thread(
                        workspace.requested_asset,
                        entry.engine.worker,
                        (parameters["guid"],),
                        proof[0][0] if proof else None,
                    )
                    if not eligible or eligible["path"] != parameters["asset_guard"]["path"]:
                        raise RequestedAssetChanged
                    return await self.send(instance, parameters)

        async def collect(action: str, **values):
            await check()
            probe_admission = values.pop("probe_admission", None)
            parameters = {
                "action": action,
                **{key: value for key, value in values.items() if value is not None},
            }
            parameters.update(
                expected_instance_id=scope.instance_id, expected_project_id=scope.project_id
            )
            lease = active_lease()
            with bind_credential_lease(lease):
                if "asset_guard" in parameters or probe_admission is not None:
                    data = await send_requested_page(parameters, lease, probe_admission)
                else:
                    data = await self.send(instance, parameters)
            await check()
            if (
                data.get("instance_id") != scope.instance_id
                or data.get("project_id") != scope.project_id
            ):
                raise ScopeChanged("The selected Unity instance or project changed")
            return data

        result = Entry(
            workspace,
            instance,
            collect,
            check,
            Reconciler(
                workspace,
                collect,
                check,
                check_now,
                lambda configuration: self._operator_grant(scope, configuration),
            ),
        )
        entry = weakref.proxy(result)
        return result

    def _schedule_idle_check(self, entry):
        # Failed first requests may never install a watcher. No request context
        # or credential should survive in the delayed callback.
        remaining = self.IDLE_SECONDS - (self._now() - entry.last_used)
        entry.idle_check = asyncio.get_running_loop().call_later(
            max(0.01, remaining), self._check_idle, entry, context=contextvars.Context()
        )

    def _check_idle(self, entry):
        entry.idle_check = None
        if (
            self.closed
            or entry.retired
            or self.entries.get(entry.workspace.store.scope.key) is not entry
            or entry.watcher_running
        ):
            return
        if entry.active_requests:
            return  # completion re-arms the check
        if self._now() - entry.last_used < self.IDLE_SECONDS:
            self._schedule_idle_check(entry)
        else:
            self._retire(entry)

    def start(
        self, entry: Entry, *, force: bool = False, full_external: bool = False, wake: bool = True
    ) -> None:
        if self.closed:
            raise RuntimeError("Reference graph service is stopping")
        if entry.retired or self.entries.get(entry.workspace.store.scope.key) is not entry:
            raise RevisionConflict("Reference graph request ownership changed; retry the request")
        entry.force |= force
        entry.full_external |= full_external
        entry.watching = True
        if entry.idle_check is not None:
            entry.idle_check.cancel()
            entry.idle_check = None
        if wake:
            entry.wake.set()
        if entry.task is None or entry.task.done():
            # Do not retain an HTTP request, SDK session or execution receipt.
            entry.task = asyncio.create_task(self._watch(entry), context=contextvars.Context())
            self.tasks.add(entry.task)
            entry.task.add_done_callback(
                lambda task: self._finished(entry, task), context=contextvars.Context()
            )

    def _finished(self, entry: Entry, task: asyncio.Task) -> None:
        self.tasks.discard(task)
        if not task.cancelled():
            task.exception()
        if entry.task is task:
            entry.task = None
            if not entry.active_requests:
                self._retire(entry)

    async def _owner(self, entry: Entry) -> CredentialLease | None:
        if not entry.workspace.store.scope.user_id.startswith("remote:"):
            return None
        # Candidates are opaque handles, never saved authorization. Check each
        # exact generation again before pinning it for a single attempt.
        entry.leases = [(lease, used) for lease, used in entry.leases if not lease.retired]
        if entry.leases:
            latest = entry.leases[-1][0]
            now = self._now()
            entry.leases = [
                (lease, used)
                for lease, used in entry.leases
                if lease is latest or now - used < self.IDLE_SECONDS
            ]
        overloaded = False
        for lease, _ in reversed(entry.leases):
            try:
                await lease.check()
                authorize_operation(lease.permissions, "manage_reference_graph", {"action": "sync"})
                return lease
            except CredentialLeaseError as error:
                overloaded |= error.overloaded
            except OperationPermissionError:
                continue
        raise CredentialLeaseError(overloaded=overloaded)

    async def _poll_delay(self, entry: Entry, failures: int) -> None:
        delay = min(self.RETRY_SECONDS, self.POLL_SECONDS * 2 ** min(failures, 16))
        try:
            await asyncio.wait_for(entry.wake.wait(), delay)
        except TimeoutError:
            pass

    async def _watch_owner(
        self, entry: Entry, lease: CredentialLease | None, progress: _WatchProgress
    ) -> bool:
        """Keep native registrations and idle waits inside this exact owner's lifetime."""
        async with AsyncExitStack() as ownership:
            pinned = False
            try:
                while not self.closed and not entry.retired:
                    if not entry.active_requests and (
                        progress.failures >= self.PARK_FAILURES
                        or progress.caught_up
                        and self._now() - entry.last_used >= self.IDLE_SECONDS
                    ):
                        return True
                    if lease and not pinned:
                        await ownership.enter_async_context(lease.owner_lifetime())
                        pinned = True
                    entry.wake.clear()
                    force, entry.force = entry.force, False
                    full, entry.full_external = entry.full_external, False
                    progress.caught_up = False
                    try:
                        await entry.check()
                        progress.caught_up = await entry.engine.reconcile(
                            force_external=force, external_mode="full" if full else "tracked"
                        )
                        progress.failures, entry.error = 0, None
                    except (ScopeChanged, CredentialLeaseError):
                        raise
                    except (OSError, ValueError, RuntimeError) as error:
                        entry.error = type(error).__name__ + ": " + str(error)
                        progress.failures += 1
                    finally:
                        if not progress.caught_up:
                            entry.full_external |= full
                            entry.force |= force
                    if pinned and not entry.engine.external_changes.registrations:
                        # Preserve ordinary per-attempt capacity for scopes without handles.
                        await ownership.aclose()
                        pinned = False
                    await self._poll_delay(entry, progress.failures)
                    if lease is not None and await self._owner(entry) is not lease:
                        return False
                return True
            finally:
                await drained_thread(entry.engine.external_changes.close)

    async def _watch(self, entry: Entry) -> None:
        progress = _WatchProgress()
        while not self.closed and not entry.retired:
            entry.wake.clear()
            try:
                lease = await self._owner(entry)
                attempt = asyncio.create_task(self._watch_owner(entry, lease, progress))
                try:
                    if await asyncio.shield(attempt):
                        return
                except asyncio.CancelledError:
                    if asyncio.current_task().cancelling():
                        if not attempt.cancelling():
                            attempt.cancel()
                        await self._join([attempt])
                        raise
                    entry.error = "Reference reconciliation owner was cancelled"
                    progress.caught_up = False
            except ScopeChanged:
                return
            except CredentialLeaseError as error:
                entry.error = type(error).__name__ + ": " + str(error)
                if not error.overloaded:
                    return
                # Acquisition can be temporarily full even for a valid credential.
                # The request flags survive until a charged attempt can consume them.
                progress.caught_up = False
                progress.failures += 1
                if not entry.active_requests and progress.failures >= self.PARK_FAILURES:
                    return
                await self._poll_delay(entry, progress.failures)

    @staticmethod
    async def _join(tasks):
        """Drain owned work even if the caller is cancelled during cleanup."""
        joined = asyncio.gather(*tasks, return_exceptions=True)
        cancelled = False
        while not joined.done():
            try:
                await asyncio.shield(joined)
            except asyncio.CancelledError:
                cancelled = True
        joined.result()
        if cancelled:
            raise asyncio.CancelledError

    async def _stop(self, entry: Entry) -> None:
        if entry.task is not None:
            task = entry.task
            entry.task = None
            if not task.cancelling():
                task.cancel()
            await self._join([task])

    def _retire(self, entry: Entry) -> asyncio.Task:
        if entry.drain is not None:
            return entry.drain
        entry.retired = True
        if entry.idle_check is not None:
            entry.idle_check.cancel()
            entry.idle_check = None
        entry.engine.stopped.set()
        if self.entries.get(entry.workspace.store.scope.key) is entry:
            self.entries.pop(entry.workspace.store.scope.key)
        if entry.task is not None and not entry.task.cancelling():
            entry.task.cancel()
        for request in entry.request_tasks:
            if request is not asyncio.current_task() and not request.cancelling():
                request.cancel()
        entry.drain = asyncio.create_task(self._drain(entry), context=contextvars.Context())
        self.tasks.add(entry.drain)
        entry.drain.add_done_callback(self._drained, context=contextvars.Context())
        return entry.drain

    def _drained(self, task: asyncio.Task) -> None:
        self.tasks.discard(task)
        if not task.cancelled():
            task.exception()

    async def _drain(self, entry: Entry) -> None:
        await self._stop(entry)
        await entry.requests_drained.wait()
        async with entry.engine._gate:
            entry.engine.clear_caches()
            entry.leases.clear()

    @property
    def shutdown_status(self) -> dict:
        task = self._close_task
        state = "running"
        if task is not None:
            state = "draining"
            if task.done():
                state = "failed" if task.cancelled() or task.exception() is not None else "drained"
        return {
            "state": state,
            "pending_resolutions": self._resolving,
            "pending_drains": sum(not task.done() for task in self.tasks),
        }

    async def aclose(self) -> bool:
        """Observe shutdown without abandoning the actual thread/database owners."""
        if self._close_task is None:
            self.closed = True
            self._close_task = asyncio.create_task(
                self._close_owned(), context=contextvars.Context()
            )
            self._close_task.add_done_callback(self._observe_close, context=contextvars.Context())
        task = self._close_task
        # A completed owner may belong to a previous lifespan's closed loop.
        # Read its retained result without scheduling another callback there.
        if task.done():
            task.result()
            return True
        timeout = configured_wait_timeout("UNITY_MCP_REFERENCE_GRAPH_SHUTDOWN_TIMEOUT_SECONDS", 10)
        # wait does not cancel its input when this observer expires or is cancelled.
        done, _ = await asyncio.wait({task}, timeout=timeout)
        if task not in done:
            return False
        task.result()
        return True

    @staticmethod
    def _observe_close(task: asyncio.Task) -> None:
        if not task.cancelled():
            task.exception()

    async def _close_owned(self) -> None:
        async with self.lock:
            for current in list(self.entries.values()):
                self._retire(current)
                del current
            for request in self._resolve_tasks:
                if request is not asyncio.current_task() and not request.cancelling():
                    request.cancel()
        await self._resolved.wait()
        while self.tasks:
            await self._join(list(self.tasks))
            # gather may complete synchronously for done tasks (Python 3.14+).
            # Let their registry callbacks run before taking the next snapshot.
            await asyncio.sleep(0)
        # Retain route claims until workspace cleanup has drained. Release
        # their final references in one publication per state directory.
        LiveScope.release_all(self._live_scopes.values())
        self._live_scopes.clear()

    @staticmethod
    def _grant(
        scope: GraphScope, configuration: dict, policy: dict | None = None
    ) -> ExternalSource:
        ReferenceGraphService._operator_grant(scope, configuration)
        policy = policy or {}
        return ExternalSource(
            configuration,
            respect_gitignore=policy.get("respect_gitignore", True),
            exclude=policy.get("exclude", []),
        )

    @staticmethod
    def _operator_grant(scope: GraphScope, configuration: dict) -> None:
        # Filesystem authority belongs to the server operator, including local
        # transports. Tool-authored source configuration never grants a root.
        if scope.user_id.startswith("remote:"):
            grants = json.loads(os.environ.get("UNITY_MCP_REFERENCE_GRAPH_EXTERNAL_ROOTS", "{}"))
            allowed = grants.get(scope.user_id[7:], []) if isinstance(grants, dict) else []
        elif scope.user_id.startswith("local:"):
            allowed = json.loads(os.environ.get("UNITY_MCP_REFERENCE_GRAPH_LOCAL_ROOTS", "[]"))
        else:
            allowed = []
        if not isinstance(allowed, list):
            raise PermissionError("No operator-authorized external root")
        candidate = configuration.get("root")
        if not isinstance(candidate, str) or not Path(candidate).is_absolute():
            raise PermissionError("An authorized absolute external root is required")
        candidate = Path(candidate)
        for root in allowed:
            if not isinstance(root, str) or not Path(root).is_absolute():
                continue
            if not candidate.is_relative_to(Path(root)):
                continue
            parent = check_owned_path(Path(root)).resolve(strict=True)
            if check_owned_path(candidate).resolve(strict=True).is_relative_to(parent):
                return
        raise PermissionError(
            "External root requires operator authorization for this authenticated user"
        )

    def _validate_external(
        self, workspace: GraphWorkspace, result: dict, owner: str | None = None
    ) -> bool:
        self._validate_manual_endpoints(
            workspace,
            (
                node
                for edge in result.get("edges", [])
                if edge["provider"] == "manual"
                for node in (edge["owner"], edge["target"])
            ),
        )
        pairs = {
            (edge["provider"], edge["owner"])
            for edge in result.get("edges", [])
            if edge["provider"].startswith("external:")
        }
        pairs.update(
            (item["provider"], owner)
            for item in result.get("coverage", [])
            if item["provider"].startswith("external:")
        )
        metadata, policy, admission = workspace.external_validation(pairs, admission=True)
        for edge in result.get("edges", []):
            if edge["provider"].startswith("runtime:"):
                provenance = edge.get("provenance", {})
                for path in (
                    edge.get("source_path", ""),
                    provenance.get("path", ""),
                    provenance.get("target_path", ""),
                ):
                    if path and not admission(path):
                        raise RevisionConflict(
                            "Historical runtime evidence is excluded by the current collection policy"
                        )
        stale = set()
        adapters = {}
        repositories = {}
        for provider, identity in pairs:
            _check_exploration_stop()
            cached = metadata.get((provider, identity))
            if cached is None or not cached["enabled"]:
                raise RevisionConflict("External evidence changed; synchronize again")
            if provider not in adapters:
                configuration = json.loads(cached["config"])
                adapters[provider] = (
                    self._grant(workspace.store.scope, configuration, policy),
                    configuration,
                )
                repositories[provider] = adapters[provider][0].repository_revision()
            adapter = adapters[provider][0]
            stamp = _json(adapter.stamp(cached["path"]))
            provenance = json.loads(cached["provenance"] or "{}")
            if stamp != cached["stamp"] or provenance.get("repository") != repositories[provider]:
                stale.add((provider, identity))
        # Permission objects are request-local. Recheck operator revocation
        # after file access as well as at the next delivery fence.
        for _, configuration in adapters.values():
            self._operator_grant(workspace.store.scope, configuration)
        for edge in result.get("edges", []):
            if (edge["provider"], edge["owner"]) in stale:
                edge["stale"] = True
        for item in result.get("coverage", []):
            if (item["provider"], owner) in stale:
                item["state"] = "pending"
        if workspace.store.revision() != result["revision"]:
            raise RevisionConflict("Graph changed before delivery; restart the page")
        return bool(stale)

    def _validate_manual_endpoints(
        self, workspace: GraphWorkspace, owners, *, check_access: bool = False
    ) -> None:
        owners = {owner for owner in owners if owner.startswith("external:")}
        if not owners:
            return
        rows = workspace.external_nodes(owners)
        if {row["owner"] for row in rows} != owners:
            raise RevisionConflict(
                "Manual endpoint admission is unavailable; synchronize its source"
            )
        policy = workspace.policy(bounded=True)
        adapters = {}
        for row in rows:
            _check_exploration_stop()
            if not row["enabled"]:
                raise RevisionConflict("Manual endpoint source is no longer enabled")
            if row["provider"] not in adapters:
                adapters[row["provider"]] = self._grant(
                    workspace.store.scope, json.loads(row["config"]), policy
                )
            if not adapters[row["provider"]].admitted(row["path"]):
                raise RevisionConflict(
                    "Manual endpoint is excluded by the current collection policy"
                )
            if check_access:
                adapters[row["provider"]].stamp(row["path"])

    def _validate_checked_sources(
        self, workspace: GraphWorkspace, expected: dict, revision: int
    ) -> None:
        # A checked absence is evidence too: authorize every participating root,
        # including providers that supplied no rows to this particular page.
        sources = workspace.store.sources(bounded=True, enabled_external_only=True)
        versions = {source["provider"]: source["version"] for source in sources}
        expected_versions = {
            provider: state.get("source_version")
            for provider, state in expected.items()
            if provider.startswith("external:")
        }
        if versions != expected_versions:
            raise RevisionConflict("External sources changed before checked delivery")
        for source in sources:
            adapter = self._grant(
                workspace.store.scope, source["config"], workspace.policy(bounded=True)
            )
            if adapter.repository_revision() != expected[source["provider"]].get("repository"):
                raise RevisionConflict("Repository identity changed before checked delivery")
        for source in sources:
            self._operator_grant(workspace.store.scope, source["config"])
        if workspace.store.revision() != revision:
            raise RevisionConflict("Graph changed before checked delivery; restart the page")

    async def _validate_exploration_page(self, workspace: GraphWorkspace, result: dict) -> bool:
        stop = threading.Event()
        token = _exploration_stop.set(stop)
        try:
            return await drained_thread(
                self._validate_exploration, workspace, result, _cancel_event=stop
            )
        finally:
            _exploration_stop.reset(token)

    def _validate_exploration(self, workspace: GraphWorkspace, result: dict) -> bool:
        """Reauthorize current and historical evidence without retaining grants."""
        wanted = result.get("sources", {})
        # Validate the exact source versions of the selected evidence. Keep only
        # paths needed for historical checks and roots for the delivery fence.
        historical = {}
        if result.get("historical"):
            # An excluded manual endpoint invalidates its graph identity even
            # when the same file is also recorded as historical evidence.
            self._validate_manual_endpoints(
                workspace, result.get("_history_nodes", []), check_access=True
            )
            for provider, path in result["_history_access"]:
                if not provider.startswith("runtime:"):
                    historical.setdefault(provider, []).append(path)
        roots = {}
        if wanted:
            policy = workspace.policy(bounded=True)
            for provider, config in workspace.store.exploration_grants(wanted):
                _check_exploration_stop()
                adapter = self._grant(workspace.store.scope, config, policy)
                for path in historical.pop(provider, ()):
                    adapter.stamp(path)
                roots[provider] = {"root": config.get("root")}
                del adapter, config
        if historical:
            raise RevisionConflict("Historical source grant unavailable")
        if result.get("historical"):
            for provider, path in result["_history_access"]:
                # The captured bytes may differ today. Require access to the
                # original path, never assert historical evidence is current.
                if provider.startswith("runtime:"):
                    if not workspace.admitted(path):
                        raise RevisionConflict(
                            "Historical runtime evidence is excluded by the current collection policy"
                        )
            changed = False
        else:
            changed = self._validate_external(workspace, result)
            if "_search_proof" in result:
                from services.reference_graph.path_proof import batches

                evidence_batches = batches(workspace.store, result)
            else:
                legacy = result.get("_search_evidence", [])
                evidence_batches = (
                    legacy[start : start + 128] for start in range(0, len(legacy), 128)
                )
            for evidence in evidence_batches:
                changed |= self._validate_proof_batch(workspace, result, evidence)
        for root in roots.values():
            self._operator_grant(workspace.store.scope, root)
        if workspace.store.revision() != result["revision"]:
            raise RevisionConflict("Graph changed before exploration delivery; restart the page")
        return changed

    def _validate_proof_batch(self, workspace, result, evidence):
        _check_exploration_stop()
        try:
            self._validate_manual_endpoints(
                workspace,
                (
                    node
                    for edge in evidence
                    if edge["provider"] == "manual"
                    for node in (edge["owner"], edge["target"])
                ),
                check_access=True,
            )
            return self._validate_external(workspace, {**result, "edges": evidence})
        except GraphResponseTooLarge:
            if len(evidence) <= 1:
                raise
        # Compact proof rows can expand to large source configurations. Drop
        # the oversized attempt (including its traceback) before retrying.
        middle = len(evidence) // 2
        changed = self._validate_proof_batch(workspace, result, evidence[:middle])
        return self._validate_proof_batch(workspace, result, evidence[middle:]) or changed

    def _validate_receipt_sources(self, workspace: GraphWorkspace, expected: dict) -> None:
        """Reauthorize receipt metadata without fencing unrelated graph publication."""
        sources = {
            source["provider"]: source
            for source in workspace.store.sources(bounded=True)
            if source["enabled"] and source["provider"].startswith("external:")
        }
        if {provider: source["version"] for provider, source in sources.items()} != expected:
            raise RevisionConflict("Mutation source grants changed; restart receipt preparation")
        for source in sources.values():
            self._grant(workspace.store.scope, source["config"], workspace.policy(bounded=True))
            self._operator_grant(workspace.store.scope, source["config"])

    async def execute(self, ctx, action: str, options: dict) -> dict:
        contract = GRAPH_ACTION_OPTIONS.get(action)
        if contract is None or not isinstance(options, dict) or options.keys() - contract.fields:
            raise InvalidGraphRequest("Unsupported reference graph action or fields")
        for key in ("config", "edge"):
            if key in options and not isinstance(options[key], dict):
                raise InvalidGraphRequest(key + " must be an object")
        if "limit" in options and (type(options["limit"]) is not int or options["limit"] <= 0):
            raise InvalidGraphRequest("limit must be a positive integer page size")
        if action == "declare" and (
            not isinstance(options.get("owner"), str) or not options["owner"]
        ):
            raise InvalidGraphRequest("A declaration owner id is required")
        if action in {"query", "diagnostics", "impact", "path"} and (
            not isinstance(options.get("node"), str) or not options["node"]
        ):
            raise InvalidGraphRequest("A node id is required, for example asset:<Unity GUID>")
        if "direction" in options and options["direction"] not in ("incoming", "outgoing"):
            raise InvalidGraphRequest("Use incoming or outgoing for direction")
        if "commit" in options and (
            not isinstance(options["commit"], str)
            or not commit_evidence.COMMIT.fullmatch(options["commit"])
            or options.get("direction", "outgoing") != "outgoing"
        ):
            raise InvalidGraphRequest(
                "Commit evidence requires a full Git commit and outgoing assets"
            )
        if action == "path" and (
            not isinstance(options.get("target"), str) or not options["target"]
        ):
            raise InvalidGraphRequest("A target node is required")
        if action == "path" and options.keys() & contract.file_ids:
            from services.reference_graph.queries import require_object_endpoints

            require_object_endpoints(
                options["node"],
                options["target"],
                options.get("node_file_id"),
                options.get("target_file_id"),
            )
        if action == "diff" and not all(
            isinstance(options.get(key), str) and options[key] for key in ("before", "after")
        ):
            raise InvalidGraphRequest("Supply both snapshot IDs for comparison")
        if action in {"import_config", "export_config"} and options.get("kind") not in (
            "rule",
            "source",
            "policy",
        ):
            raise InvalidGraphRequest("Configuration kind must be rule, source or policy")
        missing = contract.missing(options)
        if missing:
            raise InvalidGraphRequest(
                "Missing required reference graph options: " + ", ".join(missing)
            )
        if contract.exactly_one and len(options.keys() & contract.exactly_one) != 1:
            raise InvalidGraphRequest("Supply exactly one target page: paths or inventoried GUIDs")
        entry, editor = await self.resolve(
            ctx,
            action,
            combined=action == "query" and options.get("consistency", "cached") == "cached",
        )
        if action in {"set_policy", "import_config"}:
            entry.combined_ignore_needed = False
        entry.active_requests += 1
        request = asyncio.current_task()
        entry.request_tasks.add(request)
        entry.requests_drained.clear()
        try:
            return await self._execute(entry, editor, action, options)
        finally:
            entry.active_requests -= 1
            entry.request_tasks.discard(request)
            entry.last_used = self._now()
            if not entry.active_requests:
                entry.requests_drained.set()
                if not entry.watching:
                    self._retire(entry)
                elif not entry.retired and entry.idle_check is None and not entry.watcher_running:
                    self._schedule_idle_check(entry)

    async def _execute(self, entry: Entry, editor: dict, action: str, options: dict) -> dict:
        undelivered = []
        try:
            result = await self._execute_owned(entry, editor, action, options, undelivered)
            try:
                await drained_thread(require_response, result)
            except GraphResponseTooLarge:
                # Watch details and node counts are known only after assembly.
                # Preserve the operation result and fail closed on checked reads.
                status = result.get("data", {}).get("graph_status", {})
                providers = status.get("providers", {})
                if status.get("consistency") == "checked_snapshot" or not any(
                    k.startswith("external:") for k in providers
                ):
                    raise
                status.update(
                    current=False,
                    providers={
                        "addressables": providers["addressables"],
                        "external_summary": {"details_omitted": True, "current": False},
                    },
                )
                await drained_thread(require_response, result)
            batch = automatic_preparation.get()
            if batch is not None and action == "begin_mutation":
                batch.extend(undelivered)
            return result
        except BaseException as failure:
            # A failed first delivery leaves no ID with which the client can
            # release its scratch. Continuations remain replayable. drained_thread
            # joins the actual producer before this marker, including cancellation.
            for discard, identity in undelivered:
                try:
                    await drained_thread(discard, identity)
                except Exception as cleanup_error:
                    # In particular, never translate cancellation into a
                    # retryable storage error at a native write boundary.
                    failure.add_note(f"Graph cleanup failed: {type(cleanup_error).__name__}")
            raise

    async def _execute_owned(
        self,
        entry: Entry,
        editor: dict,
        action: str,
        options: dict,
        undelivered: list,
    ) -> dict:
        workspace, store = entry.workspace, entry.workspace.store
        # These actions bypass resolve's normal collection gate.
        check_choice = action in {"status", "policy", "import_config"}
        if action == "import_config":
            from services.reference_graph.operations import import_action

            action, options = import_action(options)
        # An authenticated CAS replacement is also the repair path for an old
        # oversized policy. Do not read that policy before replacing it; normal
        # bounded admission checks resume below after the write has succeeded.
        replacing_policy = action == "set_policy"
        policy_choice_required = (
            check_choice and not replacing_policy and await drained_thread(workspace.policy_pending)
        )
        if policy_choice_required and action not in {"status", "policy"}:
            await drained_thread(workspace.require_restart_policy)

        consistency = options.get("consistency", "cached")
        if action in {"await_mutation", "mutation_diff"}:
            from services.reference_graph.mutation_service import wait_seconds

            if action == "await_mutation":
                wait_seconds(options)
            if not isinstance(options["id"], str) or not options["id"]:
                raise InvalidGraphRequest("A mutation receipt id is required")
            receipts = await drained_thread(
                workspace.mutations, defer_recovery=action == "mutation_diff"
            )
            await drained_thread(receipts.claim, options["id"])
        automatic = (
            action in {"begin_mutation", "add_mutation_targets"}
            and automatic_preparation.get() is not None
        )
        if automatic and not (await drained_thread(workspace.progress, bounded=True)).get(
            "completed_at"
        ):
            self.start(entry, wake=True)
            raise RevisionConflict("Initial reference collection has not finished")
        cached_query = action == "query" and consistency == "cached"

        def read_page(*, partial_static=False, withhold_edges=False):
            return store.query(
                options["node"],
                **{
                    key: value
                    for key, value in options.items()
                    if key not in {"node", "consistency"}
                },
                **({"partial_static": True} if partial_static else {}),
                **({"withhold_edges": True} if withhold_edges else {}),
            )

        def read_result_state(page_fence=None):
            status = store.status()
            progress = workspace.progress(bounded=True)
            providers = workspace.provider_status(bounded=True)
            current = workspace.ignore_current(editor, bounded=True)
            counts = workspace.counts()
            version_pending = workspace.state("analysis_version", bounded=True) != ANALYSIS_VERSION
            analysis_pending = version_pending or workspace.state(
                "analysis_dirty", False, bounded=True
            )
            return (
                status,
                progress,
                providers,
                current,
                counts,
                version_pending,
                analysis_pending,
                workspace.policy_pending() if action in {"status", "policy"} else False,
                page_fence,
            )

        def read_opening(policy_version, pending):
            fence = workspace.delivery_fence()
            if policy_version is not None and policy_version != fence[3]:
                return None
            # Ignore checks and the opening read can use different snapshots.
            # Only an explicitly partial cached query can open a closed gate.
            if bool(fence[2]) != (not pending):
                raise RevisionConflict("Graph admission changed; retry the query")
            exclusions = not pending and workspace.has_exclusions(bounded=True)
            progress = workspace.progress(bounded=True) if exclusions else None
            catalog_pending = exclusions and not _catalog_matches_editor(progress, editor)
            page = state = None
            if cached_query and not pending:
                page = read_page(withhold_edges=catalog_pending)
                if _is_unity_asset_page(page):
                    state = read_result_state(fence)
            return fence, exclusions, progress, catalog_pending, page, state

        def admission_snapshot():
            with store.read_snapshot():
                if cached_query:
                    workspace.require_restart_policy()
                current = workspace.ignore_current(editor, bounded=True)
                fallback, version, opening, known = False, None, None, None
                # A cached page can join this read if no native proof is needed between them.
                if editor.get("ignore_watchers") is False:
                    policy = workspace.policy(bounded=True)
                    fallback, version = policy["respect_gitignore"], policy.get("version", 0)
                    if cached_query and current and fallback:
                        known = workspace.ignore_status(bounded=True)
                        if entry.engine.matches_ignore_proof(editor, known):
                            opening = read_opening(version, False)
                elif cached_query and current:
                    opening = read_opening(None, False)
                return fallback, current, version, opening, known

        configuration_unchanged = False
        fallback = admission_current = False
        fallback_policy_version = opening = known_ignore = None
        renewal_fence = None
        if not replacing_policy:
            (
                fallback,
                admission_current,
                fallback_policy_version,
                opening,
                known_ignore,
            ) = await cancellable_thread(admission_snapshot)
            if not admission_current:
                if automatic and action == "begin_mutation":
                    renewal_fence = await drained_thread(
                        workspace.block_admission, provisional=True
                    )
                else:
                    await drained_thread(workspace.block_admission)
        external_changed = False
        local_query_page = False
        if action in {"declare", "remove_declaration", "set_source", "set_rule", "set_policy"}:
            if type(options.get("expected_version")) is not int or options["expected_version"] < 0:
                raise InvalidGraphRequest(
                    "Read current state and supply its nonnegative expected_version"
                )
        if "id" in options and (not isinstance(options["id"], str) or not options["id"]):
            raise InvalidGraphRequest("An explicit stable id is required")
        if consistency not in ("cached", "checked"):
            raise InvalidGraphRequest("consistency must be cached or checked")
        checked_providers = None
        if consistency == "checked":
            if options.get("cursor") or options.get("offset", 0):
                raise InvalidGraphRequest(
                    "Use checked consistency on the first page, then its revision-bound continuation"
                )
            if not await entry.engine.reconcile(force_external=True, wait=False):
                raise RevisionConflict(
                    "Reference collection is in progress or inputs are not synchronized; inspect status and retry"
                )
            editor = await entry.collect("status")
            checked_providers = await drained_thread(workspace.provider_status, bounded=True)
            if "external_summary" in checked_providers:
                raise InvalidGraphRequest(
                    "Checked consistency requires all external provider details. Use cached reads and export_config to inspect or reduce the active sources."
                )
        protected = (
            action
            in {
                "query",
                "diagnostics",
                "explain",
                "impact",
                "path",
                "snapshot",
                "diff",
                "mutation_diff",
                "begin_mutation",
                "add_mutation_targets",
                "await_mutation",
            }
            or action.startswith("runtime_")
            and action not in {"runtime_release", "runtime_sessions", "runtime_status"}
        )

        # A blocked admission or checked reconciliation can change the initial read.
        if not replacing_policy and (not admission_current or consistency == "checked"):
            (
                fallback,
                admission_current,
                fallback_policy_version,
                opening,
                known_ignore,
            ) = await drained_thread(admission_snapshot)

        async def verify_ignore(status):
            if known_ignore is None:
                return await entry.engine.validate_ignore(status)
            return await entry.engine.validate_ignore_snapshot(
                status, known_ignore, fallback_policy_version
            )

        ignore_verified = consistency == "checked" or opening is not None and fallback
        if protected and fallback and admission_current and not ignore_verified:
            ignore_verified = await verify_ignore(editor)
        if cached_query:
            # This is only a transport hint; admission and proof are checked again.
            entry.combined_ignore_needed = bool(fallback and admission_current and ignore_verified)
        if automatic and action == "begin_mutation" and not admission_current:
            if await entry.engine.renew_ignore_snapshot(
                editor, automatic_admission_seconds.get(), renewal_fence
            ):
                editor = await entry.collect("status")
                (
                    fallback,
                    admission_current,
                    fallback_policy_version,
                    opening,
                    known_ignore,
                ) = await drained_thread(admission_snapshot)
                ignore_verified = admission_current and (
                    not fallback or await verify_ignore(editor)
                )
        admission_pending = False
        if protected and (not admission_current or fallback and not ignore_verified):
            if automatic:
                self.start(entry, wake=True)
                raise RevisionConflict("Reference collection is catching up")
            if cached_query:
                # A cached page never runs the full collection under its
                # Editor operation. The worker will reopen admission first.
                admission_pending = True
                known_ignore = None
            else:
                if not await entry.engine.reconcile(wait=False):
                    raise RevisionConflict(
                        "Reference collection is in progress or current ignore rules are not synchronized; retry"
                    )
                editor = await entry.collect("status")
                if not await drained_thread(workspace.ignore_current, editor, bounded=True):
                    raise RevisionConflict(
                        "Current ignore rules are unavailable; graph admission is incomplete"
                    )
                ignore_verified = True

        def require_same_ignore_snapshot():
            # Equal rules can rotate the native token without advancing the graph revision.
            if known_ignore is not None and _json(workspace.ignore_status(bounded=True)) != _json(
                known_ignore
            ):
                raise RevisionConflict("Ignore snapshot changed during the query; retry collection")

        def opening_snapshot():
            with store.read_snapshot():
                require_same_ignore_snapshot()
                return read_opening(fallback_policy_version, admission_pending)

        admission_fence = catalog_progress = prepared_page = page_state = None
        exclusions_apply = catalog_pending = False
        if protected:
            if opening is None:
                opening = await cancellable_thread(opening_snapshot)
            if opening is None:
                async with self.lock:
                    self.start(entry, wake=True)
                raise RevisionConflict(
                    "Collection policy changed during admission; retry the request"
                )
            (
                admission_fence,
                exclusions_apply,
                catalog_progress,
                catalog_pending,
                prepared_page,
                page_state,
            ) = opening
            if catalog_pending and not cached_query:
                async with self.lock:
                    self.start(entry, wake=True)
                raise RevisionConflict("Reference inventory is catching up; retry collection")
        partial_static = admission_pending and _partial_proof_current(
            entry, editor, admission_fence
        )
        if (
            partial_static
            and fallback
            and not ignore_verified
            and not await entry.engine.validate_ignore(editor)
        ):
            raise RevisionConflict("Ignore rules changed before partial delivery; retry collection")
        if action in {"overview", "export_config", "cleanup", "retry"}:
            from services.reference_graph import operations

            if action == "overview":
                data = await drained_thread(operations.overview, entry)
            elif action == "export_config":
                data = await drained_thread(operations.export_config, workspace, **options)
            elif action == "retry":
                await drained_thread(operations.retry, workspace)
                data = {"scheduled": True}
            else:
                data = await drained_thread(operations.cleanup, workspace, **options)
                data["memory_caches_cleared"] = False
                if not entry.engine._gate.locked():
                    async with entry.engine._gate:
                        await drained_thread(entry.engine.clear_caches)
                        data["memory_caches_cleared"] = True
        elif action.startswith("runtime_"):
            from services.reference_graph.runtime_service import execute as execute_runtime

            data = await execute_runtime(self, entry, action, options, expected=admission_fence)
            data["historical"] = True
        elif action in {
            "begin_mutation",
            "add_mutation_targets",
            "finish_mutation",
            "await_mutation",
            "mutation_diff",
            "list_mutations",
            "release_mutation",
        }:
            from services.reference_graph.mutation_service import execute as execute_mutation

            # Even an empty incident capture depends on participating source
            # grants. Recheck before capture and again before delivery.
            sources = await drained_thread(store.sources, bounded=True)
            source_fence = {
                source["provider"]: source["version"]
                for source in sources
                if source["enabled"] and source["provider"].startswith("external:")
            }
            await drained_thread(self._validate_receipt_sources, workspace, source_fence)
            data = await execute_mutation(
                self, entry, editor, action, options, undelivered=undelivered, automatic=automatic
            )
            await drained_thread(self._validate_receipt_sources, workspace, source_fence)
            editor = await entry.collect("status")
            if action == "mutation_diff":
                external_changed = await self._validate_exploration_page(workspace, data)
        elif action == "query":
            if prepared_page is not None:
                data, local_query_page = prepared_page, page_state is not None
            else:
                data = await cancellable_thread(
                    read_page,
                    partial_static=partial_static,
                    withhold_edges=catalog_pending or admission_pending and not partial_static,
                )
                local_query_page = cached_query and _is_unity_asset_page(data)
            if not local_query_page:
                external_changed = await drained_thread(self._validate_external, workspace, data)
        elif action == "diagnostics":
            data = await drained_thread(
                workspace.diagnostics,
                options["node"],
                **{
                    key: value
                    for key, value in options.items()
                    if key not in {"node", "consistency", "commit"}
                },
            )
            external_changed = await drained_thread(
                self._validate_external, workspace, data, options["node"]
            )
        elif action in {
            "explain",
            "impact",
            "path",
            "snapshot",
            "diff",
            "release_query",
            "snapshots",
            "delete_snapshot",
        }:
            queries = await drained_thread(workspace.queries)
            arguments = {
                key: value for key, value in options.items() if key not in {"consistency", "commit"}
            }
            if action == "impact" and "commit" in options:
                arguments["direction"] = "outgoing"
                arguments["commit"] = options["commit"]
            if action == "explain":
                data = await drained_thread(queries.explain, options["id"])
            elif action == "release_query":
                data = {"released": await drained_thread(queries.release, options["id"])}
            elif action == "delete_snapshot":
                data = {"deleted": await drained_thread(queries.delete_snapshot, options["id"])}
            else:

                def produce_page():
                    result = getattr(queries, action)(**arguments)
                    if (
                        action in {"impact", "path", "snapshot"}
                        and not options.get("cursor")
                        and "query_id" in result
                    ):
                        undelivered.append((queries.abandon, result["query_id"]))
                    return result

                data = await cancellable_thread(produce_page)
            if action in {"explain", "impact", "path", "snapshot", "diff"}:
                external_changed = await self._validate_exploration_page(workspace, data)
        elif action == "declarations" and options:
            data = await drained_thread(store.declaration_page, **options)
        elif action == "declarations":
            data = {
                "declarations": await drained_thread(
                    store.declarations, include_deleted=True, bounded=True
                )
            }
        elif action == "declare":
            try:
                edge = Edge(**options.get("edge", {}))
            except (TypeError, ValueError) as error:
                raise InvalidGraphRequest(str(error)) from error
            data = {
                "version": await drained_thread(
                    store.put_declaration,
                    options["id"],
                    options.get("owner"),
                    edge,
                    expected_version=options["expected_version"],
                )
            }
        elif action == "remove_declaration":
            data = {
                "version": await drained_thread(
                    store.remove_declaration,
                    options["id"],
                    expected_version=options["expected_version"],
                )
            }
        elif action == "sources":
            data = {"sources": await drained_thread(store.sources, bounded=True)}
        elif action == "set_source":
            if re.fullmatch(r"[A-Za-z0-9_-]+", options["id"]) is None:
                raise InvalidGraphRequest(
                    "Source id accepts letters, digits, underscore and hyphen"
                )
            enabled = options.get("enabled", True)
            if type(enabled) is not bool:
                raise InvalidGraphRequest("enabled must be boolean")
            from services.reference_graph.configuration import require_fields

            configuration = require_fields("source", options.get("config", {}))
            if enabled:
                await drained_thread(self._grant, store.scope, configuration)
            data = {
                "version": await drained_thread(
                    workspace.set_source,
                    "external:" + options["id"],
                    configuration,
                    expected_version=options["expected_version"],
                    enabled=enabled,
                )
            }
            configuration_unchanged = data["version"] == options["expected_version"]
            if not configuration_unchanged:
                await drained_thread(
                    entry.engine.external_changes.close, "external:" + options["id"]
                )
        elif action == "rules":
            data = await drained_thread(store.rules_state, bounded=True)
        elif action == "set_rule":
            rule = options.get("config", {})
            if rule != {"enabled": False}:
                try:
                    validate_rule(rule)
                except ValueError as error:
                    raise InvalidGraphRequest(str(error)) from error
            version, analysis_changed = await drained_thread(
                store._put_rule, options["id"], rule, expected_version=options["expected_version"]
            )
            data = {"version": version}
            configuration_unchanged = not analysis_changed
        elif action == "policy":
            data = await drained_thread(workspace.policy, bounded=True)
        elif action == "set_policy":
            version, policy_changed = await cancellable_thread(
                workspace._set_policy,
                options.get("config", {}),
                expected_version=options["expected_version"],
            )
            data = {"version": version}
            configuration_unchanged = not policy_changed
            if policy_changed:
                await drained_thread(entry.engine.external_changes.close)
        elif action == "rebuild":
            await cancellable_thread(workspace.rebuild)
            data = {"scheduled": True}
        elif action == "watch":
            if type(options.get("enabled")) is not bool:
                raise InvalidGraphRequest("enabled must be boolean")
            data = {"watching": options["enabled"]}
        else:
            data = {}
        if action == "sync" and type(options.get("force", False)) is not bool:
            raise InvalidGraphRequest("force must be boolean")
        await entry.check()

        def result_snapshot():
            with store.read_snapshot():
                return read_result_state(workspace.delivery_fence() if local_query_page else None)

        (
            status,
            progress,
            providers,
            admission_current,
            counts,
            analysis_version_pending,
            analysis_pending,
            result_needs_policy,
            page_fence,
        ) = page_state if page_state is not None else await drained_thread(result_snapshot)
        policy_choice_required = policy_choice_required or result_needs_policy
        ignore_changed = not admission_current
        matches_editor = admission_current and _native_matches_progress(progress, editor)
        native_current = _native_current(
            matches_editor,
            not fallback or ignore_verified,
            status,
            counts,
            analysis_pending,
            providers,
        )
        if local_query_page:
            if data["revision"] != status["revision"]:
                raise RevisionConflict("Graph changed before delivery; restart the page")
        if checked_providers is not None:
            if not protected:
                await drained_thread(
                    self._validate_checked_sources, workspace, checked_providers, data["revision"]
                )
            providers = await drained_thread(workspace.provider_status, bounded=True)
        external_providers = {
            key: value for key, value in providers.items() if key.startswith("external:")
        }
        if checked_providers is not None and providers != checked_providers:
            raise RevisionConflict(
                "Provider verification changed before delivery; retry the checked query"
            )
        for name, provider in external_providers.items():
            provider["current"] = (
                consistency == "checked"
                and provider["state"] == "verified_at_scan"
                and not external_changed
            )
            provider["watch"] = {
                **provider.get(
                    "watch", {"full_scans": 0, "delta_scans": 0, "fallback_full_scans": 0}
                ),
                **entry.engine.external_changes.status(name),
            }
        current = (
            not data.get("historical", False)
            and not any(edge["provider"].startswith("runtime:") for edge in data.get("edges", []))
            and native_current
            and "external_summary" not in providers
            and all(provider["current"] for provider in external_providers.values())
        )
        if catalog_pending:
            matches_editor = native_current = current = False
        await entry.check()
        async with self.lock:
            if self.closed:
                raise RuntimeError("Reference graph service is stopping")
            if self.entries.get(store.scope.key) is not entry:
                raise RevisionConflict(
                    "Reference graph request ownership changed; retry the request"
                )
            if action == "watch" and not options["enabled"]:
                entry.watching = False
            elif not policy_choice_required and (
                not configuration_unchanged or external_changed or ignore_changed
            ):
                if (
                    action == "query"
                    and consistency == "cached"
                    and options.get("direction", "outgoing") == "outgoing"
                    and not options.get("cursor")
                    and entry.engine.supports_asset_guard(editor)
                    and (not matches_editor or counts["dirty_assets"])
                ):
                    entry.engine.request_asset(options["node"])
                self.start(
                    entry,
                    full_external=action == "sync" or external_changed,
                    force=options.get("force", False),
                    wake=catalog_pending
                    or analysis_pending
                    or bool(counts["dirty_assets"])
                    or external_changed
                    or ignore_changed
                    or (
                        not action.startswith("runtime_")
                        and action
                        not in {
                            "status",
                            "overview",
                            "export_config",
                            "cleanup",
                            "query",
                            "diagnostics",
                            "explain",
                            "impact",
                            "path",
                            "snapshot",
                            "diff",
                            "release_query",
                            "snapshots",
                            "delete_snapshot",
                            "begin_mutation",
                            "add_mutation_targets",
                            "await_mutation",
                            "mutation_diff",
                            "list_mutations",
                            "release_mutation",
                            "declarations",
                            "sources",
                            "rules",
                            "policy",
                        }
                    ),
                )
        if action == "watch" and not options["enabled"]:
            await self._stop(entry)
            await entry.check()
        if external_changed:
            current = False
            status["queue_idle"] = False
        runtime_policy = data.pop("_runtime_policy", None)
        if runtime_policy is not None and runtime_policy != await drained_thread(
            workspace.policy, bounded=True
        ):
            raise RevisionConflict(
                "Runtime collection policy changed before delivery; restart the page"
            )
        receipt_metadata = action in {"begin_mutation", "add_mutation_targets", "await_mutation"}
        if protected:
            if "commit" in options:
                data["commit_evidence"] = await commit_evidence.capture(
                    entry, data, options["commit"], editor
                )
            produced_fence = (
                page_fence
                if page_fence is not None
                else await drained_thread(workspace.delivery_fence)
            )
            if admission_fence[1:] != produced_fence[1:] or (
                "revision" in data and data["revision"] != produced_fence[0]
            ):
                raise RevisionConflict(
                    "Graph admission changed while producing the result; restart the request"
                )
            latest = None
            combined_final = False
            if not admission_pending or partial_static:
                combined_final = (
                    action == "query"
                    and consistency == "cached"
                    and fallback
                    and type(editor.get("ignore_current_validation")) is int
                    and editor.get("ignore_current_validation") == 1
                )
                if combined_final:
                    try:
                        latest = await entry.collect("status", validate_ignore_current=True)
                    except ReferenceCollectionError:
                        # The selected Editor may have been replaced by an older one.
                        combined_final = False
                    else:
                        if "ignore_current_verified" not in latest:
                            # Some older collectors ignore unknown request fields.
                            combined_final = False
                            latest = None
                if fallback and not await verify_ignore(latest):
                    raise RevisionConflict("Ignore rules changed before delivery; retry collection")
                if not combined_final:
                    latest = await entry.collect("status")
                    if fallback:
                        text(latest.get("epoch"), "epoch")
                        integer(latest.get("revision"), "revision")
                        integer(latest.get("ignore_revision"), "ignore_revision")
            # The Editor status request can outlive a filesystem change.
            # Keep the existing second pass, but perform it after that wait
            # and before taking the final SQLite fence.
            changed_at_delivery = False
            if action in {"query", "diagnostics"} and not local_query_page:
                changed_at_delivery = await drained_thread(
                    self._validate_external, workspace, data, options.get("node")
                )
            elif action in {"explain", "impact", "path", "snapshot", "diff", "mutation_diff"}:
                changed_at_delivery = await self._validate_exploration_page(workspace, data)
            if checked_providers is not None:
                await drained_thread(
                    self._validate_checked_sources, workspace, checked_providers, data["revision"]
                )
            if changed_at_delivery and not external_changed:
                self.start(entry, full_external=True, wake=True)
                current = False
                external_changed = True
                status["queue_idle"] = False
                for provider in external_providers.values():
                    provider["current"] = False
            if partial_static:
                if not _partial_proof_current(entry, latest, produced_fence):
                    raise RevisionConflict("Partial graph proof changed; retry the query")
                final_fence = await drained_thread(workspace.delivery_fence)
            elif not admission_pending:
                if (
                    exclusions_apply
                    and not catalog_pending
                    and not _catalog_matches_editor(catalog_progress, latest)
                ):
                    raise RevisionConflict(
                        "Reference inventory changed before delivery; retry collection"
                    )
                matches_editor = matches_editor and _native_matches_progress(progress, latest)
                native_current = native_current and matches_editor
                current = current and native_current

                def final_snapshot():
                    with store.read_snapshot():
                        if receipt_metadata:
                            self._validate_receipt_sources(workspace, source_fence)
                        require_same_ignore_snapshot()
                        return (
                            workspace.ignore_current(latest, bounded=True),
                            workspace.delivery_fence(),
                        )

                final_current, final_fence = await drained_thread(final_snapshot)
                if not final_current:
                    await drained_thread(workspace.block_admission)
                    raise RevisionConflict("Ignore rules changed before delivery; retry collection")
            else:
                final_fence = await drained_thread(workspace.delivery_fence)
            # Receipt metadata is bound to its saved snapshots, not the live
            # edge set. Policy, ignore and source grants must still match.
            if final_fence[1:] != produced_fence[1:] or (
                not receipt_metadata and final_fence[0] != produced_fence[0]
            ):
                raise RevisionConflict(
                    "Graph admission changed before delivery; restart the request"
                )
        # Internal authorization inputs are never part of tool output.
        for key in ("_search_evidence", "_search_proof", "_history_access", "_history_nodes"):
            data.pop(key, None)
        if action == "status":
            data["storage"] = await drained_thread(store._budget.usage)
        graph_status = {
            **status,
            **counts,
            "watching": entry.watcher_running,
            "current": bool(current),
            "native_current": bool(native_current),
            "providers": providers,
            "consistency": "checked_snapshot" if consistency == "checked" else "cached",
            "external_inputs_changed": external_changed,
            "analysis_version_pending": analysis_version_pending,
            "analysis_pending": bool(analysis_pending),
            "coverage": "partial_static",
            "progress": progress,
            # A foreground checked query or another worker can finish after this
            # watcher's last failure. Report the error only while work is outstanding.
            "worker_error": None
            if matches_editor and status["queue_idle"] and not counts["dirty_assets"]
            else entry.error,
        }
        if admission_pending:
            graph_status["admission_pending"] = True
            if partial_static:
                graph_status["partial_static"] = True
        if catalog_pending:
            graph_status["catalog_pending"] = True
        if action in {
            "status",
            "overview",
            "query",
            "diagnostics",
            "explain",
            "impact",
            "path",
        } and not data.get("historical"):
            hint = (
                "Collection is in progress. Only verified Unity dependencies are shown; more references may appear."
                if partial_static
                else "Reference inventory is catching up. No references can be returned yet; retry after collection progresses."
                if catalog_pending
                else "Collection policy is being synchronized. No references can be returned yet; retry after collection progresses."
                if admission_pending
                else _collection_hint(graph_status, matches_editor)
            )
            if hint:
                graph_status["hint"] = hint
        if policy_choice_required:
            graph_status.update(
                current=False,
                native_current=False,
                policy_choice_required=True,
                hint=workspace.RESTART_POLICY_HINT,
            )
        return {
            "success": True,
            "data": {**data, "scope": store.scope.key, "graph_status": graph_status},
        }

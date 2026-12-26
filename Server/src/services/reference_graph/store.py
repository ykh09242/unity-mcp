"""Revision-checked SQLite evidence, scoped by authenticated owner and Editor.

Callers supply a trusted server state directory and resolved identity, never an
arbitrary client database path. Each operation owns/closes its connection; SQLite
serializes writers across processes. Rebuild preserves authored declarations.
"""

from __future__ import annotations

import base64
from collections.abc import Callable, Iterable, Iterator
from contextlib import contextmanager, nullcontext
from contextvars import ContextVar
from dataclasses import asdict, dataclass, replace
import hashlib
import json
import os
import re
from pathlib import Path
import sqlite3
import stat
import time
import threading
from copy import deepcopy

from services.reference_graph import response_budget, summary_clocks
from services.reference_graph.configuration import (
    InvalidGraphRequest,
    invalid_fields_sql,
    require_fields,
)
from services.reference_graph.response_budget import GraphResponseTooLarge, PageBudget, bounded_rows


_graph_edit_fence: ContextVar[Callable[[], None] | None] = ContextVar(
    "reference_graph_edit_fence", default=None
)
_graph_work_check: ContextVar[Callable[[], None] | None] = ContextVar(
    "reference_graph_work_check", default=None
)


_worker_writer = ContextVar("graph_worker_writer", default=None)


class WorkerWriter:
    """One idle connection per reconciliation, borrowed exclusively across drained threads."""

    def __init__(self, store):
        self.store = store
        self._lock = threading.Lock()
        self._idle = None
        self._closed = False

    def __enter__(self):
        self._token = _worker_writer.set(self)
        return self

    def __exit__(self, *exc):
        _worker_writer.reset(self._token)

    def take(self, identity):
        with self._lock:
            idle, self._idle = self._idle, None
        if idle:
            prior, connection = idle
            if prior == identity:
                return connection
            connection.close()
        return None

    def put(self, identity, connection):
        with self._lock:
            if self._closed or self._idle is not None:
                return False
            self._idle = identity, connection
            return True

    def close(self):
        with self._lock:
            self._closed = True
            idle, self._idle = self._idle, None
        if idle:
            idle[1].close()


def check_graph_work() -> None:
    """Check the current worker's cancellation guard outside SQLite execution."""
    if (check := _graph_work_check.get()) is not None:
        check()


@contextmanager
def guard_graph_work(check: Callable[[], None]):
    """Cooperatively interrupt SQL owned by this context, including borrowed reads."""
    check()
    token = _graph_work_check.set(check)
    try:
        yield
    except sqlite3.OperationalError as error:
        if getattr(error, "sqlite_errorcode", 0) == sqlite3.SQLITE_INTERRUPT:
            check()
        raise
    finally:
        _graph_work_check.reset(token)


def canonical_asset(node):
    """Only Unity asset GUIDs are case insensitive. Opaque nodes retain spelling."""
    return (
        node.lower()
        if isinstance(node, str) and re.fullmatch(r"asset:[a-fA-F0-9]{32}", node)
        else node
    )


def visible_node(alias: str) -> str:
    """Retired runtime metadata is private even while its rows await cleanup."""
    return (
        f"({alias}.kind<>'runtime_observation' OR EXISTS "
        "(SELECT 1 FROM observations live JOIN sources s USING(provider) "
        f"WHERE live.owner={alias}.id AND s.enabled=1))"
    )


# Generated hashes and declared: IDs sort before this reserved range. Seek it
# out of ordinary asset graph pages even when a scene contains many local PPtrs.
LOCAL_REFERENCE_PREFIX = "~local:"


def edge_identity(owner: str, provider: str, kind: str, payload: str) -> str:
    digest = _hash((owner, provider, payload))
    if provider == "code" and kind == "serialized_local_reference":
        return LOCAL_REFERENCE_PREFIX + digest
    return digest


def edge_candidates(
    connection,
    condition: str,
    parameters: tuple,
    limit: int,
    *,
    admission=None,
    include_local_references: bool = False,
):
    """Limit indexed candidates before filtering, retaining rejected anchors for progress."""
    admission = admission or "(SELECT ready FROM graph_admission WHERE id=1)=1"
    if not include_local_references:
        condition = f"({condition}) AND id<?"
        parameters = (*parameters, LOCAL_REFERENCE_PREFIX)
    evidence = ",".join(
        f"CASE WHEN admitted THEN {name} END AS {name}"
        for name in (
            "owner",
            "provider",
            "target",
            "kind",
            "payload",
            "state",
            "present",
            "target_path",
            "source_path",
            "provenance",
        )
    )
    return bounded_rows(
        connection,
        # Each left join has a unique key, so the limit still counts candidates
        # while SQLite can stream the joins in the edge index's order.
        "WITH candidates AS (SELECT rowid AS cursor_row,* FROM edges WHERE "
        + condition
        + "), selected AS (SELECT e.*,o.state,n.present,n.path AS target_path,"
        "src.path AS source_path,c.published AS provenance,"
        f"COALESCE((s.enabled=1 AND {admission} AND xo.id IS NULL AND xt.id IS NULL),0) AS admitted "
        "FROM candidates e LEFT JOIN sources s ON s.provider=e.provider "
        "LEFT JOIN graph_excluded_nodes xo ON xo.id=e.owner "
        "LEFT JOIN graph_excluded_nodes xt ON xt.id=e.target "
        "LEFT JOIN observations o ON o.owner=e.owner AND o.provider=e.provider "
        "LEFT JOIN evidence_context c ON c.owner=e.owner AND c.provider=e.provider "
        f"LEFT JOIN nodes n ON n.id=e.target AND {visible_node('n')} "
        f"LEFT JOIN nodes src ON src.id=e.owner AND {visible_node('src')} "
        # Keep admission evaluated once per row without materializing the batch.
        "ORDER BY e.id LIMIT ? OFFSET 0) "
        f"SELECT cursor_row,id,admitted,{evidence} FROM selected",
        (*parameters, limit),
    )


@contextmanager
def guard_graph_edit(check_now: Callable[[], None]):
    check_now()
    token = _graph_edit_fence.set(check_now)
    try:
        yield
    finally:
        _graph_edit_fence.reset(token)


class RevisionConflict(ValueError):
    """Read the current version before retrying a mutation or page."""


def _json(value: object) -> str:
    return json.dumps(
        value, ensure_ascii=False, sort_keys=True, separators=(",", ":"), allow_nan=False
    )


def _hash(value: object) -> str:
    return hashlib.sha256(_json(value).encode("utf-8")).hexdigest()


def _effective_source_config(config: dict) -> str:
    """Compare authored configurations with the JSON/CSV adapter's documented defaults."""
    effective = {
        "exclude": [],
        "mappings": [],
        "git_revision": False,
        "adapter": {"name": "json-csv", "version": 1},
        **config,
    }
    if isinstance(effective["mappings"], list):
        effective["mappings"] = [
            {"mode": "single", "prefix": "", "suffix": "", **mapping}
            if isinstance(mapping, dict)
            else mapping
            for mapping in effective["mappings"]
        ]
    return _json(effective)


@dataclass(frozen=True, slots=True)
class GraphScope:
    user_id: str
    instance_id: str
    project_id: str

    def __post_init__(self) -> None:
        if any(not isinstance(value, str) or not value.strip() for value in asdict(self).values()):
            raise ValueError("Graph identity requires user, instance and project")

    @property
    def key(self) -> str:
        return _hash(asdict(self))


@dataclass(frozen=True, slots=True)
class Observation:
    owner: str
    provider: str
    fingerprint: str
    path: str = ""
    kind: str = "asset"
    force: bool = False
    source_version: int | None = None
    rules_revision: int = 0
    provenance: dict | None = None


@dataclass(frozen=True, slots=True)
class Edge:
    target: str
    kind: str
    key: str = ""
    line: int = 0
    confidence: str = "observed"
    evidence: str = ""
    source_pointer: str = ""
    target_file_id: str = ""
    subobject: str = ""
    subobject_guid: str = ""
    target_type: str = ""

    def __post_init__(self) -> None:
        if not all(
            isinstance(v, str)
            for v in (
                self.target,
                self.kind,
                self.key,
                self.confidence,
                self.evidence,
                self.source_pointer,
                self.target_file_id,
                self.subobject,
                self.subobject_guid,
                self.target_type,
            )
        ):
            raise InvalidGraphRequest("Edge text fields must be strings")
        if not self.target or not self.kind or type(self.line) is not int or self.line < 0:
            raise InvalidGraphRequest("Edges require target, kind and nonnegative source line")


def check_owned_path(path: Path) -> Path:
    """Reject linked/reparse ancestors before touching server-owned state."""
    path = path.absolute()
    for part in (*reversed(path.parents), path):
        try:
            info = part.lstat()
        except FileNotFoundError:
            continue
        if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & getattr(
            stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0
        ):
            raise ValueError("Reference graph state cannot use a linked path")
    return path


class GraphStore:
    APPLICATION_ID = 0x554D5247
    SCHEMA_VERSION = 3

    @classmethod
    def open(cls, root: Path, scope: GraphScope) -> GraphStore:
        return cls(Path(root) / (scope.key + ".sqlite"), scope)

    def __init__(self, path: Path, scope: GraphScope, *, read_only: bool = False):
        from services.reference_graph.storage_budget import (
            StorageBudget,
            claim_directory,
            file_lock,
        )

        if not isinstance(scope, GraphScope):
            raise ValueError("A resolved graph identity is required")
        self.scope = scope
        self._budget: StorageBudget | None = None
        self._summaries = {}
        self._summary_lock = threading.Lock()
        self._read_local = threading.local()
        self.path = check_owned_path(Path(path))
        self.read_only = read_only
        if read_only:
            return
        self.path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
        check_owned_path(self.path)
        self._directory_owner = claim_directory(self.path.parent, self)
        # An empty/missing main and its sidecar probe must share creation ownership:
        # another opener can otherwise create a live WAL between those reads.
        # Existing stores keep their lock-free preflight. Release creation
        # ownership before _initialize acquires the same per-scope writer lock.
        ownership = (
            nullcontext()
            if self.path.exists() and self.path.stat().st_size
            else file_lock(Path(str(self.path) + ".lock"))
        )
        with ownership:
            existing_bytes = 0
            if self.path.exists() and self.path.stat().st_size:
                with self._connect() as connection:
                    self._validate_identity(connection)
                    # A recovered WAL can hold logical pages beyond the main file.
                    existing_bytes = (
                        connection.execute("PRAGMA page_count").fetchone()[0]
                        * connection.execute("PRAGMA page_size").fetchone()[0]
                    )
            elif any(
                Path(str(self.path) + suffix).exists() for suffix in ("-wal", "-shm", "-journal")
            ):
                raise ValueError(
                    "Preserve orphaned reference graph sidecars before opening this scope"
                )
            self._budget = StorageBudget(self.path, scope.user_id, existing_bytes=existing_bytes)
            if not self.path.exists():
                try:
                    descriptor = os.open(self.path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
                except FileExistsError:
                    pass
                else:
                    os.close(descriptor)
        self._initialize()
        self._ensure_store_indexes()

    def _ensure_store_indexes(self):
        self._lookup_indexes(
            {
                "rules_enabled": "rules(id) WHERE COALESCE(json_extract(payload,'$.enabled'),1)",
                "external_edges_provider": "edges(provider) WHERE provider GLOB 'external:*'",
                "observations_provider": "observations(provider,owner)",
            }
        )

    # Remember measured index space across opens, never across processes. A changed
    # schema, capacity or graph revision gets a fresh attempt immediately.
    _index_retries = {}
    _index_lock = threading.Lock()

    def _lookup_indexes(self, definitions):
        """Retry optional migrations on writable opens without gating saved evidence."""
        from services.reference_graph.storage_budget import StorageBudgetError

        with self._connect() as db:
            existing = {
                r[0] for r in db.execute("SELECT name FROM sqlite_master WHERE type='index'")
            }
            if definitions.keys() <= existing:
                return
            # Backfills can need much more space than the ordinary schema reserve.
            if "observations_provider" in definitions:
                for table, current in (("graph_workspace", 12), ("graph_runtime_schema", 4)):
                    if db.execute("SELECT 1 FROM sqlite_master WHERE name=?", (table,)).fetchone():
                        version = db.execute(f"SELECT version FROM {table}").fetchone()
                        if version is not None and version[0] < current:
                            return

        def room(db):
            return (
                db.execute("PRAGMA max_page_count").fetchone()[0]
                - db.execute("PRAGMA page_count").fetchone()[0]
                + db.execute("PRAGMA freelist_count").fetchone()[0]
            )

        key = None
        try:
            with self._connect(write=True, preallocate=False) as db:
                missing = tuple(sorted(definitions.keys() - existing))
                available = room(db)
                if available < 64 + len(missing):
                    return
                key = (
                    self.path,
                    missing,
                    available,
                    db.execute("PRAGMA schema_version").fetchone()[0],
                    db.execute("SELECT revision FROM graph_meta").fetchone()[0],
                )
                with self._index_lock:
                    if key in self._index_retries:
                        return
                for name, spec in definitions.items():
                    db.execute(f"CREATE INDEX IF NOT EXISTS {name} ON {spec}")
                # Preserve headroom for mandatory schema additions, including
                # snapshot tables on a previously query-free store.
                if room(db) < 64:
                    raise StorageBudgetError("Insufficient room for optional lookup indexes")
                key = None  # A subsequent commit failure need not indicate inadequate room.
        except StorageBudgetError:
            if key is not None:
                with self._index_lock:
                    if len(self._index_retries) >= 128:
                        self._index_retries.pop(next(iter(self._index_retries)))
                    self._index_retries[key] = None
            # An older store at capacity can still serve reads using the old plans.
            return

    def _validate_identity(self, connection: sqlite3.Connection) -> bool:
        application = connection.execute("PRAGMA application_id").fetchone()[0]
        tables = {
            row[0]
            for row in connection.execute("SELECT name FROM sqlite_master WHERE type='table'")
        }
        if application != self.APPLICATION_ID:
            if application or tables:
                raise ValueError("This database is not owned by the reference graph")
            return False
        version = connection.execute("PRAGMA user_version").fetchone()[0]
        if version not in (1, 2, self.SCHEMA_VERSION):
            raise ValueError("Unsupported reference graph schema; preserve the database")
        if connection.execute("SELECT scope FROM graph_meta").fetchone()[0] != self.scope.key:
            raise ValueError("Reference graph identity does not match")
        return (
            version == self.SCHEMA_VERSION and {"evidence_context", "graph_cursor_state"} <= tables
        )

    @contextmanager
    def _connect(
        self,
        *,
        write: bool = False,
        public_edit: bool = False,
        preallocate: bool = True,
        _identity: list[tuple[int, int]] | None = None,
    ) -> Iterator[sqlite3.Connection]:
        if write and self.read_only:
            raise RuntimeError("Cannot write through a graph observation")
        snapshot = getattr(self._read_local, "snapshot", None)
        if snapshot is not None:
            if write:
                raise RuntimeError("Cannot write inside a graph read snapshot")
            connection, identity = snapshot
            if _identity is not None:
                _identity.extend(identity)
            yield connection
            return
        writer_session = _worker_writer.get() if write and not public_edit else None
        if writer_session is not None and writer_session.store is not self:
            writer_session = None
        main_identity = None
        for suffix in ("", "-wal", "-shm", "-journal"):
            candidate = check_owned_path(Path(str(self.path) + suffix))
            try:
                info = candidate.lstat()
            except FileNotFoundError:
                # SQLite can remove its sidecars when the last other handle closes.
                continue
            if not stat.S_ISREG(info.st_mode) or info.st_nlink > 1:
                raise ValueError("Reference graph files must be owned regular files")
            if not suffix and info.st_ino:
                main_identity = info.st_dev, info.st_ino
            if not suffix and _identity is not None:
                # Summary reads validate this ownership-check identity again
                # after establishing their SQL snapshot.
                _identity.append((info.st_dev, info.st_ino))
        # ATTACH uses a mode=ro URI for a verified prior Editor's static facts.
        database = self.path.as_uri() + "?mode=ro" if self.read_only else self.path
        if main_identity is None:
            writer_session = None
        connection = writer_session.take(main_identity) if writer_session else None
        if connection is None:
            connection = sqlite3.connect(
                database, timeout=30, uri=True, check_same_thread=writer_session is None
            )
        connection.row_factory = sqlite3.Row
        reusable = False
        try:
            connection.execute("PRAGMA synchronous=FULL")
            connection.execute("PRAGMA cache_size=-8192")
            budget = self._budget
            if write and budget is None:
                raise RuntimeError("Graph writes require completed storage admission")
            writer = budget.writer(connection, preallocate=preallocate) if write else nullcontext()
            with writer as meter:
                work_error = []

                def progress():
                    # Keep the storage sampler installed semantically: SQLite
                    # permits only one handler, so compose both owners here.
                    if meter is not None and meter.sample():
                        return 1
                    check = _graph_work_check.get()
                    if check is not None:
                        try:
                            check()
                        except BaseException as error:
                            work_error.append(error)
                            return 1
                    return 0

                # Dynamic lookup also handles guards inside a borrowed snapshot;
                # nested guards restore their ContextVar instead of SQLite state.
                from services.reference_graph.storage_budget import PROGRESS_INSTRUCTIONS

                connection.set_progress_handler(progress, PROGRESS_INSTRUCTIONS)
                changes_before = connection.total_changes
                connection.execute("BEGIN IMMEDIATE" if write else "BEGIN")
                schema = (
                    connection.execute("PRAGMA schema_version").fetchone()[0]
                    if meter is not None and meter.reader_pressure
                    else None
                )
                try:
                    yield connection
                    if meter is not None:
                        meter.check(
                            connection.total_changes != changes_before
                            or (
                                schema is not None
                                and connection.execute("PRAGMA schema_version").fetchone()[0]
                                != schema
                            )
                        )
                    # A hosted edit can lose its socket or grants while waiting for this writer.
                    if public_edit and (check := _graph_edit_fence.get()) is not None:
                        check()
                    if write:
                        check_graph_work()
                    # Once work has ended, cancellation cannot interrupt commit
                    # recovery. The final storage guard above still owns admission.
                    if _graph_work_check.get() is not None:
                        connection.set_progress_handler(
                            meter.sample if meter else None, PROGRESS_INSTRUCTIONS if meter else 0
                        )
                    # Never lend TEMP objects, attached databases or changed modes
                    # to another operation. Check before commit so a failure rolls back.
                    reusable = (
                        writer_session is not None
                        and connection.isolation_level == ""
                        and not connection.execute(
                            "SELECT 1 FROM sqlite_temp_master LIMIT 1"
                        ).fetchone()
                        and all(
                            row[1] in ("main", "temp")
                            for row in connection.execute("PRAGMA database_list")
                        )
                    )
                    connection.commit()
                    if meter is not None and budget is not None:
                        # Commit can flush cached pages after the final guard.
                        # Observe that soft-limit overshoot without reporting a
                        # committed operation as a failed/rolled-back mutation.
                        meter.sample()
                except BaseException as error:
                    # A callback must never interrupt rollback or error recovery.
                    connection.set_progress_handler(None, 0)
                    connection.rollback()
                    if meter is not None:
                        from services.reference_graph.storage_budget import StorageBudgetError

                        if meter.exceeded or meter.stat_error is not None:
                            meter.check(False)
                        if (
                            isinstance(error, sqlite3.DatabaseError)
                            and (getattr(error, "sqlite_errorcode", 0) & 0xFF)
                            == sqlite3.SQLITE_FULL
                        ):
                            budget.grow()
                            raise StorageBudgetError(
                                "Reference graph main-file budget reservation increased; retry the rolled-back operation"
                            ) from error
                    if (
                        work_error
                        and getattr(error, "sqlite_errorcode", 0) == sqlite3.SQLITE_INTERRUPT
                    ):
                        raise work_error[0] from error
                    raise
        except BaseException:
            reusable = False
            raise
        finally:
            if reusable:
                connection.set_progress_handler(None, 0)
            if not reusable or not writer_session.put(main_identity, connection):
                connection.close()

    @contextmanager
    def read_snapshot(self):
        """Share one short, synchronous SQLite read among related operations."""
        if getattr(self._read_local, "snapshot", None) is not None:
            raise RuntimeError("Graph read snapshots cannot be nested")
        identity = []
        with self._connect(_identity=identity) as connection:
            self._read_local.snapshot = (connection, identity)
            try:
                yield
            finally:
                del self._read_local.snapshot

    def _initialize(self) -> None:
        # Reopening a current store must not manufacture a header write or need
        # additional capacity merely to query legitimate saved work.
        with self._connect() as connection:
            current = (
                self._validate_identity(connection)
                and connection.execute(
                    "SELECT 1 FROM sqlite_master WHERE type='table' AND name='graph_manual_identity'"
                ).fetchone()
                and summary_clocks.installed(connection)
                and self._rule_guards_installed(connection)
                and self._configuration_guards_installed(connection)
            )
        if current:
            self._ensure_wal()
            return
        with self._connect(write=True) as connection:
            application = connection.execute("PRAGMA application_id").fetchone()[0]
            tables = connection.execute(
                "SELECT name FROM sqlite_master WHERE type='table'"
            ).fetchall()
            if application != self.APPLICATION_ID and (application != 0 or tables):
                raise ValueError("This database is not owned by the reference graph")
            if application == self.APPLICATION_ID:
                if connection.execute("PRAGMA user_version").fetchone()[0] not in (
                    1,
                    2,
                    self.SCHEMA_VERSION,
                ):
                    raise ValueError("Unsupported reference graph schema; preserve the database")
                if (
                    connection.execute("SELECT scope FROM graph_meta").fetchone()[0]
                    != self.scope.key
                ):
                    raise ValueError("Reference graph identity does not match")
            else:
                statements = (
                    "CREATE TABLE graph_meta(scope TEXT NOT NULL, revision INTEGER NOT NULL, rules_revision INTEGER NOT NULL)",
                    "CREATE TABLE sources(provider TEXT PRIMARY KEY, version INTEGER NOT NULL, enabled INTEGER NOT NULL, config TEXT NOT NULL)",
                    "CREATE TABLE nodes(id TEXT PRIMARY KEY, path TEXT NOT NULL, kind TEXT NOT NULL, present INTEGER NOT NULL)",
                    "CREATE TABLE observations(owner TEXT NOT NULL, provider TEXT NOT NULL, fingerprint TEXT NOT NULL, generation INTEGER NOT NULL, state TEXT NOT NULL, error TEXT, PRIMARY KEY(owner,provider))",
                    "CREATE TABLE edges(id TEXT PRIMARY KEY, owner TEXT NOT NULL, provider TEXT NOT NULL, target TEXT NOT NULL, kind TEXT NOT NULL, payload TEXT NOT NULL)",
                    "CREATE INDEX edges_outgoing ON edges(owner,id)",
                    "CREATE INDEX edges_incoming ON edges(target,id)",
                    "CREATE INDEX observations_pending ON observations(state,provider,owner)",
                    "CREATE TABLE declarations(id TEXT PRIMARY KEY, version INTEGER NOT NULL, owner TEXT NOT NULL, payload TEXT NOT NULL, deleted INTEGER NOT NULL DEFAULT 0)",
                    "CREATE TABLE rules(id TEXT PRIMARY KEY, version INTEGER NOT NULL, payload TEXT NOT NULL)",
                )
                for statement in statements:
                    connection.execute(statement)
                connection.execute("INSERT INTO graph_meta VALUES (?,0,0)", (self.scope.key,))
                connection.executemany(
                    "INSERT INTO sources VALUES (?,1,1,'{}')",
                    [(p,) for p in ("unity", "code", "manual")],
                )
                connection.execute(f"PRAGMA application_id={self.APPLICATION_ID}")
                connection.execute(f"PRAGMA user_version={self.SCHEMA_VERSION}")
            connection.execute(
                "CREATE TABLE IF NOT EXISTS evidence_context(owner TEXT NOT NULL,provider TEXT NOT NULL,generation INTEGER NOT NULL,pending TEXT NOT NULL,published TEXT NOT NULL DEFAULT '{}',PRIMARY KEY(owner,provider))"
            )
            connection.execute(
                "CREATE TABLE IF NOT EXISTS graph_excluded_nodes(id TEXT PRIMARY KEY,path TEXT NOT NULL)"
            )
            connection.execute(
                "CREATE TABLE IF NOT EXISTS graph_admission(id INTEGER PRIMARY KEY CHECK(id=1),revision INTEGER NOT NULL,ready INTEGER NOT NULL)"
            )
            connection.execute("INSERT OR IGNORE INTO graph_admission VALUES (1,0,1)")
            # An additive capability migration keeps the main identity schema
            # compatible with offline maintenance and prior static-graph readers.
            connection.execute(
                "CREATE TABLE IF NOT EXISTS graph_cursor_state(id INTEGER PRIMARY KEY CHECK(id=1),reclamation INTEGER NOT NULL)"
            )
            connection.execute("INSERT OR IGNORE INTO graph_cursor_state VALUES (1,0)")
            if not connection.execute(
                "SELECT 1 FROM sqlite_master WHERE type='table' AND name='graph_manual_identity'"
            ).fetchone():
                # Migrate one declaration at a time without rewriting an unbounded
                # snapshot. A changed identity invalidates older history and cursors.
                changed = False
                for row in connection.execute("SELECT id,owner,payload,deleted FROM declarations"):
                    edge = json.loads(row["payload"])
                    target = canonical_asset(edge["target"])
                    owner = canonical_asset(row["owner"])
                    if owner == row["owner"] and target == edge["target"]:
                        continue
                    edge["target"] = target
                    payload = _json(edge)
                    connection.execute(
                        "UPDATE declarations SET owner=?,payload=? WHERE id=?",
                        (owner, payload, row["id"]),
                    )
                    if not row["deleted"]:
                        connection.execute(
                            "UPDATE edges SET owner=?,target=?,payload=? WHERE id=? AND provider='manual'",
                            (owner, target, payload, "declared:" + row["id"]),
                        )
                    changed = True
                if changed:
                    self._bump(connection)
                    connection.execute(
                        "UPDATE graph_admission SET revision=(SELECT revision FROM graph_meta) WHERE id=1"
                    )
                connection.execute("CREATE TABLE graph_manual_identity(version INTEGER NOT NULL)")
                connection.execute("INSERT INTO graph_manual_identity VALUES (1)")
            summary_clocks.initialize_store(connection)
            if not self._rule_guards_installed(connection):
                self._upgrade_rule_enablement(connection)
            if not self._configuration_guards_installed(connection):
                self._upgrade_configuration(connection)
            connection.execute(f"PRAGMA user_version={self.SCHEMA_VERSION}")
        self._ensure_wal()

    def _ensure_wal(self) -> None:
        # A journal-mode change can report SQLITE_BUSY immediately despite a busy
        # timeout when another opener begins a transaction after schema creation.
        # Existing WAL stores need no mode transition. Retry only this initial
        # transition with no active transaction/lock held by this connection.
        connection = sqlite3.connect(self.path, timeout=0)
        deadline = time.monotonic() + 30
        try:
            while True:
                try:
                    if connection.execute("PRAGMA journal_mode").fetchone()[0] != "wal":
                        connection.execute("PRAGMA journal_mode=WAL")
                    return
                except sqlite3.OperationalError as error:
                    code = getattr(error, "sqlite_errorcode", 0) & 0xFF
                    if (
                        code not in (sqlite3.SQLITE_BUSY, sqlite3.SQLITE_LOCKED)
                        or time.monotonic() >= deadline
                    ):
                        raise
                    time.sleep(0.01)
        finally:
            connection.close()

    @staticmethod
    def _bump(connection: sqlite3.Connection) -> None:
        connection.execute("UPDATE graph_meta SET revision=revision+1")

    def observe(
        self,
        owner: str,
        provider: str,
        fingerprint: str,
        *,
        path: str = "",
        kind: str = "asset",
        force: bool = False,
        source_version: int | None = None,
        rules_revision: int = 0,
    ) -> int:
        return self.observe_batch(
            [
                Observation(
                    owner, provider, fingerprint, path, kind, force, source_version, rules_revision
                )
            ]
        )[0]

    def observe_batch(self, observations: Iterable[Observation]) -> list[int]:
        with self._connect(write=True) as connection:
            return [self._observe(connection, observation) for observation in observations]

    def _observe(self, connection: sqlite3.Connection, observation: Observation) -> int:
        owner, provider, fingerprint = (
            observation.owner,
            observation.provider,
            observation.fingerprint,
        )
        path, kind, force = observation.path, observation.kind, observation.force
        if not owner or provider == "manual" or not fingerprint:
            raise ValueError("Generated observations require owner, provider and fingerprint")
        source = connection.execute(
            "SELECT enabled,version FROM sources WHERE provider=?", (provider,)
        ).fetchone()
        if source is None or not source[0]:
            raise ValueError("The source is not enabled")
        if provider.startswith("external:") and source[1] != observation.source_version:
            raise RevisionConflict("The external source grant changed before observation")
        if (
            provider == "code"
            and connection.execute("SELECT rules_revision FROM graph_meta").fetchone()[0]
            != observation.rules_revision
        ):
            raise RevisionConflict("Analysis rules changed before observation")
        old = connection.execute(
            "SELECT * FROM observations WHERE owner=? AND provider=?", (owner, provider)
        ).fetchone()
        node = connection.execute("SELECT path,kind FROM nodes WHERE id=?", (owner,)).fetchone()
        moved = node is not None and ((path and node["path"] != path) or node["kind"] != kind)
        if (
            old is not None
            and old["fingerprint"] == fingerprint
            and old["state"] != "deleted"
            and not force
            and not moved
        ):
            return old["generation"]
        generation = old["generation"] + 1 if old is not None else 1
        if observation.provenance is not None:
            self._context(
                connection,
                owner,
                provider,
                generation,
                {**observation.provenance, **({"path": path} if path else {})},
            )
        connection.execute(
            "INSERT INTO observations VALUES (?,?,?,?,'pending',NULL) ON CONFLICT(owner,provider) DO UPDATE SET fingerprint=excluded.fingerprint,generation=excluded.generation,state='pending',error=NULL",
            (owner, provider, fingerprint, generation),
        )
        connection.execute(
            "INSERT INTO nodes VALUES (?,?,?,1) ON CONFLICT(id) DO UPDATE SET path=CASE WHEN excluded.path='' THEN nodes.path ELSE excluded.path END,kind=excluded.kind,present=1",
            (owner, path, kind),
        )
        self._bump(connection)
        return generation

    @staticmethod
    def _context(connection, owner: str, provider: str, generation: int, provenance: dict) -> None:
        connection.execute(
            "INSERT INTO evidence_context(owner,provider,generation,pending) VALUES (?,?,?,?) ON CONFLICT(owner,provider) DO UPDATE SET generation=excluded.generation,pending=excluded.pending",
            (owner, provider, generation, _json(provenance)),
        )

    @staticmethod
    def _publish_context(connection, owner: str, provider: str, generation: int) -> None:
        connection.execute(
            "UPDATE evidence_context SET published=CASE WHEN generation=? THEN pending ELSE '{}' END WHERE owner=? AND provider=?",
            (generation, owner, provider),
        )

    @staticmethod
    def _current(
        connection: sqlite3.Connection, owner: str, provider: str, generation: int
    ) -> bool:
        return (
            connection.execute(
                "SELECT 1 FROM observations o JOIN sources s USING(provider) WHERE o.owner=? AND o.provider=? AND o.generation=? AND o.state IN ('pending','error') AND s.enabled=1",
                (owner, provider, generation),
            ).fetchone()
            is not None
        )

    @staticmethod
    def _insert_edge(
        connection: sqlite3.Connection,
        owner: str,
        provider: str,
        edge: Edge,
        identity: str | None = None,
        *,
        payload: str | None = None,
    ) -> None:
        if payload is None:
            payload = _json(asdict(edge))
        connection.execute(
            "INSERT OR REPLACE INTO edges SELECT ?,?,?,?,?,? WHERE ?='manual' OR ? LIKE 'runtime:%' OR NOT EXISTS (SELECT 1 FROM graph_excluded_nodes WHERE id=? OR id=?)",
            (
                identity or edge_identity(owner, provider, edge.kind, payload),
                owner,
                provider,
                edge.target,
                edge.kind,
                payload,
                provider,
                provider,
                owner,
                edge.target,
            ),
        )

    def publish(self, owner: str, provider: str, generation: int, edges: Iterable[Edge]) -> bool:
        return self.publish_batch([(owner, provider, generation, edges)])[0]

    def publish_batch(
        self, publications: Iterable[tuple[str, str, int, Iterable[Edge]]]
    ) -> list[bool]:
        with self._connect(write=True) as connection:
            results = []
            for owner, provider, generation, edges in publications:
                current = self._current(connection, owner, provider, generation)
                results.append(current)
                if current:
                    connection.execute(
                        "DELETE FROM edges WHERE owner=? AND +provider=?", (owner, provider)
                    )
                    for edge in edges:
                        self._insert_edge(connection, owner, provider, edge)
                    connection.execute(
                        "UPDATE observations SET state='ready',error=NULL WHERE owner=? AND provider=?",
                        (owner, provider),
                    )
                    self._publish_context(connection, owner, provider, generation)
                    self._bump(connection)
            return results

    def fail(self, owner: str, provider: str, generation: int, error: str) -> bool:
        with self._connect(write=True) as connection:
            if not self._current(connection, owner, provider, generation):
                return False
            connection.execute(
                "UPDATE observations SET state='error',error=? WHERE owner=? AND provider=?",
                (error, owner, provider),
            )
            self._bump(connection)
            return True

    @staticmethod
    def _delete_external_evidence(connection, owner):
        connection.execute(
            "DELETE FROM evidence_context WHERE owner=? AND provider GLOB 'external:*'", (owner,)
        )

    def delete(self, owner: str) -> None:
        with self._connect(write=True) as connection:
            connection.execute(
                "UPDATE observations SET generation=generation+1,state='deleted',error=NULL WHERE owner=? AND provider<>'manual'",
                (owner,),
            )
            connection.execute("DELETE FROM edges WHERE owner=? AND provider<>'manual'", (owner,))
            self._delete_external_evidence(connection, owner)
            connection.execute(
                "INSERT INTO nodes VALUES (?,'','unknown',0) ON CONFLICT(id) DO UPDATE SET present=0",
                (owner,),
            )
            self._bump(connection)

    def pending(self, limit: int = 100) -> list[dict]:
        if limit < 1:
            raise ValueError("Page size must be positive")
        with self._connect() as connection:
            return [
                dict(row)
                for row in connection.execute(
                    "SELECT o.*,n.path,n.kind,s.version AS source_version,m.rules_revision FROM observations o JOIN sources s USING(provider) LEFT JOIN nodes n ON n.id=o.owner CROSS JOIN graph_meta m WHERE o.state='pending' AND s.enabled=1 ORDER BY o.provider,o.owner LIMIT ?",
                    (limit,),
                )
            ]

    def revision(self) -> int:
        """Read a freshness fence without aggregating the observation table."""
        with self._connect() as connection:
            return connection.execute("SELECT revision FROM graph_meta").fetchone()[0]

    def clear_summaries(self) -> None:
        with self._summary_lock:
            self._summaries.clear()

    def _summary_fences(self, connection, identity):
        # Passive diagnostics can read a prior schema before its first writable
        # open. Its aggregates are rebuilt inside the same read snapshot.
        generations = (
            []
            if self.read_only and not summary_clocks.installed(connection)
            else connection.execute(
                "SELECT name,generation FROM graph_summary_generations"
            ).fetchall()
        )
        # A path swap between the pre-open ownership check and the SQL snapshot
        # must not combine a new database's clocks with the replaced file's cache.
        current = self.path.lstat()
        if identity != [(current.st_dev, current.st_ino)]:
            raise RevisionConflict("Reference database changed during summary read; retry")
        return {name: (identity[0], generation) for name, generation in generations}

    def _summary(self, name, fences, build):
        key = fences.get(name)
        if key is None:
            return build()
        with self._summary_lock:
            cached = self._summaries.get(name)
        if cached is not None and cached[0] == key:
            return deepcopy(cached[1])
        value = build()
        with self._summary_lock:
            self._summaries[name] = (key, value)
        return deepcopy(value)

    def status(self) -> dict:
        identity = []
        with self._connect(_identity=identity) as connection:
            revision = connection.execute("SELECT revision FROM graph_meta").fetchone()[0]
            counts = self._summary(
                "observations",
                self._summary_fences(connection, identity),
                lambda: dict(
                    connection.execute(
                        "SELECT o.state,count(*) FROM observations o JOIN sources s USING(provider) WHERE s.enabled=1 AND NOT EXISTS (SELECT 1 FROM graph_excluded_nodes x WHERE x.id=o.owner) GROUP BY o.state"
                    )
                ),
            )
            return {
                "revision": revision,
                "pending": counts.get("pending", 0),
                "errors": counts.get("error", 0),
                "ready": counts.get("ready", 0),
                "queue_idle": not (counts.get("pending", 0) or counts.get("error", 0)),
                "initialized": bool(counts),
                "backend": "sqlite",
            }

    def query(
        self,
        node: str,
        *,
        direction: str = "outgoing",
        limit: int = 100,
        cursor: str | None = None,
        partial_static: bool = False,
        withhold_edges: bool = False,
    ) -> dict:
        if direction not in ("outgoing", "incoming") or not 1 <= limit <= 10000:
            raise InvalidGraphRequest("Use incoming/outgoing and a page size from 1 to 10000")
        node = canonical_asset(node)
        query_hash = _hash(
            (self.scope.key, node, direction, "partial_static")
            if partial_static
            else (self.scope.key, node, direction)
        )
        position = None
        if cursor is not None:
            try:
                if not isinstance(cursor, str) or len(cursor) > 1024:
                    raise ValueError("Cursor is too long")
                position = json.loads(base64.urlsafe_b64decode(cursor.encode("ascii")))
                if not isinstance(position, dict) or position.get("query") != query_hash:
                    raise ValueError("Cursor belongs to another query")
                if "reclamation" in position and (
                    type(position["reclamation"]) is not int
                    or not 0 <= position["reclamation"] < 2**63
                ):
                    raise ValueError("Invalid cursor reclamation generation")
                if "last_row" in position:
                    if (
                        type(position["last_row"]) is not int
                        or not 0 < position["last_row"] < 2**63
                        or not isinstance(position.get("last_hash"), str)
                    ):
                        raise ValueError("Invalid cursor anchor")
                elif not isinstance(position.get("last"), str):
                    raise ValueError("Invalid legacy cursor anchor")
            except (ValueError, KeyError, TypeError, UnicodeError) as error:
                raise InvalidGraphRequest("Invalid reference graph cursor") from error
        with self._connect() as connection:
            revision = connection.execute("SELECT revision FROM graph_meta").fetchone()[0]
            if position is not None and position.get("revision") != revision:
                raise RevisionConflict("Graph changed between pages; restart the query")
            reclamation = connection.execute(
                "SELECT reclamation FROM graph_cursor_state WHERE id=1"
            ).fetchone()[0]
            if position is not None and position.get("reclamation", reclamation) != reclamation:
                raise RevisionConflict("Graph rows were reclaimed between pages; restart the query")
            last = ""
            if position is not None:
                if "last_row" in position:
                    anchor = connection.execute(
                        "SELECT id FROM edges WHERE rowid=?", (position["last_row"],)
                    ).fetchone()
                    if anchor is None or _hash(anchor["id"]) != position["last_hash"]:
                        raise InvalidGraphRequest(
                            "Invalid reference graph cursor anchor; restart the query"
                        )
                    last = anchor["id"]
                else:
                    last = position["last"]
            if withhold_edges:
                return {"revision": revision, "edges": [], "next_cursor": None}
            if connection.execute(
                "SELECT 1 FROM graph_excluded_nodes WHERE id=?", (node,)
            ).fetchone():
                return {
                    "revision": revision,
                    "edges": [],
                    "next_cursor": None,
                    "excluded": True,
                    "reason": "excluded_by_collection_policy",
                }
            column = "owner" if direction == "outgoing" else "target"
            admission_filter = (
                "e.provider='unity' AND o.state='ready' AND e.owner GLOB 'asset:*' "
                "AND e.target GLOB 'asset:*' "
                "AND EXISTS (SELECT 1 FROM graph_assets a WHERE a.guid=substr(e.owner,7)) "
                "AND EXISTS (SELECT 1 FROM graph_assets a WHERE a.guid=substr(e.target,7))"
                if partial_static
                else "(SELECT ready FROM graph_admission WHERE id=1)=1"
            )
            rows = edge_candidates(
                connection,
                f"{column}=? AND id>?",
                (node, last),
                limit + 1,
                admission=admission_filter,
            )
            edges, page_budget, more, anchor, examined = [], PageBudget(), False, None, 0
            for row in rows:
                if examined == limit:
                    more = True
                    break
                if row["admitted"] is None:
                    page_budget.require(row)
                if row["admitted"] and not page_budget.admit(row):
                    more = True
                    break
                examined += 1
                anchor = row
                if not row["admitted"]:
                    continue
                provenance = json.loads(row["provenance"] or "{}")
                stale = row["state"] != "ready" and row["provider"] != "manual"
                # The SQL page already accounts for the source path. Never join
                # a stale edge to the owner's new location after a move.
                edges.append(
                    {
                        **json.loads(row["payload"]),
                        "id": row["id"],
                        "owner": row["owner"],
                        "provider": row["provider"],
                        "provenance": provenance,
                        "source_path": provenance.get("path")
                        or ("" if stale else row["source_path"] or ""),
                        "stale": stale,
                        "target_exists": None if row["present"] is None else bool(row["present"]),
                    }
                )
            rows.close()
            next_cursor = (
                base64.urlsafe_b64encode(
                    _json(
                        {
                            "query": query_hash,
                            "revision": revision,
                            "reclamation": reclamation,
                            # A 64-bit row anchor keeps long persisted IDs out of
                            # the 1024-character token. Physical reclamation
                            # explicitly invalidates it without a semantic edit;
                            # the digest still rejects a moved/reused legacy rowid.
                            "last_row": anchor["cursor_row"],
                            "last_hash": _hash(anchor["id"]),
                        }
                    ).encode("utf-8")
                ).decode("ascii")
                if more
                else None
            )
            return {"revision": revision, "edges": edges, "next_cursor": next_cursor}

    @staticmethod
    def _configuration_version(connection, kind, identity, expected):
        if (
            expected
            or not connection.execute(
                "SELECT 1 FROM sqlite_master WHERE name='graph_configuration_archive'"
            ).fetchone()
        ):
            return expected + 1
        # Archived grants cannot lend their versions to a later root or rule.
        return connection.execute(
            "SELECT COALESCE(max(version),0)+1 FROM graph_configuration_archive WHERE kind=? AND identity=?",
            (kind, identity),
        ).fetchone()[0]

    def set_source(
        self, provider: str, config: dict, *, expected_version: int, enabled: bool = True
    ) -> int:
        with self._connect(write=True) as connection:
            return self._set_source(connection, provider, config, expected_version, enabled)

    def _set_source(self, connection, provider, config, expected_version, enabled) -> int:
        require_fields("source", config)
        if not provider.startswith("external:") or provider == "external:":
            raise ValueError("Only named external sources can be configured")
        effective = _effective_source_config(config)
        old = connection.execute(
            # All authored rows use compact sorted JSON. Adding defaults can only
            # grow an equivalent row. Avoid loading a large unrelated legacy grant.
            "SELECT version,enabled,CASE WHEN length(config)<=? THEN config END FROM sources WHERE provider=?",
            (len(effective), provider),
        ).fetchone()
        if (old[0] if old else 0) != expected_version:
            raise RevisionConflict("Source configuration changed")
        if old and old[1] == int(enabled) and old[2] is not None:
            if _effective_source_config(json.loads(old[2])) == effective:
                return expected_version
        version = self._configuration_version(connection, "source", provider, expected_version)
        values = (provider, version, int(enabled), _json(config))
        PageBudget().require(
            bounded_rows(
                connection, "SELECT ? AS provider,? AS version,? AS enabled,? AS config", values
            ).fetchone()
        )
        if not response_budget.configuration_fits(values[-1]):
            raise GraphResponseTooLarge()
        if enabled:
            identity_budget = PageBudget(max_bytes=response_budget.source_identity_capacity())
            identity_budget.require(
                bounded_rows(
                    connection,
                    "SELECT ? AS provider,? AS version",
                    (provider, version),
                    max_bytes=identity_budget.capacity,
                ).fetchone()
            )
        connection.execute(
            "INSERT INTO sources VALUES (?,?,?,?) ON CONFLICT(provider) DO UPDATE SET version=excluded.version,enabled=excluded.enabled,config=excluded.config",
            values,
        )
        # A changed grant may narrow paths. Do not expose the previous grant's
        # cached data, even as stale evidence, while reconciliation runs.
        connection.execute(
            "DELETE FROM edges WHERE provider=? AND provider GLOB 'external:*'", (provider,)
        )
        connection.execute(
            "UPDATE observations SET generation=generation+1,state='pending',error=NULL WHERE provider=? AND state<>'deleted'",
            (provider,),
        )
        self._bump(connection)
        return version

    def exploration_grants(self, wanted: dict):
        """Release each bounded read before checking paths outside SQLite."""
        requests = iter(wanted.items())
        current = next(requests, None)
        while current is not None:
            page = []
            budget = PageBudget()
            with self._connect() as db:
                while current is not None:
                    provider, version = current
                    row = bounded_rows(
                        db,
                        "SELECT version,enabled,CASE WHEN provider GLOB 'external:*' THEN config END AS config FROM sources WHERE provider=?",
                        (provider,),
                    ).fetchone()
                    if row is None:
                        raise RevisionConflict(
                            "Exploration source grant changed; start a new query"
                        )
                    if not budget.admit(row):
                        break
                    if not row["enabled"] or row["version"] != version:
                        raise RevisionConflict(
                            "Exploration source grant changed; start a new query"
                        )
                    if provider.startswith("external:"):
                        page.append((provider, row["config"]))
                    current = next(requests, None)
            for provider, config in page:
                yield provider, json.loads(config)

    def sources(self, *, bounded: bool = False, enabled_external_only: bool = False) -> list[dict]:
        with self._connect() as connection:
            statement = "SELECT * FROM sources"
            if enabled_external_only:
                statement += " WHERE provider GLOB 'external:*' AND enabled=1"
            statement += " ORDER BY provider"
            rows = bounded_rows(connection, statement) if bounded else connection.execute(statement)
            budget, sources = PageBudget(), []
            for row in rows:
                if bounded:
                    budget.require(row)
                sources.append(
                    {
                        "provider": row["provider"],
                        "version": row["version"],
                        "enabled": bool(row["enabled"]),
                        "config": json.loads(row["config"]),
                    }
                )
            return sources

    def put_declaration(
        self, identity: str, owner: str, edge: Edge, *, expected_version: int
    ) -> int:
        if not identity or not owner:
            raise InvalidGraphRequest("Declaration identity and owner are required")
        owner = canonical_asset(owner)
        edge = replace(edge, confidence="declared", target=canonical_asset(edge.target))
        with self._connect(write=True, public_edit=True) as connection:
            old = connection.execute(
                "SELECT version FROM declarations WHERE id=?", (identity,)
            ).fetchone()
            if (old[0] if old else 0) != expected_version:
                raise RevisionConflict("Declaration changed")
            version = expected_version + 1
            payload = _json(asdict(edge))
            connection.execute(
                "INSERT INTO declarations VALUES (?,?,?,?,0) ON CONFLICT(id) DO UPDATE SET version=excluded.version,owner=excluded.owner,payload=excluded.payload,deleted=0",
                (identity, version, owner, payload),
            )
            self._insert_edge(
                connection, owner, "manual", edge, "declared:" + identity, payload=payload
            )
            self._bump(connection)
            return version

    def remove_declaration(self, identity: str, *, expected_version: int) -> int:
        with self._connect(write=True, public_edit=True) as connection:
            old = connection.execute(
                "SELECT version,deleted FROM declarations WHERE id=?", (identity,)
            ).fetchone()
            if old is None or old[0] != expected_version or old[1]:
                raise RevisionConflict("Declaration changed or was removed")
            connection.execute(
                "UPDATE declarations SET version=version+1,deleted=1 WHERE id=?", (identity,)
            )
            connection.execute("DELETE FROM edges WHERE id=?", ("declared:" + identity,))
            self._bump(connection)
            return expected_version + 1

    def declarations(self, *, include_deleted: bool = False, bounded: bool = False) -> list[dict]:
        with self._connect() as connection:
            statement = "SELECT * FROM declarations WHERE deleted=0 OR ? ORDER BY id"
            rows = (
                bounded_rows(connection, statement, (include_deleted,))
                if bounded
                else connection.execute(statement, (include_deleted,))
            )
            budget, declarations = PageBudget(), []
            for row in rows:
                if bounded:
                    budget.require(row)
                declarations.append(self._declaration(row))
            return declarations

    @staticmethod
    def _declaration(row) -> dict:
        return {
            "id": row["id"],
            "owner": row["owner"],
            "version": row["version"],
            "deleted": bool(row["deleted"]),
            "edge": json.loads(row["payload"]),
        }

    def declaration_page(self, *, after: str = "", limit: int = 100) -> dict:
        with self._connect() as connection:
            try:
                rows, next_after = self._id_page(
                    connection,
                    "SELECT * FROM declarations WHERE id>? ORDER BY id LIMIT ?",
                    after,
                    limit,
                )
            except GraphResponseTooLarge:
                # A whole row exceeds even an empty page. Read its CAS fields
                # in the same transaction without fetching the payload or owner.
                return self._compact_declaration_page(connection, after)
            return {
                "declarations": [self._declaration(row) for row in rows],
                "next_after": next_after,
            }

    @staticmethod
    def _compact_declaration_page(connection, after: str) -> dict:
        # Even an unescaped ID needs its UTF-8 bytes once in the record and
        # again in next_after when another row follows. Reject impossible IDs
        # within SQLite before copying them into Python.
        row = connection.execute(
            "SELECT CASE WHEN length(CAST(id AS BLOB)) <= ? / (1+more) THEN id END AS id,"
            "version,deleted,more FROM (SELECT d.id,d.version,d.deleted,"
            "EXISTS(SELECT 1 FROM declarations later WHERE later.id>d.id) AS more "
            "FROM declarations d WHERE d.id>? ORDER BY d.id LIMIT 1)",
            (response_budget.MAX_GRAPH_RESPONSE_BYTES, after),
        ).fetchone()
        if row["id"] is None:
            raise GraphResponseTooLarge()
        page = {
            "declarations": [
                {
                    "id": row["id"],
                    "version": row["version"],
                    "deleted": bool(row["deleted"]),
                    "details_omitted": "response_byte_limit",
                }
            ],
            "next_after": row["id"] if row["more"] else None,
        }
        # Charge actual JSON escaping and both occurrences when present. The
        # service repeats admission on the final envelope with its graph status.
        response_budget.require_response(page)
        return page

    @staticmethod
    def _id_page(connection, statement: str, after: str, limit: int) -> tuple[list, str | None]:
        if not isinstance(after, str) or type(limit) is not int or not 1 <= limit <= 1000:
            raise InvalidGraphRequest("Supply a string after and 1-1000 entries per page")
        rows, budget = [], PageBudget()
        for row in bounded_rows(connection, statement, (after, limit + 1)):
            if len(rows) == limit or not budget.admit(row):
                return rows, rows[-1]["id"]
            rows.append(row)
        return rows, None

    def put_rule(self, identity: str, payload: dict, *, expected_version: int) -> int:
        return self._put_rule(identity, payload, expected_version=expected_version)[0]

    def _put_rule(self, identity: str, payload: dict, *, expected_version: int) -> tuple[int, bool]:
        require_fields("rule", payload)
        if type(payload.get("enabled", True)) is not bool:
            raise InvalidGraphRequest("Wrapper rule enabled must be a boolean")
        defaults = {"enabled": True, "argument": 0, "mode": "single", "prefix": "", "suffix": ""}
        effective = _json({**defaults, **payload})
        with self._connect(write=True, public_edit=True) as connection:
            old = connection.execute(
                "SELECT version,CASE WHEN length(payload)<=? THEN payload END,"
                "COALESCE(json_extract(payload,'$.enabled'),1) FROM rules WHERE id=?",
                (len(effective), identity),
            ).fetchone()
            if (old[0] if old else 0) != expected_version:
                raise RevisionConflict("Analysis rule changed")
            if (
                old
                and old[1] is not None
                and _json({**defaults, **json.loads(old[1])}) == effective
            ):
                return expected_version, False
            call = payload.get("call")
            if call is not None and payload.get("enabled", True):
                # Only rules that may be enabled can conflict, so disabled drafts are not decoded.
                for row in connection.execute(
                    "SELECT payload FROM rules WHERE id<>? AND COALESCE(json_extract(payload,'$.enabled'),1)",
                    (identity,),
                ):
                    rule = json.loads(row[0])
                    if rule.get("enabled", True) and rule.get("call") == call:
                        raise InvalidGraphRequest("Duplicate enabled wrapper rule call")
            version = self._configuration_version(connection, "rule", identity, expected_version)
            values = (identity, version, _json(payload))
            PageBudget().require(
                bounded_rows(
                    connection, "SELECT ? AS id,? AS version,? AS payload", values
                ).fetchone()
            )
            if not response_budget.configuration_fits(values[-1]):
                raise GraphResponseTooLarge()
            connection.execute(
                "INSERT INTO rules VALUES (?,?,?) ON CONFLICT(id) DO UPDATE SET version=excluded.version,payload=excluded.payload",
                values,
            )
            if not payload.get("enabled", True) and not (old and old[2]):
                return version, False
            self._invalidate_wrapper_analysis(connection)
            return version, True

    @staticmethod
    def _rule_guards_installed(connection):
        return (
            connection.execute(
                "SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name IN "
                "('graph_rule_boolean_insert','graph_rule_boolean_update')"
            ).fetchone()[0]
            == 2
        )

    def _upgrade_rule_enablement(self, connection):
        # Old writers interpreted nonempty strings (even "false") as enabled.
        # Disable non-booleans without copying stored configuration into Python.
        malformed = "json_type(payload,'$.enabled') NOT IN ('true','false')"
        after = None
        while True:
            seek = "rowid>? AND " if after is not None else ""
            rows = connection.execute(
                f"SELECT rowid FROM rules WHERE {seek}{malformed} ORDER BY rowid LIMIT 128",
                (after,) if after is not None else (),
            ).fetchall()
            if not rows:
                break
            connection.executemany(
                "UPDATE rules SET version=version+1,payload=json_set(payload,'$.enabled',json('false')) WHERE rowid=?",
                rows,
            )
            after = rows[-1][0]
        if after is not None:
            self._invalidate_wrapper_analysis(connection)
        # Keep older writers sharing the store from reintroducing the same data.
        for name, event in (("insert", "INSERT"), ("update", "UPDATE OF payload")):
            connection.execute(
                f"CREATE TRIGGER IF NOT EXISTS graph_rule_boolean_{name} BEFORE {event} ON rules "
                "WHEN json_type(NEW.payload,'$.enabled') NOT IN ('true','false') BEGIN "
                "SELECT RAISE(ABORT,'Wrapper rule enabled must be a boolean'); END"
            )

    @staticmethod
    def _configuration_guards_installed(connection):
        return (
            connection.execute(
                "SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name IN "
                "('graph_config_rule_insert','graph_config_rule_update','graph_config_source_insert','graph_config_source_update')"
            ).fetchone()[0]
            == 4
        )

    def _upgrade_configuration(self, connection):
        # Retain malformed authored values locally for repair. Disable their effects before publishing new coverage.
        bad_rule = invalid_fields_sql("rule", "payload")
        changed = connection.execute(
            "UPDATE rules SET version=version+1,payload=json_set(payload,'$.enabled',json('false')) "
            f"WHERE COALESCE(json_extract(payload,'$.enabled'),1) AND {bad_rule}"
        ).rowcount
        if changed:
            self._invalidate_wrapper_analysis(connection)
        bad_source = invalid_fields_sql("source", "config")
        from services.reference_graph.workspace import GraphWorkspace

        while rows := connection.execute(
            "SELECT provider FROM sources WHERE provider LIKE 'external:%' AND enabled=1 AND "
            + bad_source
            + " LIMIT 128"
        ).fetchall():
            for (provider,) in rows:
                connection.execute(
                    "UPDATE sources SET enabled=0,version=version+1 WHERE provider=?", (provider,)
                )
                connection.execute(
                    "DELETE FROM edges WHERE provider=? AND provider GLOB 'external:*'", (provider,)
                )
                GraphWorkspace.retire_source(connection, provider)
                self._bump(connection)
        for kind, table, field in (("rule", "rules", "payload"), ("source", "sources", "config")):
            predicate = invalid_fields_sql(kind, "NEW." + field)
            external = "NEW.provider LIKE 'external:%' AND " if kind == "source" else ""
            for event, operation in (("insert", "INSERT"), ("update", "UPDATE OF " + field)):
                connection.execute(
                    f"CREATE TRIGGER IF NOT EXISTS graph_config_{kind}_{event} BEFORE {operation} ON {table} "
                    f"WHEN {external}{predicate} BEGIN SELECT RAISE(ABORT,'Unsupported graph configuration fields'); END"
                )

    def _invalidate_wrapper_analysis(self, connection):
        # A bare store predates workspace document metadata. Conservatively
        # invalidate unclassified code observations but spare known YAML.
        known_documents = connection.execute(
            "SELECT 1 FROM sqlite_master WHERE type='table' AND name='graph_documents'"
        ).fetchone()
        applicable = (
            " AND NOT EXISTS (SELECT 1 FROM graph_documents d "
            "WHERE d.owner=observations.owner AND d.format<>'csharp')"
            if known_documents
            else ""
        )
        connection.execute(
            "UPDATE observations SET generation=generation+1,state='pending',error=NULL WHERE provider='code' AND state<>'deleted'"
            + applicable
        )
        connection.execute("UPDATE graph_meta SET rules_revision=rules_revision+1")
        self._bump(connection)

    def rules(self) -> list[dict]:
        return self.rules_state()["rules"]

    def rules_revision(self) -> int:
        with self._connect() as connection:
            return connection.execute("SELECT rules_revision FROM graph_meta").fetchone()[0]

    def rules_state(self, *, bounded: bool = False, enabled_only: bool = False) -> dict:
        with self._connect() as connection:
            revision = connection.execute("SELECT rules_revision FROM graph_meta").fetchone()[0]
            statement = (
                "SELECT * FROM rules WHERE COALESCE(json_extract(payload,'$.enabled'),1) ORDER BY id"
                if enabled_only
                else "SELECT * FROM rules ORDER BY id"
            )
            rows = bounded_rows(connection, statement) if bounded else connection.execute(statement)
            budget, rules = PageBudget(), []
            for row in rows:
                if bounded:
                    budget.require(row)
                rules.append(
                    {
                        "id": row["id"],
                        "version": row["version"],
                        "config": json.loads(row["payload"]),
                    }
                )
            return {"revision": revision, "rules": rules}

    @staticmethod
    def _reset_publications(connection, *, clear_context):
        # Keep physical identities for retained manual and runtime rows, including
        # inactive sessions waiting for bounded reclamation. The same transaction
        # owns the policy, the reset and restoration of those rows.
        tables = (
            ("edges", "rowid,id,owner,provider,target,kind,payload"),
            ("evidence_context", "rowid,owner,provider,generation,pending,published"),
        )
        for table, columns in tables if clear_context else tables[:1]:
            connection.execute(
                f"CREATE TEMP TABLE retained_{table} AS SELECT {columns} FROM {table} "
                "WHERE provider='manual' OR provider LIKE 'runtime:%'"
            )
            connection.execute(f"DELETE FROM {table}")
            check_graph_work()
            connection.execute(
                f"INSERT INTO {table}({columns}) SELECT {columns} FROM retained_{table}"
            )
            connection.execute(f"DROP TABLE retained_{table}")

    def rebuild(self) -> None:
        with self._connect(write=True) as connection:
            self._reset_publications(connection, clear_context=False)
            connection.execute(
                "UPDATE observations SET generation=generation+1,state='pending',error=NULL WHERE provider<>'manual' AND provider NOT LIKE 'runtime:%' AND state<>'deleted'"
            )
            self._bump(connection)

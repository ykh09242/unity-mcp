"""Durable scope admission, main-page budgets and cooperative SQLite sidecar pressure.

The ledger coordinates upgraded processes sharing one private state directory.
Sidecar sampling is deliberately not a filesystem quota: SQLite instructions and
commit flushes can overshoot between samples. Normal cache spilling stays enabled.
"""

from collections.abc import Iterator
from contextlib import ExitStack, closing, contextmanager
from dataclasses import dataclass, field
from itertools import count
import json
import os
from pathlib import Path
import sqlite3
import stat
import re
import threading
from typing import Final
import uuid
import weakref

from core.file_lock import FileLockError, file_lock as shared_file_lock
from services.reference_graph.store import _hash, check_owned_path


MIB: Final = 1024 * 1024
LEDGER_BYTES: Final = 16 * MIB
LEDGER_ALLOWANCE: Final = 2 * LEDGER_BYTES + MIB
SIDECARS: Final = ("", "-wal", "-shm", "-journal")
PROGRESS_INSTRUCTIONS: Final = 5000
ARCHIVE_PENDING: Final = ".archive-pending.json"
LIVE_PREFIX: Final = ".graph-live-"
_process_token = uuid.uuid4().hex
_sequence = count(1)


@dataclass
class _Directory:
    lock: object
    manifest: Path
    counts: dict[str, int] = field(default_factory=dict)
    publishing: bool = False
    batched: bool = False
    dirty: bool = False


_directory_owners: dict[tuple[str, int], _Directory] = {}
# Allocations under the guard can collect another store and re-enter its finalizer.
_directory_guard = threading.RLock()


class StorageBudgetError(ValueError):
    """An operator budget or temporary reader pressure refused a durable write."""


def _setting(name: str, default: int) -> int:
    variable = "UNITY_MCP_REFERENCE_GRAPH_STORAGE_" + name
    value = os.environ.get(variable, str(default))
    try:
        parsed = int(value)
    except ValueError as error:
        raise ValueError(f"{variable} must be a positive integer") from error
    if parsed < 1:
        raise ValueError(f"{variable} must be a positive integer")
    return parsed


@dataclass(frozen=True, slots=True)
class StoragePolicy:
    scopes: int
    user_scopes: int
    total_bytes: int
    user_bytes: int
    scope_bytes: int
    initial_bytes: int

    @classmethod
    def environment(cls) -> "StoragePolicy":
        scope = _setting("MAX_SCOPE_BYTES", 8192 * MIB)
        initial = min(scope, _setting("RESERVATION_BYTES", 8 * MIB))
        if initial < 64 * 1024:
            raise ValueError("Reference graph main-file budget must allow at least 64 KiB")
        return cls(
            _setting("MAX_SCOPES", 1024),
            _setting("MAX_USER_SCOPES", 128),
            _setting("MAX_BYTES", 262144 * MIB),
            _setting("MAX_USER_BYTES", 65536 * MIB),
            scope,
            initial,
        )


def _regular(path: Path) -> None:
    check_owned_path(path)
    try:
        info = path.lstat()
    except FileNotFoundError:
        return
    if not stat.S_ISREG(info.st_mode) or info.st_nlink > 1:
        raise ValueError("Reference graph budget files must be owned regular files")


def file_sizes(path: Path) -> dict[str, int]:
    prefix = os.fspath(path)
    sizes = {}
    for suffix in SIDECARS:
        try:
            sizes[suffix] = os.stat(prefix + suffix).st_size
        except FileNotFoundError:
            sizes[suffix] = 0
    return sizes


@contextmanager
def file_lock(path: Path, *, wait: bool = True) -> Iterator[None]:
    """Apply graph path policy while sharing stable cross-process ownership."""
    _regular(path)
    with ExitStack() as stack:
        try:
            stack.enter_context(shared_file_lock(path, wait=wait))
        except FileLockError as error:
            raise StorageBudgetError("Reference graph budget lock is busy; retry") from error
        yield


def _reservation(capacity: int) -> int:
    return 6 * capacity + MIB


# The process lock is still the authoritative maintenance barrier. Only a
# complete manifest from a currently locked process can identify its live
# scopes. Older peers have no manifest and continue to veto all reductions.
def _scope_manifest(marker: Path) -> Path:
    return marker.with_name(".graph-scopes-" + marker.name[len(LIVE_PREFIX) : -5] + ".json")


def _slots(manifest):
    return manifest, manifest.with_suffix(".alternate.json")


def _publish_scopes(entry, *, admitting: bool):
    payload = json.dumps(
        [next(_sequence), [_hash((name,)) for name in tuple(entry.counts)]], separators=(",", ":")
    )
    path = entry.manifest
    temp = path.with_suffix(f".{uuid.uuid4().hex}.tmp")
    stream = temp.open("x", encoding="ascii")
    try:
        with stream:
            stream.write(payload)
        # Only one pressure reader can hold the ledger lock. If it
        # still holds the primary file on Windows, publish in the other
        # slot. Generations never reset while this process token lives.
        for slot in _slots(path):
            if entry.dirty:
                return
            try:
                os.replace(temp, slot)
                break
            except PermissionError:
                if slot != path:
                    raise
        if admitting:
            # Additions run under the ledger lock. Retire any older subset
            # before granting this claim. Even if the latest file disappears,
            # a peer can then see only a safe superset or no usable inventory.
            # Releases need neither the ledger lock nor an extra unlink.
            for other in _slots(path):
                if other != slot:
                    other.unlink(missing_ok=True)
    finally:
        temp.unlink(missing_ok=True)


def _peer_scopes(marker: Path) -> set[str]:
    records = []
    for slot in _slots(_scope_manifest(marker)):
        _regular(slot)
        try:
            with slot.open("rb") as stream:
                data = stream.read(1024 * 1024 + 1)
        except FileNotFoundError:
            continue
        if len(data) > 1024 * 1024:
            raise StorageBudgetError("Unknown graph scope inventory")
        record = json.loads(data)
        if not isinstance(record, list) or len(record) != 2 or type(record[0]) is not int:
            raise StorageBudgetError("Unknown graph scope inventory")
        records.append(record)
    if not records:
        raise StorageBudgetError("Unknown graph scope inventory")
    _, names = max(records, key=lambda record: record[0])
    if (
        not isinstance(names, list)
        or not names
        or not all(isinstance(name, str) and re.fullmatch("[a-f0-9]{64}", name) for name in names)
    ):
        raise StorageBudgetError("Unknown graph scope inventory")
    return set(names)


def claim_directory(root: Path, owner: object) -> weakref.finalize:
    """Keep offline maintenance out while any local store can still access this root."""
    key = (os.path.normcase(str(root.resolve(strict=True))), os.getpid())
    owner._directory_key = key
    with file_lock(root / ".storage.lock"):
        pending = root / ARCHIVE_PENDING
        _regular(pending)
        if pending.exists():
            raise StorageBudgetError(
                "Reference graph archival is incomplete; stop graph servers and resume maintenance"
            )
        with _directory_guard:
            entry = _directory_owners.get(key)
            if entry is None:
                marker = root / f"{LIVE_PREFIX}{os.getpid()}-{_process_token}.lock"
                lock = file_lock(marker)
                lock.__enter__()
                entry = _Directory(lock, _scope_manifest(marker))
                _directory_owners[key] = entry
            first = owner.path.name not in entry.counts
            if first and (entry.publishing or entry.batched):
                # Reentrant releases can be coalesced. An addition must never
                # return until its own inventory change is visible to peers.
                raise StorageBudgetError("Scope inventory publication is in progress; retry")
            release = _retain_owner(owner, key, entry)
            if first:
                try:
                    _sync_claims(key, entry, admitting=True)
                except BaseException:
                    release()
                    raise
            return release


def _retain_owner(owner, key, entry):
    name = owner.path.name
    entry.counts[name] = entry.counts.get(name, 0) + 1
    return weakref.finalize(owner, _release_directory, key, name)


class LiveScope:
    """Keep a resolved Editor's headroom without retaining the workspace, watcher or credentials."""

    def __init__(self, store):
        self.path = store.path
        self.scope = store.scope.key
        # The store already owns the directory lease. Share that exact lease
        # without opening files or waiting for the ledger on the event loop.
        key = store._directory_key
        self._directory_key = key
        with _directory_guard:
            self.release = _retain_owner(self, key, _directory_owners[key])

    @staticmethod
    def release_all(scopes):
        # Shutdown can retire many routes in one directory. Publish the
        # remaining inventory only once per affected root.
        with _directory_guard:
            pending = {}
            try:
                for scope in scopes:
                    if not scope.release.alive:
                        continue
                    key = scope._directory_key
                    entry = _directory_owners[key]
                    pending[key] = entry
                    entry.batched = True
                    scope.release()
            finally:
                for key, entry in pending.items():
                    entry.batched = False
                    if entry.dirty:
                        _sync_release(key, entry)


def _sync_claims(key, entry, *, admitting=False):
    # Serializing the list can invoke another owner's GC finalizer on
    # this same thread. Only the outermost caller may publish or unlock.
    entry.dirty = True
    if entry.publishing or entry.batched:
        return
    entry.publishing = True
    try:
        while entry.counts and entry.dirty:
            entry.dirty = False
            _publish_scopes(entry, admitting=admitting)
    finally:
        entry.publishing = False
        if not entry.counts:
            del _directory_owners[key]
            try:
                for slot in _slots(entry.manifest):
                    try:
                        slot.unlink(missing_ok=True)
                    except OSError:
                        pass
            finally:
                entry.lock.__exit__(None, None, None)


def _sync_release(key, entry):
    try:
        _sync_claims(key, entry)
    except OSError:
        # Persistent I/O failure leaves a safe superset of live scopes.
        entry.dirty = True


def _release_directory(key: tuple[str, int], name: str) -> None:
    with _directory_guard:
        entry = _directory_owners[key]
        entry.counts[name] -= 1
        if not entry.counts[name]:
            del entry.counts[name]
            _sync_release(key, entry)


class StorageBudget:
    """A scope's monotonically reserved capacity; existing saved work is never evicted."""

    def __init__(self, path: Path, principal: str, *, existing_bytes: int = 0):
        self.path = path
        self.owner = _hash((principal,))
        self.policy = StoragePolicy.environment()
        self.capacity = 0
        self.reserved = 0
        self.creating_workspace = False
        self.capacity, self.reserved = self._reserve(
            self.policy.initial_bytes, admitting=True, existing_bytes=existing_bytes
        )

    @contextmanager
    def _ledger(self) -> Iterator[sqlite3.Connection]:
        root = self.path.parent
        with file_lock(root / ".storage.lock"):
            _regular(root / ARCHIVE_PENDING)
            if (root / ARCHIVE_PENDING).exists():
                raise StorageBudgetError(
                    "Reference graph archival is incomplete; resume maintenance"
                )
            path = root / ".storage.sqlite"
            for suffix in SIDECARS:
                _regular(Path(str(path) + suffix))
            try:
                descriptor = os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
            except FileExistsError:
                descriptor = None
            if descriptor is not None:
                os.close(descriptor)
            with closing(sqlite3.connect(path, timeout=30)) as db:
                db.execute("PRAGMA synchronous=FULL")
                page_size = db.execute("PRAGMA page_size").fetchone()[0]
                db.execute(f"PRAGMA max_page_count={LEDGER_BYTES // page_size}")
                application = db.execute("PRAGMA application_id").fetchone()[0]
                tables = db.execute("SELECT name FROM sqlite_master WHERE type='table'").fetchall()
                if application != 0x554D5242 and (application or tables):
                    raise ValueError("Reference graph budget ledger is not owned; preserve it")
                if application == 0:
                    # Inventory once, outside the ledger write transaction. Unknown
                    # files are charged conservatively, never opened or deleted.
                    existing = []
                    names = set()
                    for item in root.iterdir():
                        name = item.name
                        for suffix in SIDECARS[1:]:
                            if name.endswith(suffix):
                                name = name[: -len(suffix)]
                                break
                        if name.endswith(".sqlite") and name != path.name:
                            names.add(name)
                    for name in names:
                        sizes = {}
                        for suffix in SIDECARS:
                            try:
                                sizes[suffix] = (root / (name + suffix)).lstat().st_size
                            except FileNotFoundError:
                                sizes[suffix] = 0
                        capacity = max(
                            self.policy.initial_bytes, sizes[""] + self.policy.initial_bytes
                        )
                        reserved = max(_reservation(capacity), sum(sizes.values()) + MIB)
                        existing.append((name, "", capacity, reserved))
                    with db:
                        db.execute("BEGIN IMMEDIATE")
                        db.execute(
                            "CREATE TABLE scopes(name TEXT PRIMARY KEY,owner TEXT NOT NULL,capacity INTEGER NOT NULL,reserved INTEGER NOT NULL)"
                        )
                        db.execute("CREATE INDEX scopes_owner ON scopes(owner)")
                        db.executemany("INSERT INTO scopes VALUES (?,?,?,?)", existing)
                        db.execute("PRAGMA application_id=1431130690")
                        db.execute("PRAGMA user_version=1")
                version = db.execute("PRAGMA user_version").fetchone()[0]
                if version == 1:
                    with db:
                        db.execute("BEGIN IMMEDIATE")
                        db.execute("ALTER TABLE scopes ADD COLUMN project TEXT")
                        db.execute("PRAGMA user_version=2")
                    version = 2
                if version == 2:
                    with db:
                        db.execute("BEGIN IMMEDIATE")
                        db.execute(
                            "CREATE TABLE IF NOT EXISTS archived_scopes(name TEXT PRIMARY KEY,owner TEXT NOT NULL,project TEXT,receipt TEXT NOT NULL)"
                        )
                        db.execute("PRAGMA user_version=3")
                elif version not in (3, 4):
                    raise ValueError("Unsupported reference graph budget ledger; preserve it")
                # An additive table keeps the v3/v4 reservation and archive rows
                # compatible with older maintenance tools. NULL means the first
                # creation has not completed. An owned legacy reservation without
                # a generation cannot prove a missing database had no policy.
                if ("workspace_generations",) not in tables:
                    db.execute(
                        "CREATE TABLE workspace_generations(name TEXT PRIMARY KEY,generation TEXT)"
                    )
                yield db

    def usage(self):
        with self._ledger() as db:
            count, reserved = db.execute(
                "SELECT count(*),coalesce(sum(reserved),0) FROM scopes WHERE owner=?", (self.owner,)
            ).fetchone()
        return {
            "scope_count": count,
            "reserved_bytes": reserved,
            "scope_limit": self.policy.user_scopes,
            "byte_limit": self.policy.user_bytes,
        }

    def _release_idle_headroom(self, db, needed):
        """Return unused write headroom, never the donor database or its evidence.

        The ledger lock excludes new claimants. A live peer without a
        readable scope list vetoes downsizing. Reactivation must reserve
        the full write allowance again before opening a writer.
        """
        root = self.path.parent
        key = (os.path.normcase(str(root.resolve(strict=True))), os.getpid())
        own = f"{LIVE_PREFIX}{os.getpid()}-{_process_token}.lock"
        with _directory_guard:
            if key not in _directory_owners:
                return 0
            active = set(_directory_owners[key].counts)
        foreign = set()
        try:
            for marker in root.iterdir():
                if not marker.name.startswith(LIVE_PREFIX) or marker.name == own:
                    continue
                if not re.fullmatch(r"\.graph-live-\d+-[a-f0-9]{32}\.lock", marker.name):
                    return 0
                _regular(marker)
                try:
                    with file_lock(marker, wait=False):
                        pass
                except BlockingIOError:
                    foreign.update(_peer_scopes(marker))
        except (OSError, ValueError, RecursionError):
            return 0
        released = 0
        candidates = db.execute(
            "SELECT name,reserved FROM scopes WHERE owner=? AND project IS NOT NULL AND reserved>=6*capacity+? ORDER BY reserved DESC",
            (self.owner, MIB),
        ).fetchall()
        for name, reserved in candidates:
            if (
                name == self.path.name
                or name in active
                or (foreign and _hash((name,)) in foreign)
                or not re.fullmatch(r"[a-f0-9]{64}\.sqlite", name)
            ):
                continue
            path = root / name
            for suffix in SIDECARS:
                _regular(Path(str(path) + suffix))
            sizes = file_sizes(path)
            if not sizes[""]:
                continue
            # Allow the last reader to transfer the entire WAL to the main file.
            charge = sum(sizes.values()) + sizes["-wal"] + MIB
            if charge < reserved:
                # v3 peers would trust a reduced reservation as a full grant.
                db.execute("PRAGMA user_version=4")
                db.execute("UPDATE scopes SET reserved=? WHERE name=?", (charge, name))
                released += reserved - charge
                if released >= needed:
                    break
        return released

    def _reserve(
        self, requested: int, *, admitting: bool = False, existing_bytes: int = 0
    ) -> tuple[int, int]:
        with self._ledger() as db, db:
            if db.execute(
                "SELECT 1 FROM archived_scopes WHERE name=?", (self.path.name,)
            ).fetchone():
                raise StorageBudgetError(
                    "This reference graph scope was archived; preserve its archive and use a new Editor identity"
                )
            row = db.execute(
                "SELECT owner,capacity,reserved FROM scopes WHERE name=?", (self.path.name,)
            ).fetchone()
            # The root OS lock stabilizes admission while any legacy file is
            # measured; do not hold the ledger's SQLite writer across stat I/O.
            existing = row is None and self.path.exists()
            sizes = file_sizes(self.path) if existing else {}
            db.execute("BEGIN IMMEDIATE")
            recovered = False
            if admitting:
                # Only a new reservation or an unclaimed empty file can start
                # a first creation. A bare SQLite header is not a workspace.
                if not existing_bytes and (row is None or not row[0]):
                    db.execute(
                        "INSERT OR IGNORE INTO workspace_generations VALUES (?,NULL)",
                        (self.path.name,),
                    )
                self.creating_workspace = bool(
                    db.execute(
                        "SELECT 1 FROM workspace_generations WHERE name=? AND generation IS NULL",
                        (self.path.name,),
                    ).fetchone()
                )
            if row is not None:
                if row[0] not in ("", self.owner):
                    raise ValueError("Reference graph budget identity does not match")
                if not row[0]:
                    db.execute(
                        "UPDATE scopes SET owner=? WHERE name=?", (self.owner, self.path.name)
                    )
                if existing_bytes > row[1]:
                    # Trusted SQLite page counts can exceed a legacy inventory's
                    # main-file size after WAL recovery. Preserve and charge that
                    # existing work even when it exceeds newly configured limits.
                    requested = existing_bytes + self.policy.initial_bytes
                    recovered = True
                elif row[2] < _reservation(row[1]):
                    requested = max(requested, row[1])
                elif admitting or requested <= row[1]:
                    return row[1], row[2]
            if existing:
                requested = max(
                    requested, max(sizes[""], existing_bytes) + self.policy.initial_bytes
                )
            count, total = db.execute(
                "SELECT count(*),coalesce(sum(reserved),0) FROM scopes"
            ).fetchone()
            user_count, user_total = db.execute(
                "SELECT count(*),coalesce(sum(reserved),0) FROM scopes WHERE owner=?", (self.owner,)
            ).fetchone()
            reserved = max(
                _reservation(requested),
                row[2] if row else 0,
                sum(sizes.values()) + MIB if existing else 0,
            )
            growth = reserved - (row[2] if row else 0)
            needed = max(
                total + growth + LEDGER_ALLOWANCE - self.policy.total_bytes,
                user_total + growth - self.policy.user_bytes,
            )
            if needed > 0 and not existing and not recovered:
                reclaimed = self._release_idle_headroom(db, needed)
                total -= reclaimed
                user_total -= reclaimed
            if not (existing or recovered) and (
                requested > self.policy.scope_bytes
                or (
                    row is None
                    and (count >= self.policy.scopes or user_count >= self.policy.user_scopes)
                )
                or total + growth + LEDGER_ALLOWANCE > self.policy.total_bytes
                or user_total + growth > self.policy.user_bytes
            ):
                raise StorageBudgetError(
                    "Reference graph storage budget exhausted; retain saved work and ask the operator to raise budgets or use offline reference graph maintenance to archive unused scopes"
                )
            db.execute(
                "INSERT INTO scopes(name,owner,capacity,reserved) VALUES (?,?,?,?) ON CONFLICT(name) DO UPDATE SET capacity=excluded.capacity,reserved=excluded.reserved",
                (self.path.name, self.owner, requested, reserved),
            )
            return requested, reserved

    def advance_generation(self) -> None:
        """End any previously acknowledged absence on open or policy publication."""
        with self._ledger() as db, db:
            db.execute(
                "INSERT INTO workspace_generations VALUES (?,?) "
                "ON CONFLICT(name) DO UPDATE SET generation=excluded.generation",
                (self.path.name, uuid.uuid4().hex),
            )
        self.creating_workspace = False

    def generation_current(self, name: str, generation: str) -> bool:
        """A donor may have been repaired and lost again since inventory."""
        with self._ledger() as db:
            return bool(
                db.execute(
                    "SELECT 1 FROM scopes LEFT JOIN workspace_generations USING(name) "
                    "WHERE name=? AND coalesce(generation,'')=?",
                    (name, generation),
                ).fetchone()
            )

    def grow(self) -> None:
        requested = min(self.policy.scope_bytes, self.capacity * 2)
        if requested <= self.capacity:
            raise StorageBudgetError(
                "Reference graph main-file budget exhausted; delete unneeded snapshots or ask the operator to raise the budget"
            )
        self.capacity, self.reserved = self._reserve(requested)

    def identify_project(self, project: str) -> None:
        """Record only a verified workspace identity; legacy entries remain unknown."""
        if project == "default":
            return
        with self._ledger() as db, db:
            db.execute(
                "UPDATE scopes SET project=? WHERE name=? AND owner=?",
                (_hash((project,)), self.path.name, self.owner),
            )

    def previous_files(self, project: str = "default") -> tuple[dict[str, str | None], list[str]]:
        """Separate authenticated candidates from unclaimed names, which must never be opened."""
        with self._ledger() as db:
            # A freshly initialized scope can predate its peers in an inventoried
            # ledger (or have stopped before storing editor_identity). Row order
            # cannot exclude any possible policy donor. Always omit ourselves.
            unclaimed = [
                row[0]
                for row in db.execute(
                    "SELECT name FROM scopes WHERE owner='' AND name<>?",
                    (self.path.name,),
                )
            ]
            # Keep active, pre-generation reservations ('') distinct from
            # archived names (None). An old writer may still advance the
            # expected policy revision in the active database.
            current = dict(
                db.execute(
                    "SELECT name,coalesce(generation,'') FROM scopes LEFT JOIN workspace_generations USING(name) "
                    "WHERE owner=? AND (?='default' OR project IS NULL OR project=?) "
                    "AND name<>? ORDER BY scopes.rowid DESC",
                    (self.owner, project, _hash((project,)), self.path.name),
                )
            )
            # A missing archived candidate deliberately enters existing explicit
            # policy recovery. A newer scope can acknowledge that absence; never
            # silently forget exclusions merely because their database moved.
            archived = [
                row[0]
                for row in db.execute(
                    "SELECT name FROM archived_scopes WHERE owner=? AND "
                    "(?='default' OR project IS NULL OR project=?) ORDER BY rowid DESC",
                    (self.owner, project, _hash((project,))),
                )
            ]
        current.update(dict.fromkeys(archived))
        return current, unclaimed

    @contextmanager
    def writer(
        self, connection: sqlite3.Connection, *, preallocate: bool = True
    ) -> Iterator["WriteMeter"]:
        with file_lock(Path(str(self.path) + ".lock")):
            page_size = connection.execute("PRAGMA page_size").fetchone()[0]
            pages = connection.execute("PRAGMA page_count").fetchone()[0]
            if pages * page_size > self.capacity:
                self.capacity, self.reserved = self._reserve(
                    self.capacity, admitting=True, existing_bytes=pages * page_size
                )
            if preallocate and pages * page_size > self.capacity * 3 // 4:
                used = pages - connection.execute("PRAGMA freelist_count").fetchone()[0]
                if used * page_size > self.capacity * 3 // 4:
                    try:
                        self.grow()
                    except StorageBudgetError:
                        # Current capacity remains available if preallocation is denied.
                        pass
            connection.execute(f"PRAGMA max_page_count={max(pages, self.capacity // page_size)}")
            sizes = file_sizes(self.path)
            if sizes["-wal"] > self.capacity * 2:
                connection.execute("PRAGMA wal_checkpoint(PASSIVE)")
                connection.execute("PRAGMA busy_timeout=0")
                try:
                    connection.execute("PRAGMA wal_checkpoint(TRUNCATE)")
                finally:
                    connection.execute("PRAGMA busy_timeout=30000")
                sizes = file_sizes(self.path)
            meter = WriteMeter(
                self.path,
                max(_reservation(self.capacity), sum(sizes.values())),
                sizes["-wal"] > self.capacity * 2,
            )
            connection.set_progress_handler(meter.sample, PROGRESS_INSTRUCTIONS)
            try:
                yield meter
            finally:
                connection.set_progress_handler(None, 0)


@dataclass(slots=True)
class WriteMeter:
    """Mutable callback flags belong to one transaction, never to another writer."""

    path: Path
    allowance: int
    reader_pressure: bool
    exceeded: bool = False
    stat_error: OSError | None = None

    def sample(self) -> int:
        try:
            self.exceeded |= sum(file_sizes(self.path).values()) > self.allowance
        except OSError as error:
            self.stat_error = error
        return int(self.exceeded or self.stat_error is not None)

    def check(self, changed: bool) -> None:
        self.sample()
        if self.stat_error is not None:
            raise StorageBudgetError(
                "Reference graph budget files could not be measured; retry"
            ) from self.stat_error
        if self.exceeded or (self.reader_pressure and changed):
            raise StorageBudgetError(
                "Reference graph sidecar budget reached; allow active readers to finish, then retry the rolled-back write"
            )

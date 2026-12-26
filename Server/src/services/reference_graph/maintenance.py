"""Offline graph archival and native spools. Run with ``python -m services.reference_graph.maintenance``."""

import argparse
from contextlib import ExitStack, closing, contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import sqlite3
import stat
import sys
import time
import uuid

from services.reference_graph.storage_budget import (
    ARCHIVE_PENDING,
    LEDGER_BYTES,
    LIVE_PREFIX,
    SIDECARS,
    StorageBudgetError,
    _regular,
    file_lock,
)
from services.reference_graph.store import GraphStore, check_owned_path
from services.reference_graph.workspace import GraphWorkspace


MANIFEST = "archive.json"
MAX_MANIFEST_BYTES = 64 * 1024
_POLICY_RECOVERY = "New Editor scopes may require an explicit policy choice after archival"
_EVIDENCE = (
    "nodes",
    "edges",
    "observations",
    "declarations",
    "rules",
    "sources",
    "graph_snapshots",
    "graph_mutations",
    "graph_runtime_sessions",
    "graph_documents",
)


def _root(path: Path) -> Path:
    path = Path(path)
    if not path.is_absolute() or ".." in path.parts:
        raise ValueError("Maintenance requires an absolute directory without parent traversal")
    path = check_owned_path(path)
    if not path.is_dir():
        raise ValueError("The state directory must already exist")
    return path


def _scope(value: str) -> str:
    if not re.fullmatch(r"[a-f0-9]{64}", value):
        raise ValueError("Select one exact lowercase 64-character scope digest")
    return value + ".sqlite"


def _destination(root: Path, destination: Path) -> Path:
    destination = Path(destination)
    if not destination.is_absolute() or ".." in destination.parts:
        raise ValueError("The archive destination must be an absolute directory")
    check_owned_path(destination)
    if destination == root or root in destination.parents or destination in root.parents:
        raise ValueError("The archive destination must be outside the state directory")
    if not destination.parent.is_dir():
        raise ValueError("The archive destination parent must already exist")
    return destination


def _exact_file(path: Path, *, required: bool = False) -> bool:
    # Detect case aliases on case-sensitive filesystems as well as Windows.
    matches = [
        entry.name
        for entry in path.parent.iterdir()
        if entry.name.casefold() == path.name.casefold()
    ]
    if matches and matches != [path.name]:
        raise ValueError("Ambiguous maintenance filename; preserve the directory")
    _regular(path)
    if required and not path.exists():
        raise ValueError("Required maintenance file is missing; preserve the directory")
    return path.exists()


@contextmanager
def _offline(root: Path, all_servers_stopped: bool):
    if not all_servers_stopped:
        raise ValueError("Confirm all graph servers are stopped with --all-servers-stopped")
    with ExitStack() as stack:
        try:
            _exact_file(root / ".storage.lock")
            stack.enter_context(file_lock(root / ".storage.lock", wait=False))
            for entry in root.iterdir():
                if entry.name.startswith(LIVE_PREFIX):
                    if not re.fullmatch(r"\.graph-live-\d+-[a-f0-9]{32}\.lock", entry.name):
                        raise ValueError("Unknown live ownership file; preserve the directory")
                    # claim_directory registers every new live owner under .storage.lock.
                    # Keep that lock, not a descriptor for every historical process.
                    with file_lock(entry, wait=False):
                        pass
        except (BlockingIOError, StorageBudgetError) as error:
            raise ValueError(
                "A live graph server or maintenance owner still uses this directory"
            ) from error
        yield stack


@contextmanager
def _ledger(root: Path, *, write: bool = False):
    path = root / ".storage.sqlite"
    for suffix in SIDECARS:
        _exact_file(Path(str(path) + suffix), required=not suffix)
    with closing(
        sqlite3.connect(path.as_uri() + ("?mode=rw" if write else "?mode=ro"), uri=True, timeout=0)
    ) as db:
        db.row_factory = sqlite3.Row
        if db.execute("PRAGMA application_id").fetchone()[0] != 0x554D5242 or db.execute(
            "PRAGMA user_version"
        ).fetchone()[0] not in (3, 4):
            raise ValueError("Maintenance requires an owned ledger from an upgraded graph server")
        if write:
            db.execute("PRAGMA synchronous=FULL")
            page_size = db.execute("PRAGMA page_size").fetchone()[0]
            db.execute(f"PRAGMA max_page_count={LEDGER_BYTES // page_size}")
        yield db


def _load(path: Path, *, limit: int = MAX_MANIFEST_BYTES) -> dict:
    _exact_file(path, required=True)
    with path.open("rb") as stream:
        payload = stream.read(limit + 1)
    if len(payload) > limit:
        raise ValueError("Maintenance manifest exceeds its size limit; preserve it")
    result = json.loads(payload)
    if not isinstance(result, dict):
        raise ValueError("Invalid maintenance manifest; preserve it")
    return result


def _sync_directory(path: Path) -> None:
    if os.name != "nt":
        descriptor = os.open(path, os.O_RDONLY)
        try:
            os.fsync(descriptor)
        finally:
            os.close(descriptor)


def _write_new(
    path: Path, value: dict, *, limit: int = MAX_MANIFEST_BYTES, resume_token: str | None = None
) -> None:
    data = json.dumps(value, sort_keys=True, ensure_ascii=True, allow_nan=False).encode("utf-8")
    if len(data) > limit:
        raise ValueError("Maintenance manifest exceeds its size limit")
    _exact_file(path)
    if path.exists():
        raise ValueError("Maintenance metadata already exists; preserve it")
    temporary = path.with_name(path.name + "." + (resume_token or uuid.uuid4().hex) + ".partial")
    offset = 0
    flags = os.O_CREAT | os.O_EXCL
    if resume_token and _exact_file(temporary):
        # A crash may have flushed a prefix of this exact recovery note.
        # Refuse conflicting data before opening the partial for append.
        with temporary.open("rb") as staged:
            prefix = staged.read(limit + 1)
        if not data.startswith(prefix):
            raise ValueError("Archive recovery metadata changed; preserve its partial file")
        offset = len(prefix)
        flags = os.O_APPEND
    descriptor = os.open(temporary, flags | os.O_WRONLY, 0o600)
    try:
        with os.fdopen(descriptor, "wb") as stream:
            stream.write(data[offset:])
            stream.flush()
            os.fsync(stream.fileno())
        os.rename(temporary, path)
        _sync_directory(path.parent)
    finally:
        if resume_token and _exact_file(temporary):
            temporary.unlink()


def _digest(path: Path) -> dict:
    _exact_file(path, required=True)
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        before = os.fstat(stream.fileno())
        if not stat.S_ISREG(before.st_mode) or before.st_nlink != 1:
            raise ValueError("Archive inputs must be unlinked regular files")
        while chunk := stream.read(1024 * 1024):
            digest.update(chunk)
        after = os.fstat(stream.fileno())
    if (before.st_ino, before.st_size, before.st_mtime_ns) != (
        after.st_ino,
        after.st_size,
        after.st_mtime_ns,
    ):
        raise ValueError("Archive input changed during inspection; stop all writers")
    return {"name": path.name, "bytes": before.st_size, "sha256": digest.hexdigest()}


def _verify(path: Path, record: dict) -> None:
    if _digest(path) != record:
        raise ValueError("Archive file does not match its manifest; preserve both copies")


def _database_report(root: Path, name: str, reservation: dict) -> dict:
    path = root / name
    present = [suffix for suffix in SIDECARS if _exact_file(Path(str(path) + suffix))]
    if "" not in present:
        if present:
            raise ValueError("Main file is missing but sidecars remain; preserve the directory")
        return {
            "scope": name[:-7],
            "principal_digest": reservation["owner"],
            "project_digest": reservation["project"],
            "evidence": {},
            "policy": None,
            "reservation_only": True,
            "capacity_bytes": reservation["capacity"],
            "reserved_bytes": reservation["reserved"],
        }
    with closing(sqlite3.connect(path.as_uri() + "?mode=ro", uri=True, timeout=0)) as db:
        db.execute("BEGIN")
        if db.execute("PRAGMA application_id").fetchone()[0] != GraphStore.APPLICATION_ID:
            raise ValueError("The selected database is not owned by the reference graph")
        if db.execute("PRAGMA user_version").fetchone()[0] not in (1, 2, GraphStore.SCHEMA_VERSION):
            raise ValueError("Unsupported graph schema; preserve the database")
        rows = db.execute("SELECT scope FROM graph_meta LIMIT 2").fetchall()
        if rows != [(name[:-7],)]:
            raise ValueError("Stored scope identity does not match the selected file")
        tables = {row[0] for row in db.execute("SELECT name FROM sqlite_master WHERE type='table'")}
        if (
            "graph_worker" in tables
            and db.execute(
                "SELECT 1 FROM graph_worker WHERE expires>? LIMIT 1", (time.time(),)
            ).fetchone()
        ):
            raise ValueError("The selected scope still has a live worker lease; stop it and retry")
        evidence = {
            table: db.execute(f"SELECT count(*) FROM {table}").fetchone()[0]
            for table in _EVIDENCE
            if table in tables
        }
        policy = {"version": 0, "exclusion_count": 0, "pending": False}
        if "graph_state" in tables:
            row = db.execute(
                "SELECT json_extract(value,'$.version'),json_array_length(value,'$.exclude') "
                "FROM graph_state WHERE key='policy'"
            ).fetchone()
            if row:
                if any(type(value) is not int or value < 0 for value in row):
                    raise ValueError("Stored policy summary is invalid; preserve the scope")
                policy.update(version=row[0], exclusion_count=row[1])
            policy["pending"] = GraphWorkspace._policy_pending(db)
    with _ledger(root) as ledger:
        peers = ledger.execute(
            "SELECT name FROM scopes WHERE owner=? AND name<>? AND "
            "(project IS NULL OR ? IS NULL OR project=?)",
            (reservation["owner"], name, reservation["project"], reservation["project"]),
        ).fetchall()
    dependencies = 0
    unknown = 0
    for peer in peers:
        try:
            other = root / _scope(peer[0][:-7])
            for suffix in SIDECARS:
                _exact_file(Path(str(other) + suffix), required=not suffix)
            with closing(sqlite3.connect(other.as_uri() + "?mode=ro", uri=True, timeout=0)) as db:
                if db.execute("PRAGMA application_id").fetchone()[0] != GraphStore.APPLICATION_ID:
                    raise ValueError("Unknown peer")
                dependencies += bool(
                    db.execute(
                        "SELECT 1 FROM graph_state WHERE key='restart_policy_inputs' AND "
                        "json_type(value,?) IS NOT NULL",
                        ("$." + name[:-7],),
                    ).fetchone()
                )
        except (OSError, ValueError, sqlite3.DatabaseError):
            unknown += 1
    policy.update(
        dependent_scopes=dependencies,
        unknown_peer_scopes=unknown,
        recovery=_POLICY_RECOVERY,
    )
    return {
        "scope": name[:-7],
        "principal_digest": reservation["owner"],
        "project_digest": reservation["project"],
        "evidence": evidence,
        "policy": policy,
        "capacity_bytes": reservation["capacity"],
        "reserved_bytes": reservation["reserved"],
    }


def _selection_locks(stack: ExitStack, root: Path, name: str) -> None:
    try:
        stack.enter_context(file_lock(root / (name + ".lock"), wait=False))
        stack.enter_context(file_lock((root / name).with_suffix(".policy.lock"), wait=False))
    except (BlockingIOError, StorageBudgetError) as error:
        raise ValueError("The selected scope has a live writer or policy reader") from error


def list_scopes(
    root: Path, *, all_servers_stopped: bool = False, after: str = "", limit: int = 50
) -> dict:
    root = _root(root)
    if not 1 <= limit <= 100:
        raise ValueError("List limit must be between 1 and 100")
    if after:
        _scope(after)
    with _offline(root, all_servers_stopped), _ledger(root) as db:
        rows = db.execute(
            "SELECT name,owner,project,capacity,reserved FROM scopes WHERE name>? "
            "AND length(name)=71 AND substr(name,65)='.sqlite' "
            "AND substr(name,1,64) NOT GLOB '*[^0-9a-f]*' ORDER BY name LIMIT ?",
            (after + ".sqlite" if after else "", limit + 1),
        ).fetchall()
        scopes = [
            {
                "scope": row["name"][:-7],
                "principal_digest": row["owner"],
                "project_digest": row["project"],
                "reserved_bytes": row["reserved"],
            }
            for row in rows[:limit]
            if re.fullmatch(r"[a-f0-9]{64}\.sqlite", row["name"])
        ]
        return {
            "scopes": scopes,
            "next_after": rows[limit - 1]["name"][:-7] if len(rows) > limit else None,
            "recovery_required": (root / ARCHIVE_PENDING).exists(),
        }


def _require_absent(root, name):
    if any(_exact_file(root / (name + suffix)) for suffix in SIDECARS):
        raise ValueError("A graph file appeared during reservation-only archival; preserve it")


def _validate_manifest(manifest: dict, root: Path, name: str, destination: Path) -> None:
    if (
        not isinstance(manifest, dict)
        or manifest.get("version") != 1
        or manifest.get("root") != str(root)
        or manifest.get("name") != name
        or manifest.get("destination") != str(destination)
    ):
        raise ValueError(
            "Pending archival identity does not match; preserve it and resume its command"
        )
    records = manifest.get("files")
    if not isinstance(records, list) or len(records) > len(SIDECARS):
        raise ValueError("Invalid archive file inventory")
    names = [record.get("name") for record in records if isinstance(record, dict)]
    if (
        len(names) != len(records)
        or any(not isinstance(item, str) for item in names)
        or len(set(names)) != len(names)
        or (names and name not in names)
        or any(item not in [name + suffix for suffix in SIDECARS] for item in names)
    ):
        raise ValueError("Invalid archive filenames; preserve the manifest")
    for record in records:
        if (
            set(record) != {"name", "bytes", "sha256"}
            or type(record["bytes"]) is not int
            or record["bytes"] < 0
            or not isinstance(record["sha256"], str)
            or not re.fullmatch(r"[a-f0-9]{64}", record["sha256"])
        ):
            raise ValueError("Invalid archive checksum metadata")
    reservation = manifest.get("reservation")
    if (
        not isinstance(reservation, dict)
        or set(reservation) != {"owner", "project", "capacity", "reserved"}
        or not isinstance(reservation["owner"], str)
        or not re.fullmatch(r"[a-f0-9]{64}", reservation["owner"])
        or (
            reservation["project"] is not None
            and (
                not isinstance(reservation["project"], str)
                or not re.fullmatch(r"[a-f0-9]{64}", reservation["project"])
            )
        )
        or any(
            type(reservation[key]) is not int or reservation[key] <= 0
            for key in ("capacity", "reserved")
        )
    ):
        raise ValueError("Invalid archive reservation metadata")
    report = manifest.get("report")
    expected = {
        "scope": name[:-7],
        "principal_digest": reservation["owner"],
        "project_digest": reservation["project"],
        "files": records,
        "stored_bytes": sum(record["bytes"] for record in records),
        "capacity_bytes": reservation["capacity"],
        "reserved_bytes": reservation["reserved"],
    }
    if not records:
        if report != {**expected, "evidence": {}, "policy": None, "reservation_only": True}:
            raise ValueError("Invalid reservation-only archive")
        _require_absent(root, name)
        return
    if (
        not isinstance(report, dict)
        or set(report) != set(expected) | {"evidence", "policy"}
        or any(report[key] != value for key, value in expected.items())
    ):
        raise ValueError("Invalid archive inspection metadata")
    evidence, policy = report["evidence"], report["policy"]
    if (
        not isinstance(evidence, dict)
        or not set(evidence) <= set(_EVIDENCE)
        or any(type(value) is not int or value < 0 for value in evidence.values())
        or not isinstance(policy, dict)
        or set(policy)
        != {
            "version",
            "exclusion_count",
            "dependent_scopes",
            "unknown_peer_scopes",
            "pending",
            "recovery",
        }
        or any(
            type(policy[key]) is not int or policy[key] < 0
            for key in ("version", "exclusion_count", "dependent_scopes", "unknown_peer_scopes")
        )
        or type(policy["pending"]) is not bool
        or policy["recovery"] != _POLICY_RECOVERY
    ):
        raise ValueError("Invalid archive evidence or policy summary")


def _copy_file(
    source: Path, destination: Path, record: dict, *, temporary: Path | None = None
) -> None:
    if _exact_file(destination):
        _verify(destination, record)
        return
    _verify(source, record)
    # Both partial paths are reserved by an archive manifest or a recovery note.
    temporary = temporary or destination.with_name(destination.name + ".partial")
    # Never truncate a partial on resume. Recheck its bytes on the same
    # handle before appending the missing tail, also for recovery scratch.
    exists = _exact_file(temporary)
    flags = os.O_RDWR if exists else os.O_CREAT | os.O_EXCL | os.O_RDWR
    with (
        source.open("rb") as source_stream,
        os.fdopen(os.open(temporary, flags, 0o600), "r+b") as target,
    ):
        while staged := target.read(1024 * 1024):
            if source_stream.read(len(staged)) != staged:
                raise ValueError("Archive partial does not match the source; preserve both files")
        target.seek(0, os.SEEK_END)
        while chunk := source_stream.read(1024 * 1024):
            target.write(chunk)
        target.flush()
        os.fsync(target.fileno())
    _verify(temporary, {**record, "name": temporary.name})
    os.rename(temporary, destination)
    _sync_directory(destination.parent)


def _stage_receipt(db: sqlite3.Connection, manifest: dict) -> None:
    db.execute("BEGIN IMMEDIATE")
    name = manifest["name"]
    old = db.execute("SELECT receipt FROM archived_scopes WHERE name=?", (name,)).fetchone()
    encoded = json.dumps(manifest, sort_keys=True, ensure_ascii=True, allow_nan=False)
    row = db.execute(
        "SELECT owner,project,capacity,reserved FROM scopes WHERE name=?", (name,)
    ).fetchone()
    if old:
        if old[0] != encoded or row is not None:
            raise ValueError("Archive receipt conflicts with the ledger; preserve both")
        return
    if row is None or dict(row) != manifest["reservation"]:
        raise ValueError("Scope reservation changed; preserve the pending archive")
    db.execute(
        "INSERT INTO archived_scopes VALUES (?,?,?,?)",
        (name, row["owner"], row["project"], encoded),
    )
    # Stage both B-tree changes. Other connections retain the original quota
    # until the archive is verified and the transaction commits.
    db.execute("DELETE FROM scopes WHERE name=?", (name,))
    if db.execute("SELECT 1 FROM sqlite_master WHERE name='workspace_generations'").fetchone():
        db.execute("DELETE FROM workspace_generations WHERE name=?", (name,))


def _release_reservation(db: sqlite3.Connection) -> None:
    db.commit()


def _recovery_note(path: Path, name: str) -> dict | None:
    if not _exact_file(path):
        return None
    note = _load(path, limit=MAX_MANIFEST_BYTES + 256)
    if (
        set(note) != {"manifest", "scratch", "directory"}
        or not isinstance(note["manifest"], dict)
        or not isinstance(note["manifest"].get("destination"), str)
        or not isinstance(note["scratch"], str)
        or not re.fullmatch(r"[a-f0-9]{32}", note["scratch"])
        or (
            note["directory"] is not None
            and not (
                isinstance(note["directory"], list)
                and len(note["directory"]) == 2
                and all(type(number) is int for number in note["directory"])
            )
        )
    ):
        raise ValueError("Invalid archive recovery note; preserve the directory")
    _validate_manifest(note["manifest"], path.parent, name, Path(note["manifest"]["destination"]))
    return note


def _directory_identity(path: Path) -> list[int] | None:
    if not path.is_dir():
        return None
    info = path.stat()
    return [info.st_dev, info.st_ino]


def _scratch(root: Path, note: dict) -> Path:
    return root / (".archive-restore-" + note["scratch"] + ".partial")


def _verify_partial(source: Path, partial: Path) -> None:
    with source.open("rb") as original, partial.open("rb") as staged:
        while chunk := staged.read(1024 * 1024):
            if original.read(len(chunk)) != chunk:
                raise ValueError("Archive partial does not match the source; preserve both files")


def _verify_resume_destination(
    root: Path, destination: Path, manifest: dict, note: dict | None, *, pending: bool = False
) -> None:
    if not destination.is_dir() or (
        (not pending or note is not None)
        and (
            note is None
            or note["manifest"] != manifest
            or _directory_identity(destination) != note["directory"]
        )
    ):
        raise ValueError(
            "Use a new archive directory; existing destination data is preserved. "
            "If interrupted before publishing the pending file, preserve the directory and choose a vacant path."
        )
    metadata = destination / MANIFEST
    has_manifest = _exact_file(metadata)
    if has_manifest and _load(metadata) != manifest:
        raise ValueError("Archive manifest changed; preserve it")
    for record in manifest["files"]:
        final = destination / record["name"]
        if _exact_file(final):
            _verify(final, record)
        partial = final.with_name(final.name + ".partial")
        if _exact_file(partial):
            if not has_manifest:
                raise ValueError("Unknown archive partial; preserve the directory")
            _verify_partial(final if _exact_file(final) else root / record["name"], partial)


def _verified_scratch(root, destination, manifest, note):
    path = _scratch(root, note)
    if not _exact_file(path):
        return False
    # Recovery copies the missing originals in manifest order. Even when
    # the ledger is writable again, never discard an unidentified partial.
    for record in manifest["files"]:
        if not _exact_file(root / record["name"]):
            _verify_partial(destination / record["name"], path)
            return True
    raise ValueError("Unknown recovery partial; preserve the directory")


def _restore_after_full(
    root: Path, destination: Path, manifest: dict, recovery: Path, note: dict | None
) -> None:
    if not destination.exists() and note is None:
        # Publication stopped before mkdir. There can be no verified copies
        # to restore and no destination identity to reserve for a later run.
        for record in manifest["files"]:
            _verify(root / record["name"], record)
        return
    # Retain the original inventory and destination identity after releasing the
    # directory-wide gate. A killed copy reuses only its recorded private scratch.
    if note is None:
        # This file remains stable until every original is restored. Bind both
        # staging names to its identity so a crash publishing the note itself
        # cannot litter the live directory with fresh metadata on each retry.
        pending = root / ARCHIVE_PENDING
        info = pending.stat()
        token = hashlib.sha256(
            f"{info.st_dev}:{info.st_ino}:{info.st_mtime_ns}:{_digest(pending)['sha256']}".encode()
        ).hexdigest()[:32]
        note = {
            "manifest": manifest,
            "scratch": token,
            "directory": _directory_identity(destination),
        }
        if _exact_file(_scratch(root, note)):
            raise ValueError("Archive recovery scratch path already exists; retry")
        _write_new(recovery, note, limit=MAX_MANIFEST_BYTES + 256, resume_token=token)
    temporary = _scratch(root, note)
    try:
        for record in manifest["files"]:
            _copy_file(
                destination / record["name"], root / record["name"], record, temporary=temporary
            )
    finally:
        if _verified_scratch(root, destination, manifest, note):
            temporary.unlink()


def archive_scope(
    root: Path,
    scope: str,
    destination: Path,
    *,
    all_servers_stopped: bool = False,
    apply: bool = False,
) -> dict:
    """Inspect by default; applying or retrying requires a fully stopped directory."""
    root = _root(root)
    name = _scope(scope)
    destination = _destination(root, destination)
    with _offline(root, all_servers_stopped) as stack:
        _selection_locks(stack, root, name)
        pending = root / ARCHIVE_PENDING
        recovery = root / (".archive-recovery-" + scope + ".json")
        note = _recovery_note(recovery, name)
        _exact_file(pending)
        binding = None
        if pending.exists():
            manifest = _load(pending, limit=MAX_MANIFEST_BYTES + 256)
            if "directory" in manifest:
                binding = manifest.pop("directory")
                if (
                    not isinstance(binding, list)
                    or len(binding) != 2
                    or any(type(n) is not int for n in binding)
                    or _directory_identity(destination) != binding
                ):
                    raise ValueError("Archive destination changed; preserve the pending archive")
        else:
            with _ledger(root) as db:
                archived = db.execute(
                    "SELECT receipt FROM archived_scopes WHERE name=?", (name,)
                ).fetchone()
                row = db.execute(
                    "SELECT owner,project,capacity,reserved FROM scopes WHERE name=?", (name,)
                ).fetchone()
            if archived:
                manifest = json.loads(archived[0])
                _validate_manifest(manifest, root, name, destination)
                for record in manifest["files"]:
                    _verify(destination / record["name"], record)
                return {
                    **manifest["report"],
                    "outcome": "already_archived",
                    "destination": str(destination),
                }
            if row is None or not re.fullmatch(r"[a-f0-9]{64}", row["owner"]):
                raise ValueError(
                    "Select an owned scope reservation; unknown files must be preserved"
                )
            reservation = dict(row)
            if note is not None and note["manifest"].get("destination") == str(destination):
                manifest = note["manifest"]
                _validate_manifest(manifest, root, name, destination)
                records = {record["name"]: record for record in manifest["files"]}
                if reservation != manifest["reservation"]:
                    raise ValueError("Restored reservation changed; use a new archive destination")
                for suffix in SIDECARS:
                    source = root / (name + suffix)
                    if _exact_file(source) != (source.name in records):
                        raise ValueError(
                            "Restored file inventory changed; use a new archive destination"
                        )
                    if source.name in records:
                        _verify(source, records[source.name])
            else:
                report = _database_report(root, name, reservation)
                files = [
                    _digest(root / (name + suffix))
                    for suffix in SIDECARS
                    if (root / (name + suffix)).exists()
                ]
                report.update(files=files, stored_bytes=sum(item["bytes"] for item in files))
                manifest = {
                    "version": 1,
                    "root": str(root),
                    "name": name,
                    "destination": str(destination),
                    "files": files,
                    "reservation": reservation,
                    "report": report,
                }
        _validate_manifest(manifest, root, name, destination)
        if (
            note is not None
            and note["directory"] is not None
            and note["manifest"] == manifest
            and not destination.exists()
        ):
            raise ValueError("Archive destination is missing; preserve the pending archive")
        if (
            pending.exists()
            and binding is None
            and not (note and note["directory"])
            and destination.exists()
        ):
            # Legacy unbound gates can authenticate completed copies but a
            # manifest alone is portable and cannot authorize new writes here.
            if (
                not _exact_file(destination / MANIFEST)
                or _load(destination / MANIFEST) != manifest
                or not all(_exact_file(destination / row["name"]) for row in manifest["files"])
            ):
                raise ValueError(
                    "Cannot verify the original archive destination; preserve it and retry with the path vacant"
                )
        resuming = note is not None and note["manifest"] == manifest
        if pending.exists() and note is not None and not resuming:
            raise ValueError("Archive recovery note conflicts with the pending archive")
        if resuming and note["directory"] is None and not _exact_file(_scratch(root, note)):
            # Older builds could lose the directory binding before mkdir,
            # then stop after deleting originals. Missing files require a
            # gated manifest and a verified copy, never just an existing path.
            if destination.exists():
                _verify_resume_destination(
                    root, destination, manifest, None, pending=pending.exists()
                )
            for record in manifest["files"]:
                source = root / record["name"]
                if _exact_file(source):
                    _verify(source, record)
                elif (
                    pending.exists()
                    and _exact_file(destination / MANIFEST)
                    and _load(destination / MANIFEST) == manifest
                ):
                    _verify(destination / record["name"], record)
                else:
                    raise ValueError("Archive recovery lacks a verified copy")
            if apply:
                recovery.unlink()
            note = None
            resuming = False
        if destination.exists():
            _verify_resume_destination(root, destination, manifest, note, pending=pending.exists())
        if resuming:
            _verified_scratch(root, destination, manifest, note)
        if not apply:
            return {
                **manifest["report"],
                "outcome": "recovery_required" if pending.exists() or resuming else "dry_run",
                "destination": str(destination),
            }
        # The offline lock and this transaction hold the exact receipt allocation
        # through copy verification. A crash rolls it back and leaves v1 pending
        # files resumable. No fresh gate is published if the capped ledger is full.
        db = stack.enter_context(_ledger(root, write=True))
        try:
            _stage_receipt(db, manifest)
        except sqlite3.DatabaseError as error:
            if (getattr(error, "sqlite_errorcode", 0) & 0xFF) != sqlite3.SQLITE_FULL:
                raise
            db.rollback()
            if pending.exists():
                # Older servers removed originals before attempting the receipt.
                # Restore missing files from verified copies before reopening the
                # directory, preserving the archive and the original reservation.
                _restore_after_full(root, destination, manifest, recovery, note)
                pending.unlink()
                _sync_directory(root)
            raise ValueError(
                "Archive receipt exceeds available ledger space; scope files and reservation retained"
            ) from error
        if not pending.exists():
            if note is not None and not resuming:
                if _exact_file(_scratch(root, note)):
                    raise ValueError("A prior recovery still owns its scratch; preserve it")
                recovery.unlink()
                note = None
            if not resuming:
                destination.mkdir(mode=0o700)
            binding = _directory_identity(destination)
            if binding is None:
                raise ValueError("Archive destination is unavailable")
            _write_new(pending, {**manifest, "directory": binding}, limit=MAX_MANIFEST_BYTES + 256)
        elif binding is None:
            # An older gate requires complete verified copies, a vacant path,
            # or an independently bound recovery note.
            if not destination.exists():
                destination.mkdir(mode=0o700)
            binding = _directory_identity(destination)
            if note is None and not (destination / MANIFEST).exists():
                note = {"manifest": manifest, "directory": binding, "scratch": uuid.uuid4().hex}
                _write_new(recovery, note, limit=MAX_MANIFEST_BYTES + 256)
        if binding is None or _directory_identity(destination) != binding:
            raise ValueError("Archive destination changed; preserve the pending archive")
        # Interrupted metadata writes and unknown files are preserved. Only the
        # exact manifest inventory and its named partial copies are ever changed.
        archive_manifest = destination / MANIFEST
        if archive_manifest.exists():
            if _load(archive_manifest) != manifest:
                raise ValueError("Archive manifest changed; preserve it")
        else:
            _write_new(archive_manifest, manifest)
        for record in manifest["files"]:
            _copy_file(root / record["name"], destination / record["name"], record)
        # No original is removed until every archive copy has been verified.
        for record in manifest["files"]:
            _verify(destination / record["name"], record)
        if _directory_identity(destination) != binding:
            raise ValueError("Archive destination changed before retirement")
        # A recovery scratch is tied to the first missing original. Remove
        # verified scratch before deleting any original can change that order.
        if note is not None and _verified_scratch(root, destination, manifest, note):
            _scratch(root, note).unlink()
            _sync_directory(root)
        for record in manifest["files"]:
            source = root / record["name"]
            if _exact_file(source):
                _verify(source, record)
                source.unlink()
                _sync_directory(root)
        if not manifest["files"]:
            _require_absent(root, name)
        _release_reservation(db)
        if note is not None:
            recovery.unlink()
        pending.unlink()
        _sync_directory(root)
        return {**manifest["report"], "outcome": "archived", "destination": str(destination)}


class _Parser(argparse.ArgumentParser):
    def error(self, message):
        raise ValueError(message)


def main(argv: list[str] | None = None) -> int:
    parser = _Parser(description=__doc__)
    parser.add_argument(
        "action",
        choices=(
            "list",
            "inspect",
            "archive",
            "native-list",
            "native-inspect",
            "native-export",
            "native-reclaim",
        ),
    )
    parser.add_argument("--directory", required=True, type=Path)
    parser.add_argument("--scope")
    parser.add_argument("--destination", type=Path)
    parser.add_argument("--all-servers-stopped", action="store_true")
    parser.add_argument("--editor", help="Exact native Editor instance ID (32 lowercase hex)")
    parser.add_argument("--capture", help="Exact native capture ID (64 lowercase hex)")
    parser.add_argument(
        "--all-editors-stopped",
        action="store_true",
        help="Required for legacy export without a producer lease",
    )
    parser.add_argument(
        "--fingerprint",
        default="",
        help="Fresh native inspection fingerprint required for reclamation",
    )
    parser.add_argument(
        "--inspected-at", type=int, default=0, help="Fresh native inspection Unix timestamp"
    )
    parser.add_argument(
        "--apply",
        action="store_true",
        help="Apply the selected archive, export or reclamation; default is preview",
    )
    parser.add_argument("--after", default="")
    parser.add_argument("--limit", type=int, default=50)
    try:
        args = parser.parse_args(argv)
        if args.action.startswith("native-"):
            from services.reference_graph.native_spools import run_command

            result = run_command(args)
        elif args.action == "list":
            if args.apply:
                raise ValueError("--apply is only valid for archive")
            result = list_scopes(
                args.directory,
                all_servers_stopped=args.all_servers_stopped,
                after=args.after,
                limit=args.limit,
            )
        else:
            if not args.scope or args.destination is None:
                raise ValueError("inspect/archive require --scope and --destination")
            if args.action == "inspect" and args.apply:
                raise ValueError("--apply is only valid for archive")
            result = archive_scope(
                args.directory,
                args.scope,
                args.destination,
                all_servers_stopped=args.all_servers_stopped,
                apply=args.apply,
            )
        print(json.dumps({"success": True, **result}, ensure_ascii=True, allow_nan=False))
        return 0
    except (OSError, ValueError, sqlite3.DatabaseError) as error:
        message = (
            str(error)
            if isinstance(error, ValueError)
            else (
                "Filesystem or database operation failed; preserve all files and retry the same offline command"
            )
        )
        print(json.dumps({"success": False, "error": message}, ensure_ascii=True))
        return 1


if __name__ == "__main__":
    sys.exit(main())

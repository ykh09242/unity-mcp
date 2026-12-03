"""Shared immutable evidence for full-graph snapshots; legacy snapshots keep their IDs."""

from dataclasses import asdict, dataclass
import hashlib
import json
import sqlite3
from typing import Final

from services.reference_graph.store import _hash, _json
from services.reference_graph import reclamation
from services.reference_graph.response_budget import MAX_REPLAY_BYTES, PageBudget, bounded_rows


EVIDENCE_FORMAT: Final = 2
LOCAL_SNAPSHOT_VERSION: Final = "v2:local:"


def capture_options(version: str | None) -> dict:
    if version and version.startswith(LOCAL_SNAPSHOT_VERSION):
        return {"include_local_references": True}
    return {}


@dataclass(frozen=True, slots=True)
class SnapshotVersion:
    revision: int
    sources: dict[str, int]
    schema: int

    def key(self, include_local_references: bool) -> str:
        prefix = LOCAL_SNAPSHOT_VERSION if include_local_references else "v2:"
        return prefix + _hash((EVIDENCE_FORMAT, asdict(self)))

    @property
    def seed(self) -> str:
        return _hash((EVIDENCE_FORMAT, self.sources))


def initialize(connection: sqlite3.Connection) -> None:
    # Empty auxiliary tables avoid a history-wide migration. Mutation incident
    # snapshots are partial graphs and must never enter the full-graph index.
    for statement in (
        "CREATE TABLE IF NOT EXISTS graph_snapshot_refs(snapshot TEXT PRIMARY KEY,backing TEXT NOT NULL,version TEXT NOT NULL,digest TEXT NOT NULL)",
        "CREATE INDEX IF NOT EXISTS graph_snapshot_refs_backing ON graph_snapshot_refs(backing)",
        "CREATE TABLE IF NOT EXISTS graph_snapshot_contents(digest TEXT PRIMARY KEY,backing TEXT NOT NULL)",
        "CREATE TABLE IF NOT EXISTS graph_snapshot_versions(version TEXT PRIMARY KEY,backing TEXT NOT NULL)",
        "CREATE TABLE IF NOT EXISTS graph_snapshot_local_backings(backing TEXT PRIMARY KEY,checked INTEGER NOT NULL)",
        "CREATE TABLE IF NOT EXISTS graph_snapshot_logical(snapshot TEXT NOT NULL,identity TEXT NOT NULL,representative TEXT NOT NULL,count INTEGER NOT NULL,PRIMARY KEY(snapshot,identity))",
        "CREATE INDEX IF NOT EXISTS graph_snapshot_contents_backing ON graph_snapshot_contents(backing)",
        "CREATE INDEX IF NOT EXISTS graph_snapshot_versions_backing ON graph_snapshot_versions(backing)",
    ):
        connection.execute(statement)


def logical_identity(edge: dict | None) -> str | None:
    if (
        not edge
        or edge["provider"] != "code"
        or edge["kind"]
        not in (
            "serialized_object_reference",
            "serialized_guid_field",
            "serialized_local_reference",
        )
        or not edge.get("source_file_id")
        or not edge.get("source_field_path")
    ):
        return None
    return _hash(
        (
            edge["owner"],
            edge["source_file_id"],
            edge["source_field_path"],
            edge["kind"],
            edge["target"],
            edge.get("target_file_id"),
            edge.get("subobject"),
            edge.get("subobject_guid"),
        )
    )


def logical_difference(connection, own, other, identity, edge_id) -> int:
    # Only the representative emits a count. Every lookup seeks the primary key,
    # including for a field with many duplicate occurrences spread across pages.
    row = connection.execute(
        "SELECT a.count-coalesce(b.count,0) FROM graph_snapshot_logical a "
        "LEFT JOIN graph_snapshot_logical b ON b.snapshot=? AND b.identity=a.identity "
        "WHERE a.snapshot=? AND a.identity=? AND a.representative=?",
        (other, own, identity, edge_id),
    ).fetchone()
    return max(0, row[0]) if row else 0


def initialize_history(connection: sqlite3.Connection) -> None:
    columns = {row[1] for row in connection.execute("PRAGMA table_info(graph_snapshots)")}
    if "visibility" not in columns:
        connection.execute(
            "ALTER TABLE graph_snapshots ADD COLUMN visibility TEXT NOT NULL DEFAULT 'user'"
        )
    connection.execute(
        "UPDATE graph_snapshots SET visibility='abandoned' WHERE id IN "
        "(SELECT id FROM graph_queries WHERE abandoned=1)"
    )
    if connection.execute(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name='graph_mutations'"
    ).fetchone():
        for column in ("before_snapshot", "after_snapshot"):
            connection.execute(
                f"UPDATE graph_snapshots SET visibility='mutation' WHERE id IN "
                f"(SELECT {column} FROM graph_mutations WHERE {column} IS NOT NULL)"
            )
    connection.execute(
        "CREATE INDEX IF NOT EXISTS graph_saved_snapshots ON graph_snapshots(id) "
        "WHERE state='ready' AND visibility='user'"
    )


def begin(
    connection: sqlite3.Connection,
    identity: str,
    version: SnapshotVersion,
    *,
    include_local_references: bool = False,
) -> None:
    key = version.key(include_local_references)
    row = connection.execute(
        "SELECT backing FROM graph_snapshot_versions v WHERE version=? AND NOT EXISTS (SELECT 1 FROM graph_reclamation r WHERE r.kind='snapshot' AND r.identity=v.backing)",
        (key,),
    ).fetchone()
    connection.execute(
        "INSERT INTO graph_snapshot_refs VALUES (?,?,?,?)",
        (identity, row[0] if row else identity, key, version.seed),
    )
    if row is None:
        # Only full captures started under this format can establish the proof.
        # A legacy, interrupted or mutation snapshot has no marker by default.
        connection.execute("INSERT INTO graph_snapshot_local_backings VALUES (?,0)", (identity,))


def backing(connection: sqlite3.Connection, identity: str) -> str:
    row = connection.execute(
        "SELECT backing FROM graph_snapshot_refs WHERE snapshot=?", (identity,)
    ).fetchone()
    return row[0] if row else identity


def local_backing(connection: sqlite3.Connection, identity: str, captured: int) -> bool:
    return (
        connection.execute(
            "SELECT 1 FROM graph_snapshot_local_backings WHERE backing=? AND checked=?",
            (identity, captured),
        ).fetchone()
        is not None
    )


def append(connection: sqlite3.Connection, identity: str, edges: list[dict]) -> None:
    row = connection.execute(
        "SELECT backing,digest FROM graph_snapshot_refs WHERE snapshot=?", (identity,)
    ).fetchone()
    if row is not None and row[0] != identity:
        return
    # Keep the proof only for known built-in evidence that needs no per-row
    # authorization. A single protected edge on any page invalidates it.
    if any(
        edge["provider"] not in ("unity", "code")
        and not (
            edge["provider"] == "manual"
            and not edge["owner"].startswith("external:")
            and not edge["target"].startswith("external:")
        )
        for edge in edges
    ):
        connection.execute("DELETE FROM graph_snapshot_local_backings WHERE backing=?", (identity,))
    elif edges:
        connection.execute(
            "UPDATE graph_snapshot_local_backings SET checked=checked+? WHERE backing=?",
            (len(edges), identity),
        )
    # Legacy interrupted captures retain their original identity backing.
    digest = row[1] if row else ""
    for edge in edges:
        payload = _json(edge)
        connection.execute(
            "INSERT INTO graph_snapshot_edges VALUES (?,?,?)", (identity, edge["id"], payload)
        )
        if key := logical_identity(edge):
            connection.execute(
                "INSERT INTO graph_snapshot_logical VALUES (?,?,?,1) "
                "ON CONFLICT(snapshot,identity) DO UPDATE SET count=count+1",
                (identity, key, edge["id"]),
            )
        if digest:
            digest = hashlib.sha256(bytes.fromhex(digest) + payload.encode("utf-8")).hexdigest()
    if row is not None:
        connection.execute(
            "UPDATE graph_snapshot_refs SET digest=? WHERE snapshot=?", (digest, identity)
        )


def finish(connection: sqlite3.Connection, identity: str) -> None:
    row = connection.execute(
        "SELECT backing,version,digest FROM graph_snapshot_refs WHERE snapshot=?", (identity,)
    ).fetchone()
    if row is None:
        return
    shared = row[0]
    if shared == identity:
        existing = connection.execute(
            "SELECT backing FROM graph_snapshot_contents c WHERE digest=? AND NOT EXISTS (SELECT 1 FROM graph_reclamation r WHERE r.kind='snapshot' AND r.identity=c.backing)",
            (row[2],),
        ).fetchone()
        if existing:
            shared = existing[0]
            connection.execute(
                "UPDATE graph_snapshot_refs SET backing=? WHERE snapshot=?", (shared, identity)
            )
            # The final work page owns only its page and the alias switch. Retire
            # duplicate evidence atomically; maintenance reclaims it in batches.
            retire(connection, identity)
        else:
            connection.execute(
                "INSERT OR REPLACE INTO graph_snapshot_contents VALUES (?,?)", (row[2], identity)
            )
    connection.execute(
        "INSERT OR REPLACE INTO graph_snapshot_versions VALUES (?,?)", (row[1], shared)
    )


def replay(connection: sqlite3.Connection, result: dict) -> dict:
    if "_snapshot_after" not in result:
        return result
    after, count = result.pop("_snapshot_after"), result.pop("_snapshot_count")
    budget, edges = PageBudget(max_bytes=MAX_REPLAY_BYTES), []
    for row in bounded_rows(
        connection,
        "SELECT payload FROM graph_snapshot_edges WHERE snapshot=? AND id>? ORDER BY id LIMIT ?",
        (backing(connection, result["snapshot"]["id"]), after, count),
        max_bytes=MAX_REPLAY_BYTES,
    ):
        # Replay cannot shorten a previously delivered page or advance its cursor.
        budget.require(row)
        edges.append(json.loads(row["payload"]))
    result["edges"] = edges
    return result


def retire(connection: sqlite3.Connection, shared: str) -> None:
    """Stop advertising backing before any of its evidence is reclaimed."""
    connection.execute("DELETE FROM graph_snapshot_local_backings WHERE backing=?", (shared,))
    reclamation.enqueue(connection, "snapshot", shared)


def discard(connection: sqlite3.Connection, identity: str) -> bool:
    shared = backing(connection, identity)
    connection.execute("DELETE FROM graph_snapshot_refs WHERE snapshot=?", (identity,))
    if not connection.execute(
        "SELECT 1 FROM graph_snapshot_refs WHERE backing=? LIMIT 1", (shared,)
    ).fetchone():
        retire(connection, shared)
    return connection.execute("DELETE FROM graph_snapshots WHERE id=?", (identity,)).rowcount > 0

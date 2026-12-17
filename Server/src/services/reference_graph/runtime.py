"""Scoped, durable runtime observations. No event-count or session-age limit."""

from __future__ import annotations

import json
import re
import secrets
import time
import uuid

from services.reference_graph.queries import GraphQueries
from services.reference_graph import reclamation
from services.reference_graph.response_budget import PageBudget, bounded_rows
from services.reference_graph.store import (
    Edge,
    InvalidGraphRequest,
    Observation,
    RevisionConflict,
    _json,
    check_graph_work,
)


def initialize_bindings(connection) -> None:
    """Migrate only minimal acquisition identities; event payloads remain immutable."""
    connection.execute(
        "CREATE TABLE IF NOT EXISTS graph_runtime_bindings(session TEXT NOT NULL,handle TEXT NOT NULL,scheme TEXT NOT NULL,key TEXT NOT NULL,owner_path TEXT NOT NULL,target_path TEXT NOT NULL,PRIMARY KEY(session,handle,scheme,key,owner_path,target_path))"
    )
    if connection.execute("SELECT version FROM graph_runtime_schema").fetchone()[0] < 2:
        connection.execute(
            "INSERT OR IGNORE INTO graph_runtime_bindings SELECT session,json_extract(payload,'$.handle'),COALESCE(json_extract(payload,'$.scheme'),''),COALESCE(json_extract(payload,'$.key'),''),COALESCE(json_extract(payload,'$.owner_path'),''),COALESCE(json_extract(payload,'$.target_path'),'') FROM graph_runtime_events WHERE session IN (SELECT id FROM graph_runtime_sessions) AND json_extract(payload,'$.kind')='acquire' AND COALESCE(json_extract(payload,'$.handle'),'')<>''"
        )
        connection.execute("UPDATE graph_runtime_schema SET version=2")


def initialize_retirement(connection) -> None:
    """Add indexed provider reclamation without copying or rewriting saved events."""
    reclamation.initialize(connection)
    # Older v3/v4 stores used (provider,id), making a single-owner publish scan
    # every edge of that provider. Check the shape in both writable open paths.
    columns = [row[2] for row in connection.execute("PRAGMA index_info(edges_provider)")]
    if columns != ["provider", "owner"]:
        connection.execute("DROP INDEX IF EXISTS edges_provider")
        connection.execute("CREATE INDEX edges_provider ON edges(provider,owner)")
    if connection.execute("SELECT version FROM graph_runtime_schema").fetchone()[0] < 3:
        for statement in (
            "CREATE INDEX IF NOT EXISTS observations_provider ON observations(provider,owner)",
            "CREATE INDEX IF NOT EXISTS evidence_context_provider ON evidence_context(provider,owner)",
        ):
            connection.execute(statement)
        connection.execute("UPDATE graph_runtime_schema SET version=3")


def initialize_guid_bindings(connection) -> None:
    """A resolved target remains bound to its handle across renames and releases."""
    if connection.execute("SELECT version FROM graph_runtime_schema").fetchone()[0] >= 4:
        return
    connection.execute(
        "INSERT OR IGNORE INTO graph_runtime_bindings "
        "SELECT session,json_extract(payload,'$.handle'),'guid',json_extract(payload,'$.target_guid'),'','' "
        "FROM graph_runtime_events WHERE session IN (SELECT id FROM graph_runtime_sessions) AND json_extract(payload,'$.kind')='acquire' "
        "AND COALESCE(json_extract(payload,'$.handle'),'')<>'' "
        "AND length(json_extract(payload,'$.target_guid'))=32"
    )
    connection.execute("UPDATE graph_runtime_schema SET version=4")


# A deleted, formerly ignored GUID has no path in the live catalog. Its
# exclusion still applies to historical evidence until actual readmission.
BINDING_ROWS = (
    "SELECT b.*,x.id AS excluded_guid FROM graph_runtime_bindings b "
    "LEFT JOIN graph_excluded_nodes x ON b.scheme='guid' AND x.id='asset:'||lower(b.key) "
)


def target_guids(row):
    if not isinstance(row, dict):
        return
    for key in (row.get("target_guid"), row.get("key") if row.get("scheme") == "guid" else None):
        if isinstance(key, str) and re.fullmatch(r"[a-fA-F0-9]{32}", key):
            yield key.lower()


def excluded_targets(connection, rows):
    guids = {guid for row in rows for guid in target_guids(row)}
    if not guids:
        return set()
    return {
        row[0]
        for row in connection.execute(
            "SELECT j.value FROM json_each(?) j JOIN graph_excluded_nodes x ON x.id='asset:'||j.value",
            (_json(list(guids)),),
        )
    }


def blocked_bindings(connection, identity, handles, admission, catalog):
    """Stream one indexed page lookup; retain only blocked handle IDs, not whole histories."""
    result = set()
    for row in connection.execute(
        BINDING_ROWS + "WHERE b.session=? AND b.handle IN (SELECT value FROM json_each(?))",
        (identity, _json(list(set(handles)))),
    ):
        if row["handle"] not in result and not runtime_admitted(dict(row), admission, catalog):
            result.add(row["handle"])
    return result


def runtime_admitted(row, admission, catalog) -> bool:
    """One current policy predicate for events, graph evidence and acquisition bindings."""
    if row.get("excluded_guid"):
        return False
    for name in ("owner_path", "target_path"):
        path = row.get(name, "")
        if path and (
            not isinstance(path, str)
            or not path.startswith(("Assets/", "Packages/"))
            or "\\" in path
            or any(not part or part.startswith(".") for part in path.split("/"))
            or not admission(path)
        ):
            return False
    if (
        row.get("target_guid")
        and catalog is not None
        and catalog.resolve_detail("guid", row["target_guid"])[1] == "excluded"
    ):
        return False
    return not (
        row.get("key")
        and catalog is not None
        and catalog.resolve_detail(row.get("scheme", ""), row["key"])[1] == "excluded"
    )


class RuntimeObservations:
    def __init__(self, workspace):
        self.workspace, self.store = workspace, workspace.store
        with self.store._connect(write=True) as connection:
            connection.execute(
                "CREATE TABLE IF NOT EXISTS graph_runtime_schema(version INTEGER NOT NULL)"
            )
            row = connection.execute("SELECT version FROM graph_runtime_schema").fetchone()
            if row is not None and row[0] not in (1, 2, 3, 4):
                raise ValueError("Unsupported runtime observation schema")
            if row is None:
                for sql in (
                    "CREATE TABLE graph_runtime_sessions(id TEXT PRIMARY KEY,token TEXT NOT NULL,state TEXT NOT NULL,offset INTEGER NOT NULL,metadata TEXT NOT NULL,created REAL NOT NULL,accepted INTEGER NOT NULL DEFAULT 0,sequence INTEGER NOT NULL DEFAULT 0)",
                    "CREATE TABLE graph_runtime_events(session TEXT NOT NULL,sequence INTEGER NOT NULL,payload TEXT NOT NULL,PRIMARY KEY(session,sequence))",
                    "CREATE TABLE graph_runtime_handles(session TEXT NOT NULL,handle TEXT NOT NULL,acquired INTEGER NOT NULL,released INTEGER NOT NULL,unmatched INTEGER NOT NULL,owner_path TEXT NOT NULL,target_path TEXT NOT NULL,PRIMARY KEY(session,handle))",
                ):
                    connection.execute(sql)
                connection.execute("INSERT INTO graph_runtime_schema VALUES (1)")
            initialize_bindings(connection)
            initialize_retirement(connection)
            initialize_guid_bindings(connection)
            connection.execute(
                "CREATE TABLE IF NOT EXISTS graph_runtime_blocked_handles(session TEXT NOT NULL,handle TEXT NOT NULL,PRIMARY KEY(session,handle))"
            )

    @staticmethod
    def _session(connection, identity, *, missing_ok=False):
        row = connection.execute(
            "SELECT * FROM graph_runtime_sessions WHERE id=?", (identity,)
        ).fetchone()
        if row is None and not missing_ok:
            raise InvalidGraphRequest("Unknown runtime capture in this scope")
        return row

    def _check_admission(self, connection, expected):
        current = self.workspace._delivery_fence(connection)
        # Runtime evidence itself may advance the graph revision. Only the
        # policy and the admission generation must survive the native await.
        if expected is not None and (not current[2] or current[1:] != expected[1:]):
            raise RevisionConflict("Graph admission changed during runtime collection")

    def begin(self, *, expected=None):
        identity = uuid.uuid4().hex
        with self.store._connect(write=True) as connection:
            self._check_admission(connection, expected)
            connection.execute(
                "INSERT INTO graph_runtime_sessions(id,token,state,offset,metadata,created) VALUES (?,?,'starting',0,'{}',?)",
                (identity, secrets.token_hex(32), time.time()),
            )
            connection.execute("INSERT INTO sources VALUES (?,1,1,'{}')", ("runtime:" + identity,))
        return self.status(identity)

    def native(self, identity, *, missing_ok=False):
        with self.store._connect() as connection:
            row = self._session(connection, identity, missing_ok=missing_ok)
            return {"token": row["token"], "offset": row["offset"]} if row is not None else None

    def sessions(self, *, after="", limit=100):
        GraphQueries._page_size(limit)
        if not isinstance(after, str):
            raise InvalidGraphRequest("Capture cursor must be a string")
        with self.store._connect() as connection:
            rows = [
                dict(row)
                for row in connection.execute(
                    "SELECT id,state,created FROM graph_runtime_sessions WHERE id>? ORDER BY id LIMIT ?",
                    (after, limit + 1),
                )
            ]
        return {
            "captures": rows[:limit],
            "next_after": rows[limit - 1]["id"] if len(rows) > limit else None,
        }

    def status(self, identity):
        with self.store._connect() as connection:
            row = self._session(connection, identity)
            count = row["accepted"]
            return {
                "id": identity,
                "state": row["state"],
                "events": count,
                "offset": row["offset"],
                "metadata": json.loads(row["metadata"]),
                "coverage": "explicit_instrumentation; historical_runtime_observations; not_unused_or_leak_proof",
            }

    def admitted(self, row, admission=None, catalog=None):
        admission = admission or self.workspace.admission()
        return runtime_admitted(row, admission, catalog)

    def ingest(self, identity, after, page, *, expected=None):
        events = page.get("events")
        if (
            not isinstance(events, list)
            or len(events) > 1000
            or type(page.get("next_offset")) is not int
            or page["next_offset"] < after
        ):
            raise ValueError("Invalid native runtime page")
        metadata = {
            key: page[key]
            for key in (
                "build",
                "runtime_session",
                "playing",
                "error",
                "count",
                "stop_reason",
                "max_capture_bytes",
                "max_total_bytes",
                "max_record_bytes",
                "max_capture_count",
                "pending_count",
                "pending_bytes",
                "storage_waiting",
                "unwritten_count",
            )
            if key in page
        }
        with self.store._connect(write=True) as connection, self.workspace._key_cache_lock:
            self._check_admission(connection, expected)
            session = self._session(connection, identity)
            previous = json.loads(session["metadata"])
            if previous and any(
                previous.get(key) != metadata.get(key)
                for key in ("build", "runtime_session", "playing")
            ):
                raise RevisionConflict("Runtime capture identity changed; start a separate capture")
            # A final native state can precede its last page of queued events.
            # Continue importing those rows without reopening the session.
            state = page.get("state", "unknown")
            if session["state"] not in ("starting", "active", "finishing", "unknown"):
                state = session["state"]
                metadata = previous
            elif session["state"] == "finishing" and state in ("starting", "active", "unknown"):
                state, metadata = session["state"], previous
            if session["offset"] != after:
                if session["offset"] != page["next_offset"]:
                    raise RevisionConflict("Runtime ingestion cursor changed")
                # A peer imported this page, but the matching stop response may
                # be our first evidence of termination. Never replay its rows.
                events = []
            provider = "runtime:" + identity
            accepted, sequence = session["accepted"], session["sequence"]
            admission = self.workspace._admission(connection)
            catalog = self.workspace.key_admission(connection) if events else None
            hidden = excluded_targets(connection, events)
            blocked = blocked_bindings(
                connection,
                identity,
                (
                    row.get("handle", "")
                    for row in events
                    if isinstance(row, dict) and isinstance(row.get("handle", ""), str)
                ),
                admission,
                catalog,
            )
            for row in events:
                if (
                    not isinstance(row, dict)
                    or type(row.get("sequence")) is not int
                    or row["sequence"] != sequence + 1
                    or row.get("kind") not in {"load", "acquire", "release"}
                ):
                    raise ValueError("Invalid runtime observation")
                sequence = row["sequence"]
                if not all(
                    isinstance(row.get(key, ""), str)
                    for key in (
                        "scheme",
                        "key",
                        "handle",
                        "owner_path",
                        "target_path",
                        "target_guid",
                    )
                ):
                    raise ValueError("Runtime observation fields must be strings")
                handle = row.get("handle", "")
                if (
                    row["kind"] == "release"
                    and handle
                    and connection.execute(
                        "SELECT 1 FROM graph_runtime_blocked_handles WHERE session=? AND handle=?",
                        (identity, handle),
                    ).fetchone()
                ):
                    continue
                if not hidden.isdisjoint(target_guids(row)) or not self.admitted(
                    row, admission, catalog
                ):
                    if handle:
                        connection.execute(
                            "INSERT OR IGNORE INTO graph_runtime_blocked_handles VALUES (?,?)",
                            (identity, handle),
                        )
                    continue
                if row["kind"] == "acquire" and handle:
                    connection.execute(
                        "DELETE FROM graph_runtime_blocked_handles WHERE session=? AND handle=?",
                        (identity, handle),
                    )
                    connection.execute(
                        "INSERT OR IGNORE INTO graph_runtime_bindings VALUES (?,?,?,?,?,?)",
                        (
                            identity,
                            handle,
                            row.get("scheme", ""),
                            row.get("key", ""),
                            row.get("owner_path", ""),
                            row.get("target_path", ""),
                        ),
                    )
                    if len(row.get("target_guid", "")) == 32:
                        connection.execute(
                            "INSERT OR IGNORE INTO graph_runtime_bindings VALUES (?,?,'guid',?,'','')",
                            (identity, handle, row["target_guid"]),
                        )
                inserted = connection.execute(
                    "INSERT OR IGNORE INTO graph_runtime_events VALUES (?,?,?)",
                    (identity, row["sequence"], _json(row)),
                ).rowcount
                if not inserted:
                    continue
                accepted += 1
                self._handle(connection, identity, row)
                owner = provider + ":" + str(row["sequence"])
                context = {
                    "capture": identity,
                    "runtime_session": metadata.get("runtime_session"),
                    "build": metadata.get("build"),
                    "path": row.get("owner_path", ""),
                    "target_path": row.get("target_path", ""),
                    "sequence": row["sequence"],
                    "historical_runtime": True,
                }
                generation = self.store._observe(
                    connection,
                    Observation(
                        owner,
                        provider,
                        _json(row),
                        path=row.get("owner_path", ""),
                        kind="runtime_observation",
                        provenance=context,
                    ),
                )
                guid = row.get("target_guid", "")
                resolved = bool(re.fullmatch(r"[a-f0-9]{32}", guid)) and bool(
                    row.get("target_path")
                )
                target = (
                    "asset:" + guid
                    if resolved
                    else "runtime-key:" + identity + ":" + str(row["sequence"])
                )
                self.store._insert_edge(
                    connection,
                    owner,
                    provider,
                    Edge(
                        target,
                        "runtime_" + row["kind"],
                        key=row.get("key", ""),
                        confidence="runtime_observed" if resolved else "runtime_unresolved",
                        evidence=_json(
                            {
                                "scheme": row.get("scheme", ""),
                                "handle": row.get("handle", ""),
                                "sequence": row["sequence"],
                            }
                        ),
                    ),
                )
                connection.execute(
                    "UPDATE observations SET state='ready' WHERE owner=? AND provider=?",
                    (owner, provider),
                )
                self.store._publish_context(connection, owner, provider, generation)
                if handle in blocked:
                    connection.execute(
                        "INSERT OR REPLACE INTO graph_excluded_nodes VALUES (?,'')", (owner,)
                    )
                    connection.execute("DELETE FROM nodes WHERE id=?", (owner,))
            connection.execute(
                "UPDATE graph_runtime_sessions SET state=?,offset=?,metadata=?,accepted=?,sequence=? WHERE id=?",
                (
                    state,
                    page["next_offset"],
                    _json(metadata),
                    accepted,
                    sequence,
                    identity,
                ),
            )
        return self.status(identity)

    @staticmethod
    def _handle(connection, identity, row):
        handle, kind = row.get("handle"), row["kind"]
        if not handle or kind not in {"acquire", "release"}:
            return
        connection.execute(
            "INSERT OR IGNORE INTO graph_runtime_handles VALUES (?,?,0,0,0,'','')",
            (identity, handle),
        )
        if kind == "acquire":
            connection.execute(
                "UPDATE graph_runtime_handles SET acquired=acquired+1,owner_path=?,target_path=? WHERE session=? AND handle=?",
                (row.get("owner_path", ""), row.get("target_path", ""), identity, handle),
            )
        else:
            connection.execute(
                "UPDATE graph_runtime_handles SET unmatched=unmatched+CASE WHEN released>=acquired THEN 1 ELSE 0 END,released=released+1 WHERE session=? AND handle=?",
                (identity, handle),
            )

    def events(self, identity, *, after=0, limit=100):
        GraphQueries._page_size(limit)
        if type(after) is not int or after < 0:
            raise InvalidGraphRequest("Runtime event cursor must be nonnegative")
        with self.store._connect() as connection, self.workspace._key_cache_lock:
            self._session(connection, identity)
            rows, budget, more = [], PageBudget(), False
            records = bounded_rows(
                connection,
                "SELECT payload FROM graph_runtime_events WHERE session=? AND sequence>? ORDER BY sequence LIMIT ?",
                (identity, after, limit + 1),
            )
            for record in records:
                if len(rows) == limit or not budget.admit(record):
                    more = True
                    break
                rows.append(json.loads(record["payload"]))
            records.close()
            if not rows:
                return {"events": [], "next_after": None}
            admission = self.workspace._admission(connection)
            catalog = self.workspace.key_admission(connection)
            blocked = blocked_bindings(
                connection, identity, (row.get("handle", "") for row in rows), admission, catalog
            )
            hidden = excluded_targets(connection, rows)
            for row in rows:
                if (
                    not hidden.isdisjoint(target_guids(row))
                    or not self.admitted(row, admission, catalog)
                    or row.get("handle", "") in blocked
                ):
                    raise RevisionConflict(
                        "Runtime observation is excluded by the current collection policy"
                    )
        return {
            "events": rows,
            "next_after": rows[-1]["sequence"] if more else None,
        }

    def handles(self, identity, *, after="", limit=100):
        GraphQueries._page_size(limit)
        if not isinstance(after, str):
            raise InvalidGraphRequest("Handle cursor must be a string")
        with self.store._connect() as connection, self.workspace._key_cache_lock:
            self._session(connection, identity)
            rows = [
                dict(row)
                for row in connection.execute(
                    "SELECT handle,acquired,released,acquired-released AS balance,unmatched AS unmatched_releases,owner_path,target_path FROM graph_runtime_handles WHERE session=? AND handle>? ORDER BY handle LIMIT ?",
                    (identity, after, limit + 1),
                )
            ]
            more = len(rows) > limit
            rows = rows[:limit]
            if not rows:
                return {"handles": [], "next_after": None, "not_a_leak_proof": True}
            admission = self.workspace._admission(connection)
            catalog = self.workspace.key_admission(connection)
            blocked = blocked_bindings(
                connection, identity, (row["handle"] for row in rows), admission, catalog
            )
        for row in rows:
            if not self.admitted(row, admission, catalog) or row["handle"] in blocked:
                raise RevisionConflict(
                    "Runtime handle is excluded by the current collection policy"
                )
            row.pop("owner_path")
            row.pop("target_path")
        return {
            "handles": rows,
            "next_after": rows[-1]["handle"] if more else None,
            "not_a_leak_proof": True,
        }

    def release(self, identity):
        # Retirement is constant-sized. Source joins hide retained evidence and
        # invalidate history before maintenance deletes any physical backing.
        check_graph_work()
        with self.store._connect(write=True) as connection:
            if self._session(connection, identity, missing_ok=True) is None:
                return True
            connection.execute("DELETE FROM sources WHERE provider=?", ("runtime:" + identity,))
            connection.execute("DELETE FROM graph_runtime_sessions WHERE id=?", (identity,))
            reclamation.enqueue(connection, "runtime", identity)
            self.store._bump(connection)
            check_graph_work()
        return True

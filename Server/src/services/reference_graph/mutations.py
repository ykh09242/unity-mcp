"""Durable mutation receipts, independent of request and worker lifetimes.

A receipt observes imported evidence; it never turns an uncertain write into a
confirmed write. Large batches append target pages and retain their state on disk.
"""

from __future__ import annotations

from contextlib import ExitStack
from itertools import islice
import json
import re
import uuid
import time

from services.reference_graph import mutation_capture, reclamation, snapshot_storage
from services.reference_graph.queries import GraphQueries
from services.reference_graph.store import InvalidGraphRequest, RevisionConflict, _json


class MutationReceipts:
    def __init__(self, workspace, *, initialize=True, defer_recovery=False):
        self.workspace = workspace
        self.store = workspace.store
        self.queries = workspace.queries()
        if not initialize:
            return
        with self.store._connect() as reader:
            ready = (
                reader.execute(
                    "SELECT count(*) FROM sqlite_master WHERE name IN ("
                    "'graph_mutations_schema','graph_automatic_receipts','graph_receipts_expiry',"
                    "'graph_mutation_batches','graph_mutation_stage','graph_mutation_append',"
                    "'graph_mutation_append_stage','graph_mutation_repairs','graph_mutation_counts')"
                ).fetchone()[0]
                == 9
                and reader.execute("SELECT version FROM graph_mutations_schema").fetchone()[0] == 3
            )
        if ready:
            if not defer_recovery:
                mutation_capture.recover_on_open(self.workspace)
            return
        with self.store._connect(write=True) as connection:
            connection.execute(
                "CREATE TABLE IF NOT EXISTS graph_mutations_schema(version INTEGER NOT NULL)"
            )
            row = connection.execute("SELECT version FROM graph_mutations_schema").fetchone()
            if row and row[0] not in (1, 2, 3):
                raise ValueError("Unsupported mutation receipt schema")
            if row is None:
                for statement in (
                    "CREATE TABLE graph_mutations(id TEXT PRIMARY KEY,state TEXT NOT NULL,outcome TEXT NOT NULL,outcome_source TEXT NOT NULL,baseline TEXT NOT NULL,checkpoint TEXT NOT NULL,before_snapshot TEXT NOT NULL,after_snapshot TEXT,checked TEXT,created REAL NOT NULL)",
                    "CREATE TABLE graph_mutation_targets(receipt TEXT NOT NULL,path TEXT NOT NULL,probe TEXT NOT NULL,PRIMARY KEY(receipt,path))",
                    "CREATE TABLE graph_mutation_owners(receipt TEXT NOT NULL,owner TEXT NOT NULL,PRIMARY KEY(receipt,owner))",
                    "CREATE TABLE graph_mutation_events(receipt TEXT NOT NULL,path TEXT NOT NULL,payload TEXT NOT NULL,PRIMARY KEY(receipt,path))",
                    "CREATE TABLE graph_mutation_validation(receipt TEXT PRIMARY KEY,checkpoint TEXT NOT NULL,after_path TEXT NOT NULL)",
                ):
                    connection.execute(statement)
                connection.execute("INSERT INTO graph_mutations_schema VALUES (1)")
            mutation_capture.initialize(connection)
            if row is None or row[0] < 3:
                connection.execute(
                    "CREATE TABLE graph_mutation_counts(receipt TEXT PRIMARY KEY, targets INTEGER NOT NULL)"
                )
                # Only committed batches are members. Private, interrupted
                # stages must never contribute to the published count.
                connection.execute(
                    "INSERT INTO graph_mutation_counts SELECT m.id,(SELECT count(*) FROM graph_mutation_targets t WHERE t.receipt=m.id) + COALESCE((SELECT SUM((SELECT count(*) FROM graph_mutation_targets t WHERE t.receipt=b.batch)) FROM graph_mutation_batches b WHERE b.receipt=m.id),0) FROM graph_mutations m"
                )
                connection.execute("UPDATE graph_mutations_schema SET version=3")
        mutation_capture.recover_on_open(self.workspace)

    @staticmethod
    def paths(paths):
        if not isinstance(paths, list) or not 1 <= len(paths) <= 1000:
            raise InvalidGraphRequest(
                "Supply 1-1000 paths per page; append more pages before dispatch"
            )
        for path in paths:
            if (
                not isinstance(path, str)
                or not path.startswith(("Assets/", "Packages/"))
                or "\\" in path
                or ":" in path
                or any(ord(character) < 32 for character in path)
                or any(not part or part.startswith(".") for part in path.split("/"))
            ):
                raise InvalidGraphRequest("Mutation targets require admitted, relative asset paths")
        if len(set(paths)) != len(paths):
            raise InvalidGraphRequest("A target page cannot contain duplicate paths")

    @staticmethod
    def _row(connection, identity):
        row = connection.execute("SELECT * FROM graph_mutations WHERE id=?", (identity,)).fetchone()
        if row is None:
            raise InvalidGraphRequest("Unknown or released mutation receipt in this scope")
        return row

    def resolve_guids(self, guids):
        if (
            not isinstance(guids, list)
            or not 1 <= len(guids) <= 1000
            or any(
                not isinstance(guid, str) or re.fullmatch(r"[a-f0-9]{32}", guid) is None
                for guid in guids
            )
            or len(set(guids)) != len(guids)
        ):
            raise InvalidGraphRequest("Supply 1-1000 distinct lowercase GUIDs per target page")
        with self.store._connect() as connection:
            paths = []
            for guid in guids:
                row = connection.execute(
                    "SELECT path FROM graph_assets WHERE guid=?", (guid,)
                ).fetchone()
                if row is None:
                    raise InvalidGraphRequest(
                        "GUID is not in this graph's current inventory; synchronize it or supply a path"
                    )
                paths.append(row[0])
            return paths

    _capture = staticmethod(mutation_capture.candidates)

    def _require_token(self, connection, token):
        actual = self.workspace.admission_token(connection)
        if not actual[-1]:
            raise RevisionConflict("Graph collection admission is pending")
        if token is not None and token != actual:
            raise RevisionConflict("Collection policy changed during mutation target verification")
        return actual

    def begin(self, probes: list[dict], baseline: dict, *, token=None, automatic=False) -> dict:
        self.paths([probe["path"] for probe in probes])
        identity = uuid.uuid4().hex
        return mutation_capture.capture(
            self, "begin", identity, probes, baseline, None, token, automatic=automatic
        )

    def add(self, identity, probes, baseline, *, token=None):
        self.paths([probe["path"] for probe in probes])
        return mutation_capture.capture(self, "add", identity, probes, baseline, None, token)

    def read(self, identity):
        with self.store._connect() as connection:
            return self._read(connection, identity)

    def for_validation(self, identity):
        """Advance any deferred legacy queue work before checking pending targets."""
        with self.store._connect() as db:
            receipt = self._read(db, identity)
            if receipt["state"] != "pending":
                return receipt, False
            snapshot = self._row(db, identity)["before_snapshot"]
            token = _json(self.workspace.admission_token(db))
            pending = db.execute(
                "SELECT 1 FROM graph_mutation_repairs WHERE snapshot=? AND (scheduled=0 OR admission<>?) LIMIT 1",
                (snapshot, token),
            ).fetchone()
            if not pending:
                return receipt, mutation_capture.missing_legacy(self.workspace, db, snapshot)
        with ExitStack() as gate, self.store._connect(write=True) as db:
            db.execute(
                "UPDATE graph_mutation_repairs SET scheduled=0 WHERE snapshot=? AND admission<>? AND scheduled=1",
                (snapshot, token),
            )
            mutation_capture.cleanup_page(self.workspace, db, gate, mutation_capture.ROWS)
        return receipt, True

    @staticmethod
    def _target_count(connection, identity):
        row = connection.execute(
            "SELECT targets FROM graph_mutation_counts WHERE receipt=?", (identity,)
        ).fetchone()
        if row is None:
            raise RevisionConflict("Mutation target inventory is incomplete")
        return row[0]

    def _read(self, connection, identity, target_count=None):
        row = self._row(connection, identity)
        return {
            "id": row["id"],
            "state": row["state"],
            "outcome": row["outcome"],
            "outcome_source": row["outcome_source"],
            "mutation_confirmed": row["outcome"] == "accepted"
            and row["outcome_source"] == "tool_response",
            "baseline": json.loads(row["baseline"]),
            "checkpoint": json.loads(row["checkpoint"]),
            "checked": json.loads(row["checked"]) if row["checked"] else None,
            "targets": target_count
            if target_count is not None
            else self._target_count(connection, identity),
            "coverage": "direct_incident_edges; imported_state; not_exclusive_causation",
        }

    def finish(self, identity, outcome: str, source: str = "caller_reported"):
        if outcome not in {"accepted", "failed", "unknown"} or source not in {
            "caller_reported",
            "tool_response",
        }:
            raise InvalidGraphRequest("Outcome must be accepted, failed or unknown")
        with self.store._connect(write=True) as connection:
            row = self._row(connection, identity)
            if row["state"] != "open":
                if (row["outcome"], row["outcome_source"]) != (outcome, source):
                    raise RevisionConflict("Mutation outcome was already recorded")
            else:
                connection.execute(
                    "UPDATE graph_mutations SET state='pending',outcome=?,outcome_source=? WHERE id=?",
                    (outcome, source, identity),
                )
                if source == "tool_response" and outcome != "unknown":
                    connection.execute(
                        "UPDATE graph_automatic_receipts SET settled=? WHERE id=? AND claimed=0",
                        (time.time(), identity),
                    )
        return self.read(identity)

    def claim(self, identity):
        # Take durable ownership before waiting, including across server restarts.
        # Explicit receipts and previously claimed automatic receipts have no
        # transition. In WAL mode these reads can run beside an active writer.
        with self.store._connect() as db:
            if not db.execute(
                "SELECT 1 FROM graph_automatic_receipts WHERE id=? AND claimed=0", (identity,)
            ).fetchone():
                return
        with self.store._connect(write=True) as db:
            db.execute(
                "UPDATE graph_automatic_receipts SET claimed=1, settled=NULL WHERE id=? AND claimed=0",
                (identity,),
            )

    def page(self, *, after="", limit=100):
        if (
            type(limit) is not int
            or not 1 <= limit <= 100
            or not isinstance(after, str)
            or (after and not re.fullmatch("[0-9a-f]{32}", after))
        ):
            raise InvalidGraphRequest("Use a receipt id for after and limit 1-100")
        with self.store._connect() as db:
            rows = list(
                db.execute(
                    "SELECT m.id,m.state,m.created,m.outcome,m.outcome_source,a.id IS NOT NULL AS automatic,a.claimed,a.settled AS cleanup_after "
                    "FROM graph_mutations m LEFT JOIN graph_automatic_receipts a ON a.id=m.id WHERE m.id>? ORDER BY m.id LIMIT ?",
                    (after, limit + 1),
                )
            )
        return {
            "receipts": [
                {**dict(row), "automatic": bool(row["automatic"]), "claimed": bool(row["claimed"])}
                for row in rows[:limit]
            ],
            "next_after": rows[limit - 1]["id"] if len(rows) > limit else None,
        }

    def targets(self, identity, after="", limit=128):
        GraphQueries._page_size(limit)
        with self.store._connect() as connection:
            self._row(connection, identity)
            return [
                json.loads(row[0])
                for row in connection.execute(
                    f"SELECT probe FROM graph_mutation_targets WHERE receipt IN {mutation_capture.MEMBERS} AND path>?2 ORDER BY path LIMIT ?3",
                    (identity, after, limit),
                )
            ]

    def events(self, identity, changes, epoch, after, *, expected=None):
        with self.store._connect(write=True) as connection:
            current = self._row(connection, identity)
            position = json.loads(current["checkpoint"])
            if (
                current["state"] != "pending"
                or expected is not None
                and position != expected
                or position["epoch"] != epoch
                or after <= position["after"]
            ):
                raise RevisionConflict("Mutation journal advanced during import verification")
            connection.executemany(
                "INSERT OR REPLACE INTO graph_mutation_events VALUES (?,?,?)",
                (
                    (identity, row["path"], _json(row))
                    for row in changes
                    if isinstance(row.get("path"), str)
                ),
            )
            connection.execute(
                "UPDATE graph_mutations SET checkpoint=? WHERE id=?",
                (_json({"epoch": epoch, "after": after}), identity),
            )

    def check_targets(self, identity, probes, *, replacement_epoch: bool, token=None):
        with self.store._connect() as connection:
            self._require_token(connection, token)
            self._row(connection, identity)
            pending = iter(probes)
            while page := list(islice(pending, mutation_capture.ROWS)):
                # Materialize only this page. Validate in native order so an
                # earlier pending status still takes precedence over later rows.
                paths = [p["path"] for p in page]
                # Native pages are ordered by path. Seek the range once per
                # published member, then filter the exact (possibly sparse)
                # request. Unary + keeps SQLite from expanding the two IN
                # clauses into one primary-key seek per member per path.
                registered = dict(
                    connection.execute(
                        f"SELECT path,probe FROM graph_mutation_targets WHERE receipt IN {mutation_capture.MEMBERS} "
                        "AND path BETWEEN ?2 AND ?3 AND +path IN (SELECT value FROM json_each(?4))",
                        (identity, min(paths), max(paths), _json(paths)),
                    )
                )
                for probe in page:
                    path = probe["path"]
                    if path not in registered:
                        raise RevisionConflict("Native probe did not match registered targets")
                    before = json.loads(registered[path])
                    changed = any(
                        before.get(key) != probe.get(key)
                        for key in ("stamp", "present", "guid", "folder")
                    )
                    if not replacement_epoch and (changed or probe.get("folder")):
                        event = connection.execute(
                            "SELECT payload FROM graph_mutation_events WHERE receipt=? AND path=?",
                            (identity, path),
                        ).fetchone()
                        if probe["present"] and not probe.get("folder"):
                            if event is None or json.loads(event[0]).get("file_stamp") != probe.get(
                                "stamp"
                            ):
                                return "awaiting_import"
                        elif (
                            event is None
                            and not connection.execute(
                                "SELECT 1 FROM graph_mutation_events WHERE receipt=? AND path>=? AND path<? LIMIT 1",
                                (identity, path + "/", path + "0"),
                            ).fetchone()
                        ):
                            return "awaiting_import"
                    if not probe["present"]:
                        if connection.execute(
                            "SELECT 1 FROM graph_assets WHERE path=? OR (path>=? AND path<?) LIMIT 1",
                            (path, path + "/", path + "0"),
                        ).fetchone():
                            return "awaiting_collection"
                    elif not probe.get("folder"):
                        current = connection.execute(
                            "SELECT a.dirty,a.path,v.payload FROM graph_assets a LEFT JOIN graph_collected_versions v USING(guid) WHERE a.guid=?",
                            (probe["guid"],),
                        ).fetchone()
                        if (
                            current is None
                            or current["dirty"]
                            or current["path"] != path
                            or current["payload"] is None
                        ):
                            return "awaiting_collection"
                        version = json.loads(current["payload"])
                        if any(
                            version.get(key) != probe.get(key) for key in ("stamp", "dependency")
                        ):
                            return "awaiting_collection"
        return None

    def request_collection(self, identity, probes, *, token=None):
        """Repair only mismatching imported targets, including legacy stamps."""
        with self.store._connect(write=True) as connection:
            self._require_token(connection, token)
            if self._row(connection, identity)["state"] == "synchronized":
                raise RevisionConflict("Mutation receipt already synchronized")
            changed = False
            for probe in probes:
                if probe.get("present") and not probe.get("folder"):
                    version = connection.execute(
                        "SELECT payload FROM graph_collected_versions WHERE guid=?",
                        (probe["guid"],),
                    ).fetchone()
                    if version is not None:
                        collected = json.loads(version[0])
                        if all(
                            collected.get(key) == probe.get(key) for key in ("stamp", "dependency")
                        ):
                            continue
                    changed |= (
                        connection.execute(
                            "UPDATE graph_assets SET dirty=1 WHERE guid=? AND dirty=0",
                            (probe["guid"],),
                        ).rowcount
                        > 0
                    )
            if changed:
                self.store._bump(connection)
        return changed

    def validation(self, identity, native, revision, after=None, *, token=None, with_token=False):
        with self.store._connect(write=True) as connection:
            actual = self._require_token(connection, token)
            key = _json({**native, "graph_revision": revision, "admission": actual})
            if self._row(connection, identity)["state"] == "synchronized":
                raise RevisionConflict("Mutation receipt already synchronized")
            row = connection.execute(
                "SELECT checkpoint,after_path FROM graph_mutation_validation WHERE receipt=?",
                (identity,),
            ).fetchone()
            if row is None or row["checkpoint"] != key:
                connection.execute(
                    "INSERT OR REPLACE INTO graph_mutation_validation VALUES (?,?,'')",
                    (identity, key),
                )
                position = ""
            else:
                position = row["after_path"]
            if after is not None:
                if GraphQueries._revision(connection) != revision:
                    raise RevisionConflict("Graph changed during mutation target verification")
                connection.execute(
                    "UPDATE graph_mutation_validation SET after_path=? WHERE receipt=?",
                    (after, identity),
                )
                position = after
            return (position, actual) if with_token else position

    def complete(self, identity, native, revision, *, token=None):
        mutation_capture.capture(self, "complete", identity, (), native, revision, token)

    def diff(self, identity, *, limit=100, cursor=None):
        with self.store._connect() as connection:
            row = self._row(connection, identity)
            if row["state"] != "synchronized":
                raise RevisionConflict(
                    "Wait for this receipt to synchronize before comparing evidence"
                )
            before, after = row["before_snapshot"], row["after_snapshot"]
        return self.queries.diff(before, after, limit=limit, cursor=cursor)

    def release(self, identity):
        with self.store._connect(write=True) as connection:
            return self.release_in(connection, identity)

    @classmethod
    def release_in(cls, connection, identity):
        row = cls._row(connection, identity)
        connection.execute("DELETE FROM graph_automatic_receipts WHERE id=?", (identity,))
        snapshots = [row["before_snapshot"], row["after_snapshot"]]
        for (batch,) in connection.execute(
            f"SELECT * FROM {mutation_capture.MEMBERS}", (identity,)
        ):
            reclamation.enqueue(connection, "mutation_batch", batch)
        reclamation.enqueue(connection, "mutation_events", identity)
        connection.execute("DELETE FROM graph_mutation_validation WHERE receipt=?", (identity,))
        connection.execute("DELETE FROM graph_mutation_batches WHERE receipt=?", (identity,))
        connection.execute(
            "DELETE FROM graph_mutation_repairs WHERE snapshot=?", (row["before_snapshot"],)
        )
        connection.execute("DELETE FROM graph_mutation_counts WHERE receipt=?", (identity,))
        connection.execute("DELETE FROM graph_mutations WHERE id=?", (identity,))
        for snapshot in snapshots:
            if snapshot:
                snapshot_storage.discard(connection, snapshot)
        return True


def cleanup_automatic(db, before, budget):
    if not db.execute(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name='graph_automatic_receipts'"
    ).fetchone():
        return 0, False
    rows = list(
        db.execute(
            "SELECT a.id,m.id FROM graph_automatic_receipts a LEFT JOIN graph_mutations m ON m.id=a.id "
            "WHERE a.settled<? AND a.claimed=0 ORDER BY a.settled,a.id LIMIT ?",
            (before, budget + 1),
        )
    )
    for identity, parent in rows[:budget]:
        if parent is None:
            # Older releases could remove the receipt but leave its expiry row.
            db.execute("DELETE FROM graph_automatic_receipts WHERE id=?", (identity,))
        else:
            MutationReceipts.release_in(db, identity)
    return min(len(rows), budget), len(rows) > budget

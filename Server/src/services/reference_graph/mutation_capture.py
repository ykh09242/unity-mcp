"""Capture receipt incident evidence without holding a graph writer across pages."""

from contextlib import closing, contextmanager
from itertools import chain, groupby
import time
import uuid

from services.reference_graph import reclamation, snapshot_storage
from services.reference_graph.queries import GraphQueries, _SELECT
from services.reference_graph.response_budget import (
    GraphResponseTooLarge,
    MAX_PAGE_BYTES,
    PageBudget,
    bounded_rows,
)
from services.reference_graph.storage_budget import file_lock
from services.reference_graph.store import (
    LOCAL_REFERENCE_PREFIX,
    RevisionConflict,
    _json,
    check_graph_work,
    guard_graph_work,
)


ROWS = 128
MEMBERS = "(SELECT ?1 UNION ALL SELECT batch FROM graph_mutation_batches WHERE receipt=?1)"


def missing_version(reader):
    """Look up the bounded target set even when almost every asset is clean."""
    return reader.execute(
        "SELECT 1 FROM new_mutation_owners o CROSS JOIN graph_assets a ON a.guid=substr(o.owner,7) "
        "LEFT JOIN graph_collected_versions v ON v.guid=a.guid WHERE a.dirty=0 AND v.guid IS NULL LIMIT 1"
    ).fetchone()


def initialize(db):
    db.execute(
        "CREATE TABLE IF NOT EXISTS graph_automatic_receipts(id TEXT PRIMARY KEY,claimed INTEGER NOT NULL DEFAULT 0,settled REAL)"
    )
    db.execute(
        "CREATE INDEX IF NOT EXISTS graph_receipts_expiry ON graph_automatic_receipts(settled,id) WHERE settled IS NOT NULL"
    )
    db.execute(
        "CREATE TABLE IF NOT EXISTS graph_mutation_batches(receipt TEXT NOT NULL,batch TEXT NOT NULL,"
        "PRIMARY KEY(receipt,batch))"
    )
    db.execute("CREATE TABLE IF NOT EXISTS graph_mutation_stage(id TEXT PRIMARY KEY)")
    db.execute(
        "CREATE TABLE IF NOT EXISTS graph_mutation_append(stage TEXT NOT NULL,backing TEXT NOT NULL,edge TEXT NOT NULL)"
    )
    db.execute(
        "CREATE INDEX IF NOT EXISTS graph_mutation_append_stage ON graph_mutation_append(stage,backing)"
    )
    db.execute(
        "CREATE TABLE IF NOT EXISTS graph_mutation_repairs(batch TEXT PRIMARY KEY,snapshot TEXT NOT NULL,"
        "admission TEXT NOT NULL,after_owner TEXT NOT NULL DEFAULT '',scheduled INTEGER NOT NULL DEFAULT 0)"
    )


def missing_legacy(workspace, db, snapshot):
    admitted = workspace._admission(db)
    rows = db.execute(
        "SELECT a.path FROM graph_mutation_repairs r CROSS JOIN graph_mutation_owners o "
        "ON o.receipt=r.batch CROSS JOIN graph_assets a ON a.guid=substr(o.owner,7) "
        "LEFT JOIN graph_collected_versions v ON v.guid=a.guid WHERE r.snapshot=? AND (a.dirty<>0 OR v.guid IS NULL)",
        (snapshot,),
    )
    return any(admitted(row[0]) for row in rows)


def repair_page(workspace, db, limit):
    job = db.execute("SELECT * FROM graph_mutation_repairs WHERE scheduled=0 LIMIT 1").fetchone()
    if job is None or not limit:
        return 0, job is not None
    snapshot = db.execute(
        "SELECT revision FROM graph_snapshots WHERE id=?", (job["snapshot"],)
    ).fetchone()
    token = workspace.admission_token(db)
    if not token[-1]:
        return 0, True
    admission = _json(token)
    after = job["after_owner"] if admission == job["admission"] else ""
    owners = []
    if snapshot:
        owners = db.execute(
            "SELECT o.owner,a.path FROM graph_mutation_owners o LEFT JOIN graph_assets a ON a.guid=substr(o.owner,7) "
            "WHERE o.receipt=? AND o.owner>? ORDER BY o.owner LIMIT ?",
            (job["batch"], after, limit),
        ).fetchall()
    if owners:
        admitted = workspace._admission(db)
        changed = mark_legacy(
            db, (owner[0][6:] for owner in owners if owner[1] and admitted(owner[1]))
        )
        if changed:
            revision = GraphQueries._revision(db)
            workspace.store._bump(db)
            # Our queue repair may advance a current before snapshot.
            # Never adopt another writer's intervening evidence revision.
            db.execute(
                "UPDATE graph_snapshots SET revision=? WHERE id=? AND revision=?",
                (revision + 1, job["snapshot"], revision),
            )
    db.execute(
        "UPDATE graph_mutation_repairs SET after_owner=?,admission=?,scheduled=? WHERE batch=?",
        (owners[-1][0] if owners else after, admission, len(owners) < limit, job["batch"]),
    )
    return len(owners), db.execute(
        "SELECT 1 FROM graph_mutation_repairs WHERE scheduled=0 LIMIT 1"
    ).fetchone() is not None


def cleanup_page(workspace, db, gate, limit):
    """Share the public cleanup budget. Never reclaim an active capture."""
    if not db.execute(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name='graph_mutation_stage'"
    ).fetchone():
        return 0, False
    stage = db.execute("SELECT id FROM graph_mutation_stage LIMIT 1").fetchone()
    repairs = db.execute(
        "SELECT 1 FROM graph_mutation_repairs WHERE scheduled=0 LIMIT 1"
    ).fetchone()
    if not stage and not repairs:
        return 0, False
    if limit <= 0:
        return 0, True
    try:
        gate.enter_context(
            file_lock(workspace.store.path.with_suffix(".mutation.lock"), wait=False)
        )
    except BlockingIOError:
        return 0, True
    limit = min(limit, ROWS)
    if stage:
        removed, remaining = discard_page(db, stage[0], limit)
        return removed, remaining or bool(repairs)
    _, more = repair_page(workspace, db, limit)
    return 0, more


def discard_page(db, stage, limit):
    # Append only to a private mutation backing. Each inserted key and
    # its rollback record commit in the same transaction. Recovery never
    # rewrites, or deletes from, the previously published prefix.
    if db.execute(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name='graph_mutation_append'"
    ).fetchone():
        # Reapply the publication byte ceiling even when a crash left
        # many pages of individually large declaration keys. Return only rowids.
        chunk = []
        used = 0
        with closing(
            db.execute(
                "SELECT rowid,64+length(CAST(edge AS BLOB)) FROM graph_mutation_append WHERE stage=? LIMIT ?",
                (stage, max(1, limit // 2)),
            )
        ) as rows:
            for rowid, cost in rows:
                if chunk and used + cost > MAX_PAGE_BYTES:
                    break
                chunk.append((rowid,))
                used += cost
        if chunk:
            deleted = db.executemany(
                "DELETE FROM graph_snapshot_edges WHERE (snapshot,id)=(SELECT backing,edge FROM graph_mutation_append WHERE rowid=?)",
                chunk,
            ).rowcount
            if deleted < limit:
                deleted += db.executemany(
                    "DELETE FROM graph_mutation_append WHERE rowid=?", chunk
                ).rowcount
            return deleted, True
    removed, remaining = reclamation.delete_rows(
        db, (("graph_snapshot_edges", "snapshot"), *reclamation.MUTATION_BATCH), stage, limit
    )
    if not remaining:
        db.execute("DELETE FROM graph_mutation_stage WHERE id=?", (stage,))
    return removed, remaining


def mark_legacy(db, guids):
    return db.executemany(
        "UPDATE graph_assets SET dirty=1 WHERE guid=?1 AND dirty=0 AND NOT EXISTS "
        "(SELECT 1 FROM graph_collected_versions WHERE guid=?1)",
        ((guid,) for guid in guids),
    ).rowcount


def recover(workspace):
    store = workspace.store
    with store._connect() as db:
        pending = db.execute("SELECT id FROM graph_mutation_stage LIMIT 1").fetchone()
        repairs = db.execute(
            "SELECT 1 FROM graph_mutation_repairs WHERE scheduled=0 LIMIT 1"
        ).fetchone()
    if pending:
        # An interrupted preparation has no public owner to release it later.
        # Reclaim only this journal's private rows, keeping the journal until
        # the last chunk so repeated restarts cannot leak abandoned backings.
        stage = pending[0]
        remaining = True
        while remaining:
            with store._connect(write=True, preallocate=False) as db:
                _, remaining = discard_page(db, stage, ROWS)
    while repairs:
        with store._connect(write=True) as db:
            count, repairs = repair_page(workspace, db, ROWS)
            if not count and repairs:
                break


@contextmanager
def ownership(workspace):
    with file_lock(workspace.store.path.with_suffix(".mutation.lock")):
        recover(workspace)
        try:
            yield
        except BaseException:
            # Cancellation stops speculative work. The durable journal also
            # survives if retirement itself fails (e.g. power loss).
            with guard_graph_work(lambda: None):
                recover(workspace)
            raise


def recover_on_open(workspace):
    store = workspace.store
    with store._connect() as db:
        if not db.execute(
            "SELECT 1 FROM graph_mutation_stage UNION ALL SELECT 1 FROM graph_mutation_repairs WHERE scheduled=0 LIMIT 1"
        ).fetchone():
            return
    try:
        with file_lock(store.path.with_suffix(".mutation.lock"), wait=False):
            recover(workspace)
    except BlockingIOError:
        pass  # The live writer still owns this private backing.


def candidates(db, backing):
    # This scratch set belongs to a reader. Find incident IDs through both
    # indexes and eliminate prior/shared edges before decoding any payload.
    db.execute("CREATE TEMP TABLE incident(id TEXT PRIMARY KEY) WITHOUT ROWID")
    for column in ("owner", "target"):
        db.execute(
            f"INSERT OR IGNORE INTO incident SELECT id FROM edges WHERE {column} "
            "IN (SELECT owner FROM new_mutation_owners) AND id<? AND NOT EXISTS "
            "(SELECT 1 FROM graph_snapshot_edges prior WHERE prior.snapshot=? AND prior.id=edges.id)",
            (LOCAL_REFERENCE_PREFIX, backing),
        )


def prepare(reader, identity, probes, complete, *, appending=True):
    reader.execute("CREATE TEMP TABLE new_mutation_owners(owner TEXT PRIMARY KEY) WITHOUT ROWID")
    reader.execute(
        "CREATE TEMP TABLE new_targets(path TEXT PRIMARY KEY,payload TEXT NOT NULL) WITHOUT ROWID"
    )
    if complete:
        targets = reader.execute(
            f"SELECT path FROM graph_mutation_targets WHERE receipt IN {MEMBERS}", (identity,)
        )
    else:
        reader.executemany(
            "INSERT INTO new_targets VALUES (?,?)",
            ((probe["path"], _json(probe)) for probe in probes),
        )
        if appending:
            reader.execute(
                "DELETE FROM new_targets WHERE path IN (SELECT path FROM graph_mutation_targets "
                f"WHERE receipt IN {MEMBERS} AND path BETWEEN (SELECT min(path) FROM new_targets) AND (SELECT max(path) FROM new_targets) "
                "AND +path IN (SELECT path FROM new_targets))",
                (identity,),
            )
        reader.executemany(
            "INSERT OR IGNORE INTO new_mutation_owners VALUES (?)",
            (("asset:" + probe["guid"],) for probe in probes if probe.get("guid")),
        )
        targets = ((probe["path"],) for probe in probes)
    for (path,) in targets:
        reader.execute(
            "INSERT OR IGNORE INTO new_mutation_owners SELECT 'asset:'||guid FROM graph_assets "
            "WHERE path=? OR (path>=? AND path<?)",
            (path, path + "/", path + "0"),
        )
    if complete:
        reader.execute(
            f"INSERT OR IGNORE INTO new_mutation_owners SELECT owner FROM graph_mutation_owners "
            f"WHERE receipt IN {MEMBERS}",
            (identity,),
        )
    elif appending:
        reader.execute(
            "DELETE FROM new_mutation_owners WHERE owner IN (SELECT owner FROM graph_mutation_owners "
            f"WHERE receipt IN {MEMBERS} AND owner BETWEEN (SELECT min(owner) FROM new_mutation_owners) AND (SELECT max(owner) FROM new_mutation_owners) "
            "AND +owner IN (SELECT owner FROM new_mutation_owners))",
            (identity,),
        )


def read_batches(reader, guard, statement, params, encode):
    """Close the cursor and read transaction before yielding to any writer."""
    last = ""
    while True:
        check_graph_work()
        reader.execute("BEGIN")
        guard(reader)
        budget, values = PageBudget(), []
        with closing(bounded_rows(reader, statement, (*params, last, ROWS))) as rows:
            for row in rows:
                if not budget.admit(row):
                    break
                key, payload = encode(row)
                values.append((key, payload))
                last = key
        reader.commit()
        if not values:
            return
        yield values


def packets(records):
    """Charge the encoded records that a transaction will actually insert."""
    page, used = [], 0
    for kind, (key, value) in records:
        cost = 64 + len(key.encode()) + len(value.encode())
        if cost > MAX_PAGE_BYTES:
            raise GraphResponseTooLarge()
        if len(page) == ROWS or page and used + cost > MAX_PAGE_BYTES:
            yield page
            page, used = [], 0
        page.append((kind, key, value))
        used += cost
    if page:
        yield page


def write_page(db, member, backing, page):
    for kind, rows in groupby(page, lambda row: row[0]):
        if kind == "owners":
            table = "graph_mutation_owners"
            values = [(member, key) for _, key, _ in rows]
        elif kind == "targets":
            table = "graph_mutation_targets"
            values = [(member, key, payload) for _, key, payload in rows]
        else:
            table = "graph_snapshot_edges"
            values = [(backing, key, payload) for _, key, payload in rows]
        # At most 3 * ROWS bound parameters, including on older SQLite builds.
        placeholders = "(" + ",".join("?" for _ in values[0]) + ")"
        db.execute(
            f"INSERT INTO {table} VALUES " + ",".join(placeholders for _ in values),
            tuple(chain.from_iterable(values)),
        )


def tagged(kind, rows):
    return ((kind, item) for item in rows)


def records(reader, guard, complete):
    if not complete:
        for kind, sql, encode in (
            (
                "owners",
                "SELECT owner FROM new_mutation_owners WHERE owner>? ORDER BY owner LIMIT ?",
                lambda row: (row[0], ""),
            ),
            (
                "targets",
                "SELECT path,payload FROM new_targets WHERE path>? ORDER BY path LIMIT ?",
                lambda row: (row[0], row[1]),
            ),
        ):
            for page in read_batches(reader, guard, sql, (), encode):
                yield from tagged(kind, page)

    # Seek input IDs first. Disabled and excluded edges still advance this
    # cursor. Both the candidate IDs and the fetched evidence have byte budgets.
    ids = read_batches(
        reader,
        guard,
        "SELECT id FROM incident WHERE id>? ORDER BY id LIMIT ?",
        (),
        lambda row: (row[0], ""),
    )
    for group in ids:
        keys = tuple(key for key, _ in group)
        query = (
            _SELECT
            + "e.id IN ("
            + ",".join("?" for _ in keys)
            + ") AND e.id>? ORDER BY e.id LIMIT ?"
        )
        for page in read_batches(
            reader, guard, query, keys, lambda row: (row["id"], _json(GraphQueries._evidence(row)))
        ):
            yield from tagged("edges", page)


def _append_packets(pages):
    # Pack edges separately from targets. Most target pages can then
    # publish every new edge in one final transaction without a journal.
    for _, group in groupby(chain.from_iterable(pages), lambda item: item[0] == "edges"):
        yield from packets((kind, (key, payload)) for kind, key, payload in group)


def capture(receipts, mode, identity, probes, native, revision, token, *, automatic=False):
    store = receipts.store
    # Release on process exit. Every successor retires the interrupted private
    # backing before writing its first page. Other graph writers never take this lock.
    with ownership(receipts.workspace), store._connect() as reader:
        row = None if mode == "begin" else receipts._row(reader, identity)
        if mode == "complete" and row["state"] == "synchronized":
            return
        observed = GraphQueries._revision(reader)
        token = receipts._require_token(reader, token)
        before = None
        previous = None
        if mode == "add":
            if row["state"] != "open" or row["baseline"] != _json(native):
                raise RevisionConflict(
                    "Target pages must precede mutation and use the original native checkpoint"
                )
            before = row["before_snapshot"]
            revision = reader.execute(
                "SELECT revision FROM graph_snapshots WHERE id=?", (before,)
            ).fetchone()[0]
            previous = snapshot_storage.backing(reader, before)
        if revision is not None and revision != observed:
            raise RevisionConflict("Graph changed before receipt publication")
        if mode == "complete" and row["state"] != "pending":
            raise RevisionConflict("Receipt must be pending before publication")

        def guard(db):
            check_graph_work()
            receipts._require_token(db, token)
            if GraphQueries._revision(db) != observed:
                raise RevisionConflict("Graph changed before receipt publication")
            if row is not None and receipts._row(db, identity)["state"] != row["state"]:
                raise RevisionConflict("Mutation receipt changed during capture")

        if mode == "complete" and missing_legacy(
            receipts.workspace, reader, row["before_snapshot"]
        ):
            raise RevisionConflict("Legacy mutation target collection is pending")
        sources = _json(GraphQueries._sources(reader)) if not before else None
        prepare(reader, identity, probes, mode == "complete", appending=mode == "add")
        target_count = None
        if mode != "complete":
            target_count = reader.execute("SELECT count(*) FROM new_targets").fetchone()[0]
            if mode != "begin":
                target_count += receipts._target_count(reader, identity)
        receipts._capture(reader, previous)
        # Existing databases missing historical collection stamps repair only
        # registered owners. Usually every candidate already has a version.
        legacy = mode != "complete" and missing_version(reader)
        reader.commit()

        work = packets(records(reader, guard, mode == "complete"))
        first = next(work, [])
        second = next(work, None)
        large = second is not None
        stage = uuid.uuid4().hex
        snapshot = before or stage
        backing = previous or snapshot
        member = stage if large else identity
        added = 0
        if large:
            with store._connect(write=True) as db:
                guard(db)
                db.execute("INSERT INTO graph_mutation_stage VALUES (?)", (stage,))
            pages = chain((first, second), work)
            tail = []
            if previous:
                pages = _append_packets(pages)
            journaled = False
            for page in pages:
                if previous and page[0][0] == "edges":
                    # The last packet is still private in memory. Older packets
                    # are append-only and hidden until the stage is published.
                    tail, page = page, tail
                    if not page:
                        continue
                with store._connect(write=True) as db:
                    guard(db)
                    write_page(db, member, backing, page)
                    if previous and page[0][0] == "edges":
                        db.executemany(
                            "INSERT INTO graph_mutation_append VALUES (?,?,?)",
                            ((stage, backing, key) for _, key, _ in page),
                        )
                        journaled = True
                added += sum(kind == "edges" for kind, _, _ in page)
        with store._connect(write=True) as db:
            guard(db)
            if not large:
                write_page(db, member, backing, first)
                added = sum(kind == "edges" for kind, _, _ in first)
            elif mode != "complete":
                db.execute("INSERT INTO graph_mutation_batches VALUES (?,?)", (identity, member))
            if legacy:
                if large:
                    # Publish the repair queue with the complete evidence. A
                    # large migrated folder must not extend the final write lock.
                    db.execute(
                        "INSERT INTO graph_mutation_repairs(batch,snapshot,admission) VALUES (?,?,?)",
                        (member, snapshot, _json(token)),
                    )
                elif mark_legacy(db, (key[6:] for kind, key, _ in first if kind == "owners")):
                    store._bump(db)
            committed = GraphQueries._revision(db)
            if before:
                if large and tail:
                    write_page(db, member, backing, tail)
                    added += len(tail)
                if large and journaled:
                    reclamation.enqueue(db, "mutation_append", stage)
                db.execute(
                    "UPDATE graph_snapshots SET revision=?,captured=captured+? WHERE id=?",
                    (committed, added, before),
                )
            else:
                db.execute(
                    "INSERT INTO graph_snapshots(id,name,revision,state,captured,sources,created,visibility) "
                    "VALUES (?,'Mutation incident evidence',?,'ready',?,?,?,'mutation')",
                    (snapshot, committed, added, sources, time.time()),
                )
            if mode == "begin":
                checkpoint = {"epoch": native["epoch"], "after": native["revision"]}
                db.execute(
                    "INSERT INTO graph_mutations VALUES (?,'open','unknown','not_reported',?,?,?,NULL,NULL,?)",
                    (identity, _json(native), _json(checkpoint), snapshot, time.time()),
                )
                if automatic:
                    db.execute("INSERT INTO graph_automatic_receipts(id) VALUES (?)", (identity,))
            elif mode == "complete":
                checked = {
                    "revision": committed,
                    "epoch": native["epoch"],
                    "native_revision": native["revision"],
                    "at": time.time(),
                }
                db.execute(
                    "UPDATE graph_mutations SET state='synchronized',after_snapshot=?,checked=? WHERE id=?",
                    (snapshot, _json(checked), identity),
                )
                db.execute(
                    "DELETE FROM graph_mutation_repairs WHERE snapshot=?", (row["before_snapshot"],)
                )
                reclamation.enqueue(db, "mutation_events", identity)
                db.execute("DELETE FROM graph_mutation_validation WHERE receipt=?", (identity,))
            if target_count is not None:
                db.execute(
                    "INSERT OR REPLACE INTO graph_mutation_counts VALUES (?,?)",
                    (identity, target_count),
                )
            if large:
                db.execute("DELETE FROM graph_mutation_stage WHERE id=?", (stage,))
            result = None if mode == "complete" else receipts._read(db, identity, target_count)
            check_graph_work()
        return result

"""Reuse verified native inputs without transferring process-owned graph state."""

from contextlib import closing, contextmanager
from pathlib import Path
from typing import NamedTuple
import hashlib
import json
import os
import re
import sqlite3

from services.reference_graph.analysis import ANALYSIS_VERSION
from services.reference_graph import serialized_documents
from services.reference_graph.collection_protocol import CollectionBudget
from services.reference_graph.response_budget import GraphResponseTooLarge, PageBudget, bounded_rows
from services.reference_graph.storage_budget import SIDECARS, _regular, file_lock
from services.reference_graph.store import GraphScope, GraphStore, _hash, _json
from services.reference_graph.workspace import GraphWorkspace


def _readonly(path: Path) -> str:
    for suffix in SIDECARS:
        _regular(Path(str(path) + suffix))
    return path.absolute().as_uri() + "?mode=ro"


def _prior_identity(db, scope: GraphScope, key: str) -> GraphScope | None:
    # Only legacy databases without editor_identity may use the status record.
    # Never combine fields from two different sources to establish ownership.
    rows = bounded_rows(
        db,
        "SELECT m.scope=? AS matches, i.key, "
        "CASE WHEN i.key IS NULL THEN json_extract(p.value,'$.editor.instance_id') "
        "ELSE json_extract(i.value,'$.instance_id') END AS instance, "
        "CASE WHEN i.key IS NULL THEN json_extract(p.value,'$.editor.project_id') "
        "ELSE json_extract(i.value,'$.project_id') END AS project "
        "FROM graph_meta m LEFT JOIN graph_state i ON i.key='editor_identity' "
        "LEFT JOIN graph_state p ON p.key='progress' LIMIT 2",
        (key,),
        encoded_strings=("instance", "project"),
    ).fetchall()
    if len(rows) != 1 or rows[0][0] != 1:
        raise ValueError("Prior reference graph identity is unavailable")
    _, authored, instance, project, _ = rows[0]
    if authored is None and (not instance or not project):
        return None
    previous = GraphScope(scope.user_id, instance, project)
    if previous.key != key:
        raise ValueError("Reference graph identity does not match")
    return previous


class _Policy(NamedTuple):
    key: str
    raw: str | None
    version: int
    patterns: list[str]
    identity: str | int


def _prior_policy(db, key: str, cached: _Policy | None = None) -> _Policy:
    row = bounded_rows(db, "SELECT value AS payload FROM graph_state WHERE key='policy'").fetchone()
    if row is None:
        return _Policy(key, None, 0, [], 0)
    PageBudget().require(row)
    raw = row[0]
    # Consecutive Editors often carry the same large inherited policy.
    # Reuse validation only for byte-for-byte identical stored JSON.
    if cached is not None and raw == cached.raw:
        return cached._replace(key=key)
    policy = json.loads(raw)
    if not isinstance(policy, dict) or "exclude" not in policy:
        raise ValueError("Invalid prior reference graph policy")
    version = policy.get("version")
    if type(version) is not int or version < 0:
        raise ValueError("Invalid prior reference graph policy version")
    # A whole-file restore can rewind both the policy and its local marker.
    # Bind the acknowledgement to the complete decision, including its revision.
    identity = _hash(policy)
    del policy["version"]
    return _Policy(key, raw, version, GraphWorkspace._policy_patterns(policy), identity)


_History = dict[str, str | int]


def _prior_history(db, key: str) -> tuple[bool, _History, str | None]:
    history = {}
    for row in bounded_rows(
        db,
        "SELECT key,value AS payload FROM graph_state WHERE key IN "
        "('restart_policy_pending','restart_policy_inputs','restart_from')",
    ):
        PageBudget().require(row)
        history[row[0]] = json.loads(row[1])
    pending = history.get("restart_policy_pending", False)
    inputs = history.get("restart_policy_inputs", {})
    earlier = history.get("restart_from")
    if (
        type(pending) is not bool
        or not isinstance(inputs, dict)
        or any(
            not re.fullmatch("[a-f0-9]{64}", ancestor)
            or ancestor == key
            or not (
                (type(seen) is int and seen >= -1)
                or (isinstance(seen, str) and re.fullmatch("[a-f0-9]{64}", seen))
            )
            for ancestor, seen in inputs.items()
        )
        or (earlier is not None and (not isinstance(earlier, str) or not earlier.strip()))
    ):
        raise ValueError("Invalid prior reference graph restart history")
    if earlier:
        earlier.encode("utf-8")
    return pending, inputs, earlier


@contextmanager
def _prior_snapshot(path, scope, key):
    path.lstat()
    with closing(sqlite3.connect(_readonly(path), uri=True)) as db:
        db.row_factory = sqlite3.Row
        db.execute("BEGIN")
        if db.execute("PRAGMA application_id").fetchone()[0] != GraphStore.APPLICATION_ID:
            raise ValueError("Prior reference graph ownership is unavailable")
        if not db.execute(
            "SELECT 1 FROM sqlite_master WHERE type='table' AND name='graph_state'"
        ).fetchone():
            raise ValueError("Prior reference graph policy metadata is unavailable")
        yield db, _prior_identity(db, scope, key)


def _merge_exclusions(store, active, decisions, cached):
    # Retain only one candidate list during discovery. Usually it is the
    # latest and only active policy. Recheck other independent contributors
    # under a fresh snapshot instead of retaining one owner set per pattern.
    unique = set()
    retained = 0
    capacity = PageBudget().capacity
    for key in sorted(active):
        if cached and cached.key == key:
            patterns = cached.patterns
        else:
            path = store.path.with_name(key + ".sqlite")
            try:
                with _prior_snapshot(path, store.scope, key) as (db, previous):
                    policy = _prior_policy(db, key, cached)
                    patterns = policy.patterns
                    if (
                        not previous
                        or previous.project_id != store.scope.project_id
                        or GraphWorkspace._policy_pending(db)
                        or policy.identity != decisions[key]
                    ):
                        return None
            except (OSError, ValueError, RecursionError, sqlite3.DatabaseError):
                return None
        for pattern in patterns:
            if pattern not in unique:
                retained += len(_json(pattern).encode("utf-8")) + 1
                if retained > capacity:
                    return None
                unique.add(pattern)
    return sorted(unique)


def _published_generation(path, generation):
    # Policy writers own this lock from before rotating the ledger generation
    # through graph commit or rollback. Probe *after* inventory and *before*
    # opening the SQLite snapshot. A free lock means the inventoried write has
    # ended. Do not block collection or hold a lock across donor validation.
    if generation is not None:
        try:
            with file_lock(Path(str(path) + ".lock"), wait=False):
                return generation
        except (OSError, ValueError):
            pass
    return None


def _loss_identity(store, name, generation, *evidence):
    # A subsequent write may have started after the probe. Only acknowledge
    # a loss bracketed by the same generation. Older, unguarded hashes cannot
    # prove this ordering, even when they contain the current generation.
    if generation is None or not store._budget.generation_current(name, generation):
        return -1
    return _hash(("observed-loss", generation, *evidence))


def _unreadable_identity(store, path, generation):
    """Reuse a choice only for the same small, stable copy with no pending journal."""
    from services.reference_graph.external import _regular_descriptor

    def snapshot():
        for suffix in SIDECARS:
            part = Path(str(path) + suffix)
            _regular(part)
            if suffix in ("-wal", "-journal"):
                try:
                    if part.stat().st_size:
                        raise ValueError("Outstanding SQLite changes")
                except FileNotFoundError:
                    pass
        return path.stat()

    if generation is None:
        return -1
    try:
        with file_lock(Path(str(path) + ".lock"), wait=False):
            before = snapshot()
            if before.st_size > PageBudget().capacity:
                return -1
            with _regular_descriptor(path, before) as descriptor:
                with os.fdopen(descriptor, "rb", closefd=False) as stream:
                    raw = stream.read(before.st_size + 1)
                if len(raw) != before.st_size:
                    return -1
                snapshot()
            digest = hashlib.sha256(raw).hexdigest()
    except (OSError, ValueError):
        return -1
    return _loss_identity(store, path.name, generation, "unreadable", digest)


def _previous(store: GraphStore) -> tuple[str | None, list[str] | None, _History]:
    scope = store.scope
    donor = None
    restricted: set[str] = set()
    unresolved: set[str] = set()
    cached = None
    decisions: _History = {}
    # Keep the newest independent policy decisions, not the newest ledger
    # row. Acknowledgements describe what each Editor actually observed.
    histories: dict[str, _History] = {}
    observed: set[tuple[str, str | int]] = set()
    candidates, unclaimed = store._budget.previous_files(scope.project_id)
    possible = {name[:-7] for name in (*candidates, *unclaimed)}
    # A legacy unclaimed name and a permanent archive are separate choices.
    # Neither can be acknowledged by an uncertain read of an active workspace.
    for name in unclaimed:
        if re.fullmatch(r"[a-f0-9]{64}\.sqlite", name):
            key = name[:-7]
            decisions[key] = _hash(("unclaimed", key))
            unresolved.add(key)
    for name, generation in candidates.items():
        if not re.fullmatch(r"[a-f0-9]{64}\.sqlite", name):
            continue
        path = store.path.with_name(name)
        key = name[:-7]
        generation = _published_generation(path, generation)
        policy = None
        try:
            with _prior_snapshot(path, scope, key) as (db, previous):
                # A claimed foreign project can only be skipped after both
                # the database and filename have authenticated that claim.
                identified = previous and "default" not in (previous.project_id, scope.project_id)
                if identified and previous.project_id != scope.project_id:
                    continue
                policy = _prior_policy(db, key, cached)
                version, patterns = policy.version, policy.patterns
                lost = GraphWorkspace._policy_missing(db)
                if lost:
                    expected = GraphWorkspace._state(db, "policy_expected", bounded=True)
                    if policy.raw is not None or expected != 0:
                        # Older writers may only rotate the expected revision.
                        # A missing row and a missing file are separate evidence.
                        decisions[key] = _loss_identity(
                            store, name, generation, "policy", expected, policy.identity
                        )
                        unresolved.add(key)
                        continue
                if not identified:
                    # A provisional Editor may itself have lost a restriction.
                    # A pending choice inherited from another project carries
                    # no independent restriction for a known distinct project.
                    if patterns or (lost and (previous is None or _workspace_lost(db))):
                        decisions[key] = (
                            _loss_identity(store, name, generation, _pending_identity(db, policy))
                            if lost
                            else policy.identity
                        )
                        unresolved.add(key)
                    continue
                # Read the entire candidate before letting it acknowledge any
                # other scope. A damaged tail cannot supersede valid restrictions.
                pending, inputs, earlier = _prior_history(db, key)
                pending = pending or lost
                candidate = previous.instance_id
                if (
                    donor is None
                    and not pending
                    and earlier
                    and not db.execute(
                        "SELECT 1 FROM graph_assets WHERE dirty=0 LIMIT 1"
                    ).fetchone()
                ):
                    candidate = earlier
                # Pending is distinct even from an unconfigured scope with no row.
                decisions[key] = (
                    _loss_identity(store, name, generation, _pending_identity(db, policy))
                    if pending
                    else policy.identity
                )
                # A scope with no policy row (version zero) has no independent
                # authority to drop exclusions or resolve a missing candidate.
                if not pending and version > 0:
                    for ancestor, seen in inputs.items():
                        if ancestor not in possible or seen == -1:
                            continue
                        observed.add((ancestor, seen))
                        if decisions.get(ancestor) == seen:
                            histories.pop(ancestor, None)
                    if (key, policy.identity) not in observed:
                        histories[key] = {k: v for k, v in inputs.items() if k in possible}
                if pending:
                    unresolved.add(key)
                if patterns:
                    restricted.add(key)
                    if cached is None:
                        cached = policy
                if donor is None and not pending:
                    donor = candidate
        except (OSError, ValueError, RecursionError, sqlite3.DatabaseError) as error:
            # Unknown prior policy must remain repairable without treating the
            # damaged candidate as permission to collect. Preserve its bytes.
            # A restore can change policy without advancing the ledger. Keep
            # what we read before a history failure. Older undifferentiated
            # loss tokens cannot establish which of these states was seen.
            if policy is not None:
                decisions[key] = _loss_identity(
                    store, name, generation, "incomplete", policy.identity
                )
            elif isinstance(error, FileNotFoundError):
                decisions[key] = (
                    _hash(("archived", key))
                    if candidates[name] is None
                    else _loss_identity(store, name, generation, "absent")
                )
            else:
                decisions[key] = _unreadable_identity(store, path, generation)
            unresolved.add(key)
    # Independent current decisions must agree on the exact revision. An
    # acknowledgement of absence (-1) cannot mask a restored or later edit.
    # Legacy positive numbers can never match a content-bound decision.
    covered: dict[str, str | int | None] = {}
    for history in histories.values():
        for ancestor, seen in history.items():
            covered[ancestor] = seen if covered.get(ancestor, seen) == seen else None
    # Two busy or changed donors can both use -1 without proving the same loss.
    active = {
        key for key, decision in decisions.items() if decision == -1 or covered.get(key) != decision
    }
    return (
        donor,
        None
        if unresolved & active or any(decisions[key] == -1 for key in active)
        else _merge_exclusions(store, active & restricted, decisions, cached),
        decisions,
    )


def _workspace_lost(db):
    return bool(
        db.execute("SELECT 1 FROM graph_state WHERE key='restart_workspace_lost'").fetchone()
    )


def _pending_identity(db, policy):
    generation = GraphWorkspace._state(db, "restart_workspace_lost", bounded=True)
    return _hash(("pending", generation, policy.identity))


def _needs_history(db):
    # A recreated workspace still needs to remember the donors an explicit
    # choice can supersede. It may never adopt their policy automatically.
    if _workspace_lost(db):
        return not db.execute(
            "SELECT 1 FROM graph_state WHERE key IN ('policy','editor_identity')"
        ).fetchone()
    # A migration marker is independent of Editor ownership and policy history.
    return not db.execute(
        "SELECT 1 FROM graph_state WHERE key NOT IN ('asset_history_fenced','removed_external_evidence_pruned') LIMIT 1"
    ).fetchone()


def _resume(workspace, db, *, writable=False):
    identified = workspace._state(db, "editor_identity") is not None
    if not identified and not writable:
        return False
    pending = workspace._state(db, "restart_policy_pending", False)
    # Validate an unmarked legacy policy once before acknowledging it. A bounded
    # failure keeps the original available for an explicit CAS replacement.
    invalid_legacy = False
    if not db.execute("SELECT 1 FROM graph_state WHERE key='policy_expected'").fetchone():
        version = db.execute(
            "SELECT json_extract(value,'$.version') FROM graph_state WHERE key='policy' "
            "AND json_type(value,'$.version')='integer'"
        ).fetchone()
        if version or pending is True:
            if not writable:
                return False
            if version:
                try:
                    _prior_policy(db, workspace.store.scope.key)
                except (ValueError, RecursionError):
                    invalid_legacy = True
            workspace._set(db, "policy_expected", version[0] if version else 0)
    if pending is not True and (
        pending is not False or invalid_legacy or workspace._policy_missing(db)
    ):
        # Repair the persisted gate under the writer lock. Service readers
        # and a replacement worker must observe the same decision as open().
        if not writable:
            return False
        workspace._set(db, "restart_policy_pending", True)
        db.execute("DELETE FROM graph_worker")
        db.execute("UPDATE graph_admission SET ready=0 WHERE id=1")
        pending = True
    workspace.restart_policy_pending = pending
    if not identified:
        # The first upgrade of a progress-only workspace must commit its
        # existing policy marker and its Editor identity in one transaction.
        return False
    workspace.store._budget.identify_project(workspace.store.scope.project_id)
    return True


def open_workspace(root: Path, scope: GraphScope) -> GraphWorkspace:
    workspace = GraphWorkspace(GraphStore.open(root, scope))
    with workspace.store._connect() as db:
        if _resume(workspace, db):
            return workspace
        fresh = _needs_history(db)
    previous = _previous(workspace.store) if fresh else None
    with workspace.store._connect(write=True) as db:
        if _resume(workspace, db, writable=True):
            return workspace
        # An existing Editor retains its own policy and its collection history.
        if previous and previous[2] and _needs_history(db):
            instance, exclusions, decisions = previous
            if workspace.restart_policy_pending:
                exclusions = None
            # Match the exact charge in _prior_history. Never persist a partial
            # acknowledgement or a row the next Editor cannot read.
            history = bounded_rows(
                db, "SELECT 'restart_policy_inputs' AS key, ? AS payload", (_json(decisions),)
            ).fetchone()
            if history["payload"] is None:
                exclusions = None
            else:
                workspace._set(db, "restart_policy_inputs", decisions)
            workspace._set(db, "restart_from", instance)
            if exclusions:
                policy = {"version": 1, "exclude": exclusions, "respect_gitignore": True}
                try:
                    PageBudget().require(
                        bounded_rows(db, "SELECT ? AS payload", (_json(policy),)).fetchone()
                    )
                except GraphResponseTooLarge:
                    exclusions = None
            if exclusions is None:
                workspace._record_policy(db, None)
                workspace.restart_policy_pending = True
            elif exclusions:
                workspace._record_policy(db, policy)
            db.execute("UPDATE graph_admission SET ready=0 WHERE id=1")
        workspace._set(
            db,
            "editor_identity",
            {"instance_id": scope.instance_id, "project_id": scope.project_id},
        )
    workspace.store._budget.identify_project(scope.project_id)
    return workspace


def _attach_donor(db: sqlite3.Connection, path: Path) -> bool:
    """Cache misses after policy recovery never prevent normal collection."""
    db.execute("PRAGMA busy_timeout=0")
    try:
        db.execute("ATTACH DATABASE ? AS prior", (_readonly(path),))
        if db.execute("PRAGMA prior.application_id").fetchone()[0] != GraphStore.APPLICATION_ID:
            return False
        if db.execute("PRAGMA prior.user_version").fetchone()[0] != GraphStore.SCHEMA_VERSION:
            return False
        version = db.execute("SELECT version FROM prior.graph_workspace").fetchone()
        if not version or version[0] not in (6, 7, 8, 9, 10, 11, 12):
            return False
        # Pin a read snapshot and verify the donor projection *before* any
        # receiver writes. Failures on the receiver still propagate and roll back.
        db.execute(
            "SELECT m.scope,a.ready,s.key,s.value,g.guid,g.path,g.dirty,g.payload,v.guid,v.payload,"
            "o.owner,o.provider,o.state,o.fingerprint,e.id,e.owner,e.provider,e.target,e.kind,e.payload,"
            "d.owner,d.format,d.fingerprint,d.payload,d.compilation_signature,f.guid,x.id "
            "FROM prior.graph_meta m,prior.graph_admission a,prior.graph_state s,prior.graph_assets g,"
            "prior.graph_collected_versions v,prior.observations o,prior.edges e,prior.graph_documents d,"
            "prior.graph_asset_failures f,prior.graph_excluded_nodes x LIMIT 0"
        )
    except (OSError, ValueError, sqlite3.DatabaseError):
        return False
    finally:
        db.execute("PRAGMA busy_timeout=30000")
    return True


def reuse_assets(
    workspace: GraphWorkspace,
    worker: str,
    instance: str,
    proofs: list[dict],
    budget: CollectionBudget,
) -> dict[str, dict | None]:
    """Promote only verified inputs in one receiver-owned, lease-fenced transaction."""
    scope = workspace.store.scope
    if scope.project_id == "default":
        return {}
    previous = GraphScope(scope.user_id, instance, scope.project_id)
    path = workspace.store.path.with_name(previous.key + ".sqlite")
    if not proofs or not path.exists():
        return {}
    with workspace._write(worker) as db:
        if not _attach_donor(db, path):
            return {}
        if not db.execute(
            """SELECT 1 FROM prior.graph_meta m, prior.graph_admission a
            JOIN prior.graph_state p ON p.key='progress'
            LEFT JOIN prior.graph_state policy ON policy.key='policy'
            LEFT JOIN prior.graph_state i ON i.key='ignore_status'
            WHERE m.scope=? AND json_extract(p.value,'$.initialized')
              AND (json_extract(policy.value,'$.respect_gitignore')=0 OR (
                json_extract(i.value,'$.snapshot')<>''
                AND json_extract(i.value,'$.epoch')=json_extract(p.value,'$.editor.epoch')
                AND json_extract(i.value,'$.ignore_revision')=json_extract(p.value,'$.editor.ignore_revision')
                AND json_extract(p.value,'$.editor.ignore_state')='available'
                AND (a.ready OR (
                    (SELECT value FROM prior.graph_state WHERE key='ignore_key')
                    =(SELECT value FROM main.graph_state WHERE key='ignore_key')
                    AND coalesce((SELECT json_extract(value,'$.respect_gitignore')
                        FROM main.graph_state WHERE key='policy'),1)))))""",
            (previous.key,),
        ).fetchone():
            return {}
        # All candidates are from the new Editor's completed census. Do not
        # replace an observation already owned by the current process. The
        # count detects any dependencies suppressed by the donor's old policy.
        db.execute(
            """CREATE TEMP TABLE verified AS
            SELECT a.guid, 'asset:'||a.guid AS owner, v.payload AS version, o.fingerprint,
                   json_extract(a.payload,'$.source_format') AS format,
                   (json_extract(a.payload,'$.source_format')='none' OR (
                (SELECT value FROM prior.graph_state WHERE key='analysis_version')=?
                AND ((json_extract(a.payload,'$.source_format')='unity_yaml' AND d.format IN ('summary',?)) OR
                     (json_extract(a.payload,'$.source_format')='csharp' AND d.format='csharp'
                      AND d.compilation_signature=json_extract(p.value,'$.binding'))))) AS source_ready
            FROM json_each(?) p
            CROSS JOIN main.graph_assets a ON a.guid=json_extract(p.value,'$.guid') AND a.dirty=1
            CROSS JOIN prior.graph_assets old ON old.guid=a.guid AND old.path=a.path AND old.dirty=0
            CROSS JOIN prior.graph_collected_versions v ON v.guid=a.guid
            CROSS JOIN prior.observations o ON o.owner='asset:'||a.guid AND o.provider='unity' AND o.state='ready'
            LEFT JOIN prior.graph_documents d ON d.owner=o.owner
            WHERE a.path=json_extract(p.value,'$.path')
              AND NOT EXISTS (SELECT 1 FROM main.observations WHERE owner=o.owner AND provider='unity')
              AND NOT EXISTS (SELECT 1 FROM prior.graph_asset_failures f WHERE f.guid=a.guid)
              AND NOT EXISTS (SELECT 1 FROM prior.graph_excluded_nodes x WHERE x.id=o.owner)
              AND json_extract(v.payload,'$.stamp')=json_extract(p.value,'$.stamp')
              AND json_extract(v.payload,'$.dependency')=json_extract(p.value,'$.dependency')
              AND o.fingerprint=json_extract(v.payload,'$.dependency')
              AND (SELECT count(*) FROM prior.edges e WHERE e.owner=o.owner AND +e.provider='unity')
                    =json_extract(p.value,'$.dependency_count')
              AND NOT EXISTS (SELECT 1 FROM prior.edges e WHERE e.owner=o.owner AND +e.provider='unity'
                AND NOT EXISTS (SELECT 1 FROM main.graph_asset_paths t WHERE t.guid=substr(e.target,7)))
              AND json_extract(a.payload,'$.source_format')=json_extract(old.payload,'$.source_format')
              """,
            (_json(ANALYSIS_VERSION), serialized_documents.FORMAT, _json(proofs)),
        )
        reused = {
            row["guid"]: None
            if row["source_ready"]
            else {"stamp": row["stamp"], "dependency": row["fingerprint"]}
            for row in db.execute(
                "SELECT guid,source_ready,json_extract(version,'$.stamp') AS stamp,fingerprint FROM verified"
            )
        }
        if not reused:
            return reused
        for row in proofs:
            if row["guid"] in reused:
                budget.dependencies(row["dependency_count"])
                budget.admit_items(row["dependency_count"])
        db.execute("CREATE UNIQUE INDEX verified_owner ON verified(owner)")
        db.execute(
            "INSERT INTO main.observations SELECT owner,'unity',fingerprint,1,'ready',NULL FROM verified"
        )
        db.execute(
            "INSERT INTO main.edges SELECT e.id,e.owner,e.provider,e.target,e.kind,e.payload FROM verified v CROSS JOIN prior.edges e ON e.owner=v.owner "
            "AND +e.provider='unity' WHERE NOT EXISTS (SELECT 1 FROM main.graph_excluded_nodes x WHERE x.id=e.target)"
        )
        db.execute(
            "INSERT INTO main.graph_analysis SELECT owner,'unity','direct_asset_database_dependencies',1 FROM verified"
        )
        db.execute(
            "INSERT INTO main.graph_documents(owner,format,fingerprint,payload,compilation_signature) "
            "SELECT d.owner,d.format,d.fingerprint,d.payload,d.compilation_signature FROM verified v "
            "JOIN prior.graph_documents d ON d.owner=v.owner WHERE v.source_ready AND v.format<>'none'"
        )
        db.execute(
            "INSERT OR IGNORE INTO main.graph_changed_inputs SELECT owner FROM verified WHERE source_ready AND format<>'none'"
        )
        db.execute(
            "INSERT INTO main.graph_collected_versions SELECT guid,version FROM verified WHERE source_ready"
        )
        db.execute(
            "UPDATE main.graph_assets SET dirty=0 WHERE guid IN (SELECT guid FROM verified WHERE source_ready)"
        )
        workspace._set(db, "analysis_dirty", True)
        workspace.store._bump(db)
        return reused

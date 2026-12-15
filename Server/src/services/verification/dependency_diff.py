"""Stream dependency inventories and compare upstream consumers in their original graph."""

from contextlib import closing, nullcontext
from hashlib import sha256
import json
import os
from pathlib import Path
import re
import sqlite3
from tempfile import TemporaryDirectory

from cli.utils.play_scenario_analysis_io import safe_local_path
from services.verification.dependency_scan import (
    _APP_ID,
    _setup,
    checkpoint_path,
    scan_summary,
    slot_parser_version,
)


def _open_scan(db, path, schema):
    path = checkpoint_path(path)
    db.execute(f"ATTACH DATABASE ? AS {schema}", (path.as_uri() + "?mode=ro",))
    if db.execute(f"PRAGMA {schema}.application_id").fetchone()[0] != _APP_ID:
        raise ValueError("candidate_dependency_checkpoint_format_mismatch")
    summary = scan_summary(db, schema)
    _require_complete(summary, schema)
    return summary


def _require_complete(summary, schema):
    if summary["state"] != "complete":
        raise ValueError(
            f"candidate_dependency_scan_incomplete: resume {schema} root {summary['root']} "
            f"at page {summary['pages'] + 1}"
        )


def inventory(checkpoint):
    with closing(sqlite3.connect(":memory:", uri=True)) as db:
        _setup(db)
        db.execute("BEGIN")
        yield from inventory_rows(db, "selected", _open_scan(db, checkpoint, "selected"))


def inventory_rows(db, schema, summary):
    """Stream a complete inventory from the transaction that supplied its summary."""
    _require_complete(summary, schema)
    yield summary
    for row in db.execute(
        f"SELECT a.* FROM {schema}.assets a JOIN {schema}.reachable USING(node) ORDER BY path"
    ):
        yield {"kind": "asset", **dict(row)}
    for row in db.execute(
        f"SELECT e.* FROM {schema}.edges e JOIN {schema}.reachable r ON r.node=e.owner "
        "ORDER BY e.id"
    ):
        yield {"kind": "dependency", **dict(row)}
    for row in db.execute(f"SELECT * FROM {schema}.issues ORDER BY id"):
        yield {"kind": "unresolved", **dict(row)}
    for row in db.execute(
        f"SELECT id FROM {schema}.edges e WHERE NOT EXISTS "
        f"(SELECT 1 FROM {schema}.reachable r WHERE r.node=e.owner) ORDER BY id"
    ):
        yield {"kind": "unresolved", **dict(row), "reason": "unreachable_native_owner"}


def _side(db, side, other):
    # Compare an owner's outgoing relations only where both scans cover the owner.
    # A prefab that disappears from a scene's closure can still retain its own links.
    relation = "removed" if side == "baseline" else "added"
    membership = "left_closure" if side == "baseline" else "entered_closure"
    query = f"""
        SELECT DISTINCT e.owner, a.path AS owner_path, e.target, t.path AS target_path,
               CASE WHEN covered.node IS NULL THEN
                        CASE WHEN s.native_catalog_unfiltered=1 OR other_owner.node IS NOT NULL
                             THEN ? ELSE 'owner_visibility_unknown' END
                    WHEN s.native_catalog_unfiltered=1 OR other_target.node IS NOT NULL THEN ?
                    ELSE 'target_visibility_unknown' END AS change
        FROM {side}.edges e JOIN {side}.reachable r ON r.node=e.owner
        JOIN {side}.assets a ON a.node=e.owner JOIN {side}.assets t ON t.node=e.target
        LEFT JOIN {other}.reachable covered ON covered.node=e.owner
        CROSS JOIN {other}.scan s
        LEFT JOIN {other}.assets other_owner ON other_owner.node=e.owner
        LEFT JOIN {other}.assets other_target ON other_target.node=e.target
        WHERE covered.node IS NULL OR NOT EXISTS (
            SELECT 1 FROM {other}.edges n WHERE n.owner=e.owner AND n.target=e.target)
        ORDER BY e.owner,e.target
    """
    for row in db.execute(query, (membership, relation)):
        if row["change"] in (membership, relation):
            db.execute(
                "INSERT OR IGNORE INTO affected(side,owner) VALUES (?,?)", (side, row["owner"])
            )
        if row["change"] == relation:
            db.execute(
                "INSERT OR IGNORE INTO affected(side,owner) VALUES (?,?)", (other, row["owner"])
            )
        yield {"kind": "relation", "side": side, **dict(row)}


def _property_path(parts):
    # The first three elements identify the Unity class, file ID and YAML type wrapper.
    path = []
    for part in parts[3:]:
        if type(part) is int and part >= 0:
            path.append(f"Array.data[{part}]")
        elif isinstance(part, str) and (
            part.isidentifier()
            or ((match := re.fullmatch(r"<(.+)>k__BackingField", part)) and match[1].isidentifier())
        ):
            path.append(part)
        else:
            return None
    return ".".join(path) or None


def _locator(side, commit, node, path):
    return {"side": side, "commit": commit, "guid": node.removeprefix("asset:"), "path": path}


def _retargeted(db, commits):
    # A native AssetDatabase dependency has no field identity. Confirm an actual
    # object/document/field slot in each immutable Git blob before joining targets.
    baseline_parser = slot_parser_version(db, "baseline")
    if baseline_parser is not None and baseline_parser == slot_parser_version(db, "candidate"):
        # Identical blobs produce identical slots with the same parser. Keep the
        # owner lookups ahead of the potentially much larger slots table.
        sources = """
            baseline.reachable b
            CROSS JOIN candidate.reachable c ON c.node=b.node
            CROSS JOIN baseline.assets a ON a.node=b.node
            CROSS JOIN candidate.assets n ON n.node=b.node AND (
                a.source_hash IS NOT n.source_hash OR typeof(a.source_hash)<>'text'
                OR length(a.source_hash)<>64 OR length(CAST(a.source_hash AS BLOB))<>64
                OR a.source_hash GLOB '*[^0-9a-f]*')
            CROSS JOIN baseline.slots old ON old.owner=b.node
            CROSS JOIN candidate.slots new ON new.owner=old.owner AND new.field=old.field
        """
        order_owner = "b.node"
    else:
        sources = """
            baseline.slots old JOIN candidate.slots new USING(owner,field)
            JOIN baseline.reachable b ON b.node=old.owner
            JOIN candidate.reachable c ON c.node=new.owner
            JOIN baseline.assets a ON a.node=old.owner JOIN candidate.assets n ON n.node=new.owner
        """
        order_owner = "old.owner"
    query = f"""
        SELECT old.owner, a.path AS baseline_owner_path, n.path AS candidate_owner_path,
               old.field, old.target AS baseline_target, t.path AS baseline_target_path,
               new.target AS candidate_target, u.path AS candidate_target_path,
               a.source_hash AS baseline_source_hash, n.source_hash AS candidate_source_hash,
               old.file_id AS baseline_target_file_id, new.file_id AS candidate_target_file_id
        FROM {sources}
        JOIN baseline.assets t ON t.node=old.target JOIN candidate.assets u ON u.node=new.target
        WHERE CASE WHEN old.target<>new.target OR old.file_id<>new.file_id THEN
            EXISTS (SELECT 1 FROM baseline.edges e WHERE e.owner=old.owner AND e.target=old.target)
            AND EXISTS (SELECT 1 FROM candidate.edges e WHERE e.owner=new.owner AND e.target=new.target)
        END
        ORDER BY {order_owner},old.field
    """
    for row in db.execute(query):
        for side in ("baseline", "candidate"):
            db.execute(
                "INSERT OR IGNORE INTO affected(side,owner) VALUES (?,?)", (side, row["owner"])
            )
        field = json.loads(row["field"])
        property_path = _property_path(field)
        yield {
            "kind": "retargeted",
            **dict(row),
            "field": field,
            "editor_locators": [
                {
                    **_locator(side, commits[side], row["owner"], row[f"{side}_owner_path"]),
                    "local_file_id": field[1],
                    **(
                        {
                            "property_path": property_path,
                            "source_sha256": row[f"{side}_source_hash"],
                        }
                        if property_path
                        else {"field_status": "owner_only"}
                    ),
                }
                for side in ("baseline", "candidate")
            ],
            "evidence": "committed_serialized_slot_with_native_dependency_on_each_side",
        }


def _consumers(db, side, summary):
    owner_count = db.execute("SELECT count(*) FROM affected WHERE side=?", (side,)).fetchone()[0]
    nodes, edges = summary["reachable_assets"], summary["scanned_edges"]
    limit = 0
    if owner_count >= 16 and type(nodes) is int and nodes > 0 and type(edges) is int and edges >= 0:
        # A forward walk can visit every reachable node and edge. Reduce the
        # candidate budget in dense graphs using counts already read for the report.
        limit = min(32, owner_count // 4, owner_count * nodes // (nodes + edges))
    if limit:
        if nodes > 32 * owner_count:
            # A LIMIT on matches cannot bound the number of unrelated assets
            # inspected before the first scene. Restrict sparse diffs up front.
            yield from _shared_consumers(db, side, owner_count)
            return
        # Probe at most one more candidate than we are willing to walk. For
        # small changes keep the indexed reverse searches without scanning assets.
        candidates = db.execute(
            f"SELECT a.node,a.path FROM {side}.reachable r CROSS JOIN {side}.assets a USING(node) "
            "WHERE lower(a.path) LIKE '%.unity' OR lower(a.path) LIKE '%.prefab' LIMIT ?",
            (limit + 1,),
        ).fetchall()
        if len(candidates) > limit:
            yield from _shared_consumers(db, side, owner_count)
        else:
            yield from _forward_consumers(db, side, candidates)
        return

    yield from _reverse_consumers(db, side)


def _reverse_consumers(db, side):
    for (owner,) in db.execute("SELECT owner FROM affected WHERE side=? ORDER BY owner", (side,)):
        query = f"""
            WITH RECURSIVE upstream(node) AS (
                SELECT ? UNION SELECT e.owner FROM upstream u JOIN {side}.edges e ON e.target=u.node
                JOIN {side}.reachable r ON r.node=e.owner)
            SELECT a.node,a.path,o.path AS owner_path FROM upstream u
            JOIN {side}.assets a ON a.node=u.node JOIN {side}.assets o ON o.node=?
            WHERE a.node=? OR lower(a.path) LIKE '%.unity' OR lower(a.path) LIKE '%.prefab'
            ORDER BY a.path
        """
        for row in db.execute(query, (owner, owner, owner)):
            yield {"kind": "consumer", "side": side, "owner": owner, **dict(row)}


def _shared_consumers(db, side, owner_count):
    """Restrict traversal to ancestors of a change and spill sparse result masks.

    The checkpoint connection uses file-backed temporary storage. Only one
    recursive walk is active at once, independent of the number of consumers.
    """
    db.execute("CREATE TEMP TABLE ancestors(node TEXT PRIMARY KEY) WITHOUT ROWID")
    db.execute(
        "CREATE TEMP TABLE roots(block INTEGER,bit INTEGER,node TEXT,path TEXT,PRIMARY KEY(block,bit)) WITHOUT ROWID"
    )
    db.execute(
        "CREATE TEMP TABLE coverage(owner TEXT,block INTEGER,mask INTEGER,PRIMARY KEY(owner,block)) WITHOUT ROWID"
    )
    try:
        db.execute(
            f"""WITH RECURSIVE upstream(node) AS (
            SELECT owner FROM affected WHERE side=?
            UNION SELECT e.owner FROM upstream u JOIN {side}.edges e ON e.target=u.node
            JOIN {side}.reachable r ON r.node=e.owner)
            INSERT INTO ancestors SELECT node FROM upstream""",
            (side,),
        )
        # A wide fan-in can put thousands of prefabs above one shared
        # dependency. Do not walk that tail once per prefab for a small diff.
        upstream_count = db.execute(f"""SELECT count(*) FROM ancestors u CROSS JOIN {side}.assets a USING(node)
            WHERE lower(a.path) LIKE '%.unity' OR lower(a.path) LIKE '%.prefab'""").fetchone()[0]
        if upstream_count > owner_count:
            yield from _reverse_consumers(db, side)
            return
        candidates = db.execute(f"""SELECT a.node,a.path FROM ancestors u CROSS JOIN {side}.assets a USING(node)
            WHERE lower(a.path) LIKE '%.unity' OR lower(a.path) LIKE '%.prefab' ORDER BY a.path,a.node""")
        for i, (node, path) in enumerate(candidates):
            block, index = divmod(i, 63)
            bit = 1 << index
            db.execute("INSERT INTO roots VALUES (?,?,?,?)", (block, bit, node, path))
            db.execute(
                f"""WITH RECURSIVE downstream(node) AS (
                SELECT ? UNION SELECT e.target FROM downstream d
                JOIN {side}.reachable r ON r.node=d.node JOIN {side}.edges e ON e.owner=r.node
                JOIN ancestors a ON a.node=e.target)
                INSERT INTO coverage SELECT o.owner,?,? FROM downstream d CROSS JOIN affected o
                WHERE o.side=? AND o.owner=d.node
                ON CONFLICT(owner,block) DO UPDATE SET mask=mask | excluded.mask""",
                (node, block, bit, side),
            )
        for owner, owner_path in db.execute(
            f"SELECT o.owner,a.path FROM affected o JOIN {side}.assets a ON a.node=o.owner WHERE o.side=? ORDER BY o.owner",
            (side,),
        ):
            # Insert the owner's own locator into the sorted stream once.
            pending = True
            base = {"kind": "consumer", "side": side, "owner": owner, "owner_path": owner_path}
            for node, path in db.execute(
                "SELECT r.node,r.path FROM coverage c CROSS JOIN roots r "
                "WHERE c.owner=? AND r.block=c.block AND c.mask & r.bit ORDER BY c.block,r.bit",
                (owner,),
            ):
                if node == owner:
                    continue
                if pending and (owner_path, owner) < (path, node):
                    yield {**base, "node": owner, "path": owner_path}
                    pending = False
                yield {**base, "node": node, "path": path}
            if pending:
                yield {**base, "node": owner, "path": owner_path}
    finally:
        for table in ("coverage", "roots", "ancestors"):
            db.execute(f"DROP TABLE temp.{table}")


def _forward_consumers(db, side, candidates):
    # Store one mask per affected owner. Even overlapping scenes need only one
    # live recursive walk and no temporary table of (scene, visited node) pairs.
    for index, (node, _) in enumerate(candidates):
        db.execute(
            f"""
            WITH RECURSIVE downstream(node) AS (
                SELECT ? UNION SELECT e.target FROM downstream d
                JOIN {side}.reachable r ON r.node=d.node JOIN {side}.edges e ON e.owner=r.node)
            UPDATE affected SET consumer_mask=consumer_mask | ?
            WHERE side=? AND owner IN (SELECT node FROM downstream)
            """,
            (node, 1 << index, side),
        )
    for owner, owner_path, mask in db.execute(
        f"SELECT o.owner,a.path,o.consumer_mask FROM affected o JOIN {side}.assets a "
        "ON a.node=o.owner WHERE o.side=? ORDER BY o.owner",
        (side,),
    ):
        consumers = [(owner_path, owner)]
        for index, (node, path) in enumerate(candidates):
            if mask & (1 << index) and node != owner:
                consumers.append((path, node))
        for path, node in sorted(consumers):
            yield {
                "kind": "consumer",
                "side": side,
                "owner": owner,
                "node": node,
                "path": path,
                "owner_path": owner_path,
            }


def compare_scans(baseline, candidate):
    with closing(sqlite3.connect(":memory:", uri=True)) as db:
        _setup(db)
        db.execute("BEGIN")
        before = _open_scan(db, baseline, "baseline")
        after = _open_scan(db, candidate, "candidate")
        if before["root_node"] != after["root_node"]:
            raise ValueError("candidate_dependency_root_guid_mismatch")
        for schema in ("baseline", "candidate"):
            if db.execute(
                f"SELECT 1 FROM {schema}.issues WHERE reason NOT IN "
                "('outside_selected_asset_types','outside_observed_native_dependencies') "
                "LIMIT 1"
            ).fetchone():
                raise ValueError(
                    f"candidate_dependency_comparison_partial: recollect unresolved {schema} "
                    "native references for this root"
                )
        db.execute(
            "CREATE TEMP TABLE affected(side TEXT,owner TEXT,consumer_mask INTEGER DEFAULT 0,"
            "PRIMARY KEY(side,owner))"
        )
        yield {
            "schema_version": 1,
            "kind": "verification_dependency_diff",
            "baseline": before,
            "candidate": after,
            "coverage": "observed_native_dependencies_under_selected_root",
        }
        commits = {"baseline": before["commit"], "candidate": after["commit"]}
        for side, other in (("baseline", "candidate"), ("candidate", "baseline")):
            for row in _side(db, side, other):
                yield {
                    **row,
                    "editor_locators": [
                        _locator(side, commits[side], row["owner"], row["owner_path"])
                    ],
                }
        yield from _retargeted(db, commits)
        for side, summary in (("baseline", before), ("candidate", after)):
            for row in _consumers(db, side, summary):
                yield {
                    **row,
                    "editor_locators": [_locator(side, commits[side], row["node"], row["path"])],
                }


def publish_rows(output, rows):
    """Publish only a complete JSONL export. A failed comparison leaves no result."""
    path = safe_local_path(output)
    path.parent.mkdir(parents=True, exist_ok=True)
    rows_written = 0
    digest = sha256()
    with TemporaryDirectory(dir=path.parent) as staging:
        temporary = safe_local_path(Path(staging) / "report")
        iterator = iter(rows)
        # A suspended inventory or comparison holds a read transaction on its checkpoints.
        source = closing(iterator) if hasattr(iterator, "close") else nullcontext(iterator)
        with source as records, temporary.open("xb") as stream:
            for row in records:
                encoded = (json.dumps(row, sort_keys=True, ensure_ascii=False) + "\n").encode()
                if stream.write(encoded) != len(encoded):
                    raise OSError("Short dependency report write")
                digest.update(encoded)
                rows_written += 1
            stream.flush()
            os.fsync(stream.fileno())
        os.link(temporary, safe_local_path(path))
    return {"rows": rows_written, "sha256": digest.hexdigest()}

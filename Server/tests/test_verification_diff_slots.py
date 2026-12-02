"""Retargeted slots preserve exhaustive comparison for checkpoints with unknown provenance."""

from contextlib import closing
import json
import sqlite3

import pytest

from services.verification.dependency_diff import _retargeted
from services.verification.dependency_scan import _initialize, _record_scan_metadata, _setup


@pytest.fixture
def diff_db(tmp_path):
    with closing(sqlite3.connect(":memory:")) as db:
        _setup(db)
        for side in ("baseline", "candidate"):
            path = tmp_path / side
            with closing(sqlite3.connect(path)) as checkpoint, checkpoint:
                _setup(checkpoint)
                _initialize(checkpoint)
                checkpoint.execute("INSERT INTO scan(id,pages) VALUES (1,1)")
                _record_scan_metadata(checkpoint, None, 1, None)
            db.execute(f"ATTACH DATABASE ? AS {side}", (str(path),))
        db.execute("CREATE TEMP TABLE affected(side,owner,PRIMARY KEY(side,owner))")
        yield db


def _owners(db, count, slots):
    fields = [json.dumps(["21", "1", "Material", f"field{i}"]) for i in range(slots)]
    for side in ("baseline", "candidate"):
        owners = [f"Owner{i:03}" for i in range(count)]
        db.executemany(
            f"INSERT INTO {side}.assets VALUES (?,?,?,NULL)",
            ((node, f"Assets/{side}/{node}.asset", "a" * 64) for node in [*owners, "Target"]),
        )
        db.executemany(f"INSERT INTO {side}.reachable VALUES (?)", ((node,) for node in owners))
        db.executemany(
            f"INSERT INTO {side}.edges VALUES (?,?,'Target')", ((node, node) for node in owners)
        )
        db.executemany(
            f"INSERT INTO {side}.slots VALUES (?,?,'Target','10')",
            ((node, field) for node in owners for field in fields),
        )


def _results(db):
    return list(_retargeted(db, {"baseline": "base", "candidate": "head"}))


def _measured_results(db):
    samples = 0

    def count():
        nonlocal samples
        samples += 1
        return 0

    db.set_progress_handler(count, 100)
    try:
        return _results(db), samples
    finally:
        db.set_progress_handler(None, 0)


def test_sparse_changed_slots_equal_exhaustive_diff_with_less_sql_work(diff_db):
    db = diff_db
    _owners(db, 80, 100)
    # One subasset retarget, two owners missing coverage and two missing native edges.
    db.execute("UPDATE candidate.slots SET file_id='11' WHERE owner<'Owner005'")
    db.execute("UPDATE candidate.assets SET source_hash=? WHERE node<'Owner005'", ("b" * 64,))
    db.execute("DELETE FROM baseline.reachable WHERE node='Owner001'")
    db.execute("DELETE FROM candidate.reachable WHERE node='Owner002'")
    db.execute("DELETE FROM candidate.edges WHERE owner='Owner003'")
    db.execute("DELETE FROM baseline.edges WHERE owner='Owner004'")
    optimized, fast_steps = _measured_results(db)
    db.execute("PRAGMA candidate.user_version=0")
    exhaustive, exhaustive_steps = _measured_results(db)
    assert optimized == exhaustive
    assert len(optimized) == 100 and {row["owner"] for row in optimized} == {"Owner000"}
    assert fast_steps * 3 < exhaustive_steps


@pytest.mark.parametrize(
    "downgrade",
    [
        "PRAGMA baseline.user_version=0",
        "DROP TABLE candidate.scan_metadata",
        "UPDATE candidate.scan_metadata SET slot_parser_version=99",
        "UPDATE baseline.scan_metadata SET pages=0",
    ],
)
def test_uncertain_parser_compares_slots_even_when_source_hashes_match(diff_db, downgrade):
    _owners(diff_db, 1, 1)
    diff_db.execute("UPDATE candidate.slots SET file_id='11'")
    diff_db.execute(downgrade)
    (row,) = _results(diff_db)
    assert (row["baseline_target_file_id"], row["candidate_target_file_id"]) == ("10", "11")


@pytest.mark.parametrize("bad_hash", [None, "short", "g" * 64, "a" * 64 + "\x00", b"a" * 64])
def test_invalid_matching_hashes_still_compare_slots(diff_db, bad_hash):
    _owners(diff_db, 1, 1)
    for side in ("baseline", "candidate"):
        diff_db.execute(f"UPDATE {side}.assets SET source_hash=?", (bad_hash,))
    diff_db.execute("UPDATE candidate.slots SET file_id='11'")
    assert len(_results(diff_db)) == 1

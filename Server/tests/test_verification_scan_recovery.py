"""Recover checkpoint and report writes through the dependency-scan CLI."""

from contextlib import closing, contextmanager
import errno
from hashlib import sha256
import json
from pathlib import Path
import sqlite3
from types import SimpleNamespace

import pytest

from services.verification import dependency_diff, dependency_scan
from .test_verification_dependency_scan import _assets, _commit, _large_pages, _material, _ok, _scan


@pytest.fixture
def two_pages(tmp_path):
    project = tmp_path / "project"
    paths = [f"Assets/Item-{index}.asset" for index in range(26)]
    _assets(project, paths)
    (project / paths[0]).write_bytes(_material(1))
    commit = _commit(project)
    pages = _large_pages(tmp_path, paths)
    checkpoint = tmp_path / "scan.sqlite"
    return (project, commit, paths[0], checkpoint), pages


def test_missing_checkpoint_inspection_does_not_create_a_database(two_pages):
    scan, _ = two_pages
    checkpoint = scan[-1]

    result = _scan(*scan)

    assert result.exit_code == 1 and "supply page 1" in result.output
    assert not list(checkpoint.parent.glob(checkpoint.name + "*"))


@pytest.mark.parametrize("journal_mode", ["delete", "wal"])
def test_checkpoint_inspection_reads_committed_snapshot_during_reserved_write(
    two_pages, monkeypatch, journal_mode
):
    scan, pages = two_pages
    expected = _ok(_scan(*scan, pages[:1]))
    setup = dependency_scan._setup

    def no_busy_wait(db):
        setup(db)
        db.execute("PRAGMA busy_timeout=0")

    monkeypatch.setattr(dependency_scan, "_setup", no_busy_wait)
    with closing(sqlite3.connect(scan[-1])) as writer:
        assert writer.execute(f"PRAGMA journal_mode={journal_mode}").fetchone() == (journal_mode,)
        writer.execute("BEGIN IMMEDIATE")
        writer.execute("UPDATE scan SET scanned_edges=999")

        assert _ok(_scan(*scan)) == expected


def test_checkpoint_inspection_and_export_validate_application_and_selection(two_pages, tmp_path):
    scan, pages = two_pages
    _ok(_scan(*scan, pages))
    project, commit, root, checkpoint = scan
    foreign = tmp_path / "foreign.sqlite"
    with closing(sqlite3.connect(foreign)) as db:
        db.execute("CREATE TABLE scan (commit_id TEXT, root TEXT)")
    output = tmp_path / "inventory.jsonl"

    for selection, error in (
        ((project, commit, root, foreign), "checkpoint_format_mismatch"),
        ((project, "f" * 40, root, checkpoint), "checkpoint_selection_mismatch"),
        ((project, commit, "Assets/Other.asset", checkpoint), "checkpoint_selection_mismatch"),
    ):
        result = _scan(*selection, output=output)
        assert result.exit_code == 1 and error in result.output
        assert not output.exists()


def _legacy_layout(db):
    db.executescript("""
        ALTER TABLE reachable RENAME TO current_reachable;
        CREATE TABLE reachable (node TEXT PRIMARY KEY);
        INSERT INTO reachable SELECT * FROM current_reachable;
        DROP TABLE current_reachable;
        ALTER TABLE slots RENAME TO current_slots;
        CREATE TABLE slots (owner TEXT, field TEXT, target TEXT, file_id TEXT,
                            PRIMARY KEY(owner, field));
        INSERT INTO slots SELECT * FROM current_slots;
        DROP TABLE current_slots;
        PRAGMA user_version=0;
        """)


def test_new_checkpoint_finalizes_stats_once_and_persists_compact_tables(
    two_pages, tmp_path, monkeypatch
):
    scan, pages = two_pages
    calculate = dependency_scan._closure_stats
    calculations = []

    def observe(db, schema):
        stats = calculate(db, schema)
        calculations.append(stats)
        return stats

    monkeypatch.setattr(dependency_scan, "_closure_stats", observe)
    output = tmp_path / "initial.jsonl"
    summary = _ok(_scan(*scan, pages, output))
    for page in pages:
        page.unlink()

    retry = tmp_path / "retry.jsonl"
    assert _ok(_scan(*scan, output=retry)) == summary
    assert retry.read_bytes() == output.read_bytes()
    assert calculations == [(summary["closure_source_revision"], 26, 0)]
    with closing(sqlite3.connect(scan[-1])) as db:
        for table in ("reachable", "slots"):
            with pytest.raises(sqlite3.OperationalError, match="no such column: rowid"):
                db.execute(f"SELECT rowid FROM {table}")


@pytest.mark.parametrize("metadata", ["absent", "unversioned", "stale_pages", "malformed"])
def test_untrusted_final_metadata_is_recomputed_once_for_export(
    two_pages, tmp_path, monkeypatch, metadata
):
    scan, pages = two_pages
    original = tmp_path / "initial.jsonl"
    expected = _ok(_scan(*scan, pages, original))
    with closing(sqlite3.connect(scan[-1])) as db, db:
        if metadata in {"absent", "unversioned"}:
            _legacy_layout(db)
        if metadata == "absent":
            db.execute("DROP TABLE scan_metadata")
        elif metadata == "unversioned":
            db.execute("UPDATE scan_metadata SET closure_source_revision=?", ("0" * 64,))
        elif metadata == "stale_pages":
            db.execute("UPDATE scan_metadata SET pages=1, closure_source_revision=?", ("0" * 64,))
        else:
            db.execute("UPDATE scan_metadata SET closure_source_revision='invalid'")
    before = scan[-1].read_bytes()
    calculate = dependency_scan._closure_stats
    calculations = []

    def observe(db, schema):
        stats = calculate(db, schema)
        calculations.append(stats)
        return stats

    monkeypatch.setattr(dependency_scan, "_closure_stats", observe)
    output = tmp_path / "inventory.jsonl"

    assert _ok(_scan(*scan, output=output)) == expected
    assert output.read_bytes() == original.read_bytes()
    assert scan[-1].read_bytes() == before
    assert calculations == [(expected["closure_source_revision"], 26, 0)]


@pytest.mark.parametrize("history", ["current", "legacy", "missing_watermark", "older_parser"])
def test_resumed_checkpoint_records_parser_only_if_it_covered_every_page(two_pages, history):
    scan, pages = two_pages
    _ok(_scan(*scan, pages[:1]))
    with closing(sqlite3.connect(scan[-1])) as db, db:
        if history == "legacy":
            _legacy_layout(db)
            db.execute("DROP TABLE scan_metadata")
        elif history == "missing_watermark":
            db.execute("UPDATE scan_metadata SET pages=0")
        elif history == "older_parser":
            db.execute("UPDATE scan_metadata SET slot_parser_version=0")
    pages[0].unlink()

    summary = _ok(_scan(*scan, pages[1:]))

    assert summary["state"] == "complete" and summary["reachable_assets"] == 26
    with closing(sqlite3.connect(scan[-1])) as db:
        db.row_factory = sqlite3.Row
        assert (dependency_scan.slot_parser_version(db) is not None) == (history == "current")
        assert db.execute("SELECT count(*) FROM slots").fetchone()[0] == 1
        assert tuple(
            db.execute("SELECT pages, closure_source_revision FROM scan_metadata").fetchone()
        ) == (2, summary["closure_source_revision"])
        if history == "legacy":
            for table in ("reachable", "slots"):
                assert db.execute(f"SELECT rowid FROM {table} LIMIT 1").fetchone()


def test_finalize_failure_rolls_back_the_last_page_and_its_reachable_rows(two_pages):
    scan, pages = two_pages
    partial = _ok(_scan(*scan, pages[:1]))
    with closing(sqlite3.connect(scan[-1])) as db:
        db.execute("""
            CREATE TRIGGER refuse_final_stats BEFORE INSERT ON scan_metadata
            WHEN NEW.closure_source_revision IS NOT NULL
            BEGIN SELECT RAISE(ABORT, 'simulated final stats failure'); END
            """)

    failed = _scan(*scan, pages[1:])

    assert failed.exit_code == 1 and "simulated final stats failure" in failed.output
    assert _ok(_scan(*scan)) == partial
    with closing(sqlite3.connect(scan[-1])) as db:
        assert db.execute("SELECT 1 FROM reachable LIMIT 1").fetchone() is None
        db.execute("DROP TRIGGER refuse_final_stats")
    assert _ok(_scan(*scan, pages[1:]))["state"] == "complete"


def test_checkpoint_export_stays_on_database_that_admitted_supplied_pages(
    two_pages, tmp_path, monkeypatch
):
    scan, pages = two_pages
    project, commit, root, checkpoint = scan
    _ok(_scan(*scan, pages[:1]))
    original_query = json.loads(pages[1].read_bytes())["data"]["query_id"]
    replacement = tmp_path / "replacement.sqlite"
    replacement_page = tmp_path / "replacement.json"
    document = json.loads(pages[0].read_bytes())
    document["data"].update(query_id="c" * 32, next_cursor=None, edges=[])
    replacement_page.write_bytes(json.dumps(document).encode())
    _ok(_scan(project, commit, root, replacement, [replacement_page]))
    connect = sqlite3.connect
    opened_checkpoint = False

    def replace_checkpoint_on_reopen(database, *args, **kwargs):
        nonlocal opened_checkpoint
        if database == checkpoint or str(database).partition("?")[0] == checkpoint.as_uri():
            if opened_checkpoint:
                replacement.replace(checkpoint)
            opened_checkpoint = True
        return connect(database, *args, **kwargs)

    monkeypatch.setattr(sqlite3, "connect", replace_checkpoint_on_reopen)
    output = tmp_path / "inventory.jsonl"

    summary = _ok(_scan(*scan, pages[1:], output))

    header = json.loads(output.read_bytes().splitlines()[0])
    assert summary["query_id"] == header["query_id"] == original_query
    assert summary["reachable_assets"] == header["reachable_assets"] == 26


def test_sqlite_full_rolls_back_only_the_uncommitted_page(two_pages, tmp_path, monkeypatch):
    scan, pages = two_pages
    confirmed = _ok(_scan(*scan, pages[:1]))
    # Force the real pager to request more blocks than the simulated volume allows.
    document = json.loads(pages[1].read_bytes())
    document["data"]["edges"].extend({"id": f"extra-{i}"} for i in range(2000))
    pages[1].write_bytes(json.dumps(document).encode())
    setup = dependency_scan._setup

    def limited_volume(db):
        setup(db)
        count = db.execute("PRAGMA page_count").fetchone()[0]
        db.execute(f"PRAGMA max_page_count={count}")

    output = tmp_path / "inventory.jsonl"
    with monkeypatch.context() as fault:
        fault.setattr(dependency_scan, "_setup", limited_volume)
        result = _scan(*scan, pages[1:], output)
    assert result.exit_code == 1 and "full" in result.output
    assert not output.exists()
    assert _ok(_scan(*scan)) == confirmed
    pages[0].unlink()  # Recovery must not reopen the previously admitted input.
    resumed = _ok(_scan(*scan, pages[1:], output))
    assert resumed["pages"] == 2 and resumed["issues"] == 2000
    assert resumed["inventory"]["sha256"] == sha256(output.read_bytes()).hexdigest()
    repeated = _ok(_scan(*scan, pages[1:]))
    assert repeated == {key: value for key, value in resumed.items() if key != "inventory"}


@pytest.mark.parametrize("failure", ["short_write", "delayed_enospc"])
def test_report_failure_preserves_confirmed_export_and_resumes_without_inputs(
    two_pages, tmp_path, monkeypatch, failure
):
    scan, pages = two_pages
    previous = tmp_path / "confirmed.jsonl"
    complete = _ok(_scan(*scan, pages, previous))
    expected = previous.read_bytes()
    for page in pages:
        page.unlink()
    output = tmp_path / "retry.jsonl"
    original_open = Path.open
    # Keep the real generator reachable across the retry, just as a traceback can.
    retained = []
    inventory = dependency_diff.inventory_rows

    def retained_inventory(db, schema, summary):
        rows = inventory(db, schema, summary)
        retained.append(rows)
        return rows

    @contextmanager
    def short_writer(path, mode):
        with original_open(path, mode) as stream:
            yield SimpleNamespace(write=lambda row: stream.write(row[:-1]))

    def open_file(path, mode="r", *args, **kwargs):
        if path.name == "report" and mode == "xb":
            return short_writer(path, mode)
        return original_open(path, mode, *args, **kwargs)

    def full(_fd):
        raise OSError(errno.ENOSPC, "No space left on device")

    with monkeypatch.context() as fault:
        fault.setattr(dependency_diff, "inventory_rows", retained_inventory)
        if failure == "short_write":
            fault.setattr(Path, "open", open_file)
        else:
            fault.setattr(dependency_diff.os, "fsync", full)
        failed = _scan(*scan, output=output)
    assert failed.exit_code == 1
    assert len(retained) == 1
    assert (
        "Short dependency report write" if failure == "short_write" else "No space left"
    ) in failed.output
    assert not output.exists() and previous.read_bytes() == expected
    assert _ok(_scan(*scan, output=output)) == complete
    assert output.read_bytes() == expected

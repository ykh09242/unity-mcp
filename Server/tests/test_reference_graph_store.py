"""Persistence and publication races for generated and declared references."""

from tests.lifecycle import FixtureProgress
from tests.timing import watchdog_timeout

import sqlite3
from contextlib import closing, contextmanager
from concurrent.futures import ThreadPoolExecutor
import os
from pathlib import Path
import subprocess
import sys
import threading
import time

import pytest

from services.reference_graph.store import (
    Edge,
    GraphScope,
    GraphStore,
    Observation,
    RevisionConflict,
)

SCOPE = GraphScope("user-a", "editor-a", "project-a")


@pytest.fixture
def graph(tmp_path):
    return GraphStore(tmp_path / "graph.sqlite", SCOPE)


def test_initial_wal_transition_retries_real_writer_lock(graph, monkeypatch):
    retry_started = threading.Event()
    sleep = time.sleep

    def record_retry(seconds):
        retry_started.set()
        sleep(seconds)

    monkeypatch.setattr("services.reference_graph.store.time.sleep", record_retry)
    with closing(sqlite3.connect(graph.path)) as writer:
        assert writer.execute("PRAGMA journal_mode=DELETE").fetchone()[0] == "delete"
        writer.execute("BEGIN IMMEDIATE")
        with ThreadPoolExecutor(max_workers=1) as pool:
            future = pool.submit(graph._ensure_wal)
            try:
                assert retry_started.wait(timeout=watchdog_timeout())
                assert not future.done()
            finally:
                writer.rollback()
            future.result(timeout=watchdog_timeout())
    with closing(sqlite3.connect(graph.path)) as reopened:
        assert reopened.execute("PRAGMA journal_mode").fetchone()[0] == "wal"


def test_last_connection_may_remove_sidecars_during_ownership_check(graph, monkeypatch):
    keeper = sqlite3.connect(graph.path)
    keeper.execute("SELECT * FROM graph_meta").fetchall()
    wal = Path(str(graph.path) + "-wal")
    assert wal.exists()
    exists = Path.exists

    def close_after_existence(path, *args, **kwargs):
        result = exists(path, *args, **kwargs)
        if path == wal and result:
            keeper.close()
        return result

    monkeypatch.setattr(Path, "exists", close_after_existence)
    try:
        assert graph.status()["backend"] == "sqlite"
    finally:
        keeper.close()


def publish(graph, owner, fingerprint, targets, provider="unity"):
    source_version = next(
        source["version"] for source in graph.sources() if source["provider"] == provider
    )
    generation = graph.observe(
        owner, provider, fingerprint, path=f"Assets/{owner}.asset", source_version=source_version
    )
    assert graph.publish(owner, provider, generation, [Edge(t, "serialized") for t in targets])
    return generation


def test_late_worker_cannot_overwrite_newer_file_revision(graph):
    old = graph.observe("a", "code", "old")
    current = graph.observe("a", "code", "new")
    assert not graph.publish("a", "code", old, [Edge("wrong", "resources")])
    assert graph.publish("a", "code", current, [Edge("right", "resources")])
    assert [e["target"] for e in graph.query("a")["edges"]] == ["right"]


def test_duplicate_event_is_noop_and_pending_work_survives_restart(graph):
    generation = publish(graph, "a", "same", ["b"])
    revision = graph.status()["revision"]
    assert graph.observe("a", "unity", "same") == generation
    assert graph.status()["revision"] == revision
    graph.observe("c", "code", "pending")
    reopened = GraphStore(graph.path, SCOPE)
    assert [(job["owner"], job["provider"]) for job in reopened.pending()] == [("c", "code")]


def test_failed_scan_retains_previous_edges_with_explicit_staleness(graph):
    publish(graph, "a", "old", ["b"])
    generation = graph.observe("a", "unity", "changed")
    assert graph.fail("a", "unity", generation, "source unavailable")
    edge = graph.query("a")["edges"][0]
    assert edge["target"] == "b"
    assert edge["stale"] is True
    assert graph.status()["errors"] == 1


def test_deletion_keeps_incoming_edges_and_rejects_predelete_publication(graph):
    generation = publish(graph, "a", "a1", ["b"])
    publish(graph, "b", "b1", ["a"])
    graph.delete("a")
    assert not graph.publish("a", "unity", generation, [Edge("c", "serialized")])
    assert graph.query("a")["edges"] == []
    incoming = graph.query("a", direction="incoming")["edges"]
    assert len(incoming) == 1
    assert incoming[0]["owner"] == "b"
    assert incoming[0]["target_exists"] is False


def test_deletion_marks_previously_unobserved_target_as_missing(graph):
    publish(graph, "a", "v1", ["unseen"])
    graph.delete("unseen")
    assert graph.query("unseen", direction="incoming")["edges"][0]["target_exists"] is False


def test_old_external_enumeration_cannot_register_new_owner_under_new_grant(graph):
    graph.set_source("external:settings", {"root": "before"}, expected_version=0)
    graph.set_source("external:settings", {"root": "after"}, expected_version=1)
    with pytest.raises(RevisionConflict):
        graph.observe("new-owner", "external:settings", "old-evidence", source_version=1)
    assert graph.pending() == []
    graph.observe("new-owner", "external:settings", "new-evidence", source_version=2)
    assert graph.pending()[0]["source_version"] == 2


def test_changed_rules_reject_previously_unseen_code_analyzed_under_old_rules(graph):
    graph.put_rule("wrapper", {"call": "Assets.Load", "scheme": "resources"}, expected_version=0)
    with pytest.raises(RevisionConflict):
        graph.observe("new-script", "code", "same-bytes", rules_revision=0)
    rules = graph.rules_state()
    graph.observe("new-script", "code", "same-bytes", rules_revision=rules["revision"])
    assert graph.pending()[0]["rules_revision"] == rules["revision"]


def test_publication_failure_rolls_back_all_previous_edges(graph):
    publish(graph, "a", "old", ["b"])
    generation = graph.observe("a", "unity", "new")

    def broken_stream():
        yield Edge("c", "serialized")
        raise OSError("cancelled file read")

    with pytest.raises(OSError):
        graph.publish("a", "unity", generation, broken_stream())
    assert [e["target"] for e in graph.query("a")["edges"]] == ["b"]
    assert graph.pending()[0]["generation"] == generation


def test_batch_publication_preserves_newer_source_and_publishes_other_sources(graph):
    first, second = graph.observe_batch(
        [Observation("a", "unity", "old"), Observation("b", "unity", "current")]
    )
    graph.observe("a", "unity", "new")
    assert graph.publish_batch(
        [
            ("a", "unity", first, [Edge("wrong", "serialized")]),
            ("b", "unity", second, [Edge("right", "serialized")]),
        ]
    ) == [False, True]
    assert graph.query("a")["edges"] == []
    assert graph.query("b")["edges"][0]["target"] == "right"


def test_process_exit_during_publication_recovers_previous_committed_edges(graph):
    publish(graph, "a", "old", ["b"])
    graph.observe("a", "unity", "pending")
    program = """
import os, sys
sys.path.insert(0, sys.argv[1])
from pathlib import Path
from services.reference_graph.store import Edge, GraphScope, GraphStore
store = GraphStore(Path(sys.argv[2]), GraphScope('user-a', 'editor-a', 'project-a'))
def interrupted():
    yield Edge('uncommitted', 'serialized')
    os._exit(77)
store.publish('a', 'unity', 2, interrupted())
"""
    result = subprocess.run(
        [sys.executable, "-c", program, str(Path(__file__).parents[1] / "src"), str(graph.path)],
        check=False,
        capture_output=True,
        text=True,
        timeout=30,
    )
    assert result.returncode == 77, result.stderr
    recovered = GraphStore(graph.path, SCOPE)
    assert recovered.query("a")["edges"][0]["target"] == "b"
    assert recovered.pending()[0]["generation"] == 2


def test_concurrent_sessions_share_only_their_exact_scope_and_serialize_writes(tmp_path):
    def update(index):
        store = GraphStore.open(tmp_path, SCOPE)
        publish(store, f"owner-{index}", "v1", ["target"])

    with ThreadPoolExecutor(max_workers=4) as executor:
        list(executor.map(update, range(12)))
    store = GraphStore.open(tmp_path, SCOPE)
    assert len(store.query("target", direction="incoming")["edges"]) == 12
    moved = store.path.with_name("moved.sqlite")
    store.path.rename(moved)
    assert GraphStore(moved, SCOPE).status()["ready"] == 12


def test_pending_scope_owner_cannot_create_main_before_acquiring_ownership(tmp_path, monkeypatch):
    from services.reference_graph import storage_budget

    path = tmp_path / (SCOPE.key + ".sqlite")
    scope_lock = Path(str(path) + ".lock")
    requested = threading.Event()
    file_lock = storage_budget.file_lock

    @contextmanager
    def record_lock_request(candidate):
        if candidate == scope_lock:
            requested.set()
        with file_lock(candidate):
            yield

    monkeypatch.setattr(storage_budget, "file_lock", record_lock_request)
    with ThreadPoolExecutor(max_workers=1) as executor:
        with file_lock(scope_lock):
            pending = executor.submit(GraphStore.open, tmp_path, SCOPE)
            assert requested.wait(timeout=watchdog_timeout())
            assert not path.exists(), "A pending opener created main before owning orphan preflight"
            other = GraphStore.open(tmp_path, GraphScope("other", "editor-a", "project-a"))
            assert other.status()["backend"] == "sqlite"
        assert pending.result(timeout=watchdog_timeout()).status()["backend"] == "sqlite"


def test_current_store_reopens_while_writer_holds_scope_ownership(graph):
    from services.reference_graph.storage_budget import file_lock

    with file_lock(Path(str(graph.path) + ".lock")):
        assert GraphStore(graph.path, SCOPE).status()["backend"] == "sqlite"


@pytest.mark.parametrize("hardlink", [False, True], ids=["symlink", "hardlink"])
def test_new_scope_refuses_linked_ownership_file(tmp_path, hardlink):
    path = tmp_path / (SCOPE.key + ".sqlite")
    scope_lock = Path(str(path) + ".lock")
    target = tmp_path / "operator.lock"
    evidence = b"operator lock evidence"
    target.write_bytes(evidence)
    if hardlink:
        os.link(target, scope_lock)
    else:
        try:
            scope_lock.symlink_to(target)
        except (OSError, NotImplementedError):
            pytest.skip("Symlink creation is unavailable for this account")

    with pytest.raises(ValueError, match="linked|regular"):
        GraphStore.open(tmp_path, SCOPE)
    assert target.read_bytes() == evidence
    assert not path.exists()
    assert not (tmp_path / ".storage.sqlite").exists()


@pytest.mark.parametrize("suffix", ["-wal", "-shm", "-journal"])
def test_orphan_sidecar_is_preserved_without_creating_main(tmp_path, suffix):
    path = tmp_path / (SCOPE.key + ".sqlite")
    sidecar = Path(str(path) + suffix)
    evidence = b"operator must retain orphaned evidence\x00\xff"
    sidecar.write_bytes(evidence)

    with pytest.raises(ValueError, match="Preserve orphaned"):
        GraphStore.open(tmp_path, SCOPE)
    assert sidecar.read_bytes() == evidence
    assert not path.exists()
    assert not (tmp_path / ".storage.sqlite").exists()


def test_concurrent_processes_publish_to_the_same_new_scope(tmp_path):
    program = """
from pathlib import Path
import sys
from services.reference_graph.store import Edge, GraphScope, GraphStore
store = GraphStore.open(Path(sys.argv[1]), GraphScope('user-a', 'editor-a', 'project-a'))
store.put_declaration(sys.argv[2], sys.argv[2], Edge('target', 'declared'), expected_version=0)
"""

    def update(index):
        result = subprocess.run(
            [sys.executable, "-c", program, str(tmp_path), str(index)],
            capture_output=True,
            text=True,
            check=False,
            timeout=watchdog_timeout(),
        )
        assert result.returncode == 0, result.stderr

    with ThreadPoolExecutor(max_workers=4) as executor:
        list(executor.map(update, range(12)))
    store = GraphStore.open(tmp_path, SCOPE)
    assert len(store.query("target", direction="incoming")["edges"]) == 12
    assert len(store.declarations()) == 12


def test_source_revocation_hides_cached_edges_and_rejects_old_worker(graph):
    graph.set_source("external:settings", {"include": ["GameData/**"]}, expected_version=0)
    generation = publish(graph, "config", "v1", ["prefab"], provider="external:settings")
    graph.set_source("external:settings", {}, expected_version=1, enabled=False)
    assert graph.query("prefab", direction="incoming")["edges"] == []
    assert not graph.publish("config", "external:settings", generation, [Edge("prefab", "config")])
    assert graph.pending() == []


def test_source_configuration_change_invalidates_existing_worker(graph):
    graph.set_source("external:settings", {"include": ["before/**"]}, expected_version=0)
    publish(graph, "config", "initial", ["previous-root-asset"], provider="external:settings")
    old = graph.observe("config", "external:settings", "unchanged", source_version=1)
    graph.set_source("external:settings", {"include": ["after/**"]}, expected_version=1)
    assert not graph.publish("config", "external:settings", old, [Edge("before", "config")])
    assert graph.pending()[0]["generation"] > old
    assert graph.query("previous-root-asset", direction="incoming")["edges"] == []


def test_moving_unchanged_file_updates_observation_path(graph):
    old = graph.observe("a", "unity", "same-bytes", path="Assets/Before.asset")
    current = graph.observe("a", "unity", "same-bytes", path="Assets/After.asset")
    assert current > old
    assert graph.pending()[0]["path"] == "Assets/After.asset"


def test_deleted_and_recreated_declaration_cannot_accept_old_update(graph):
    graph.put_declaration("rule", "a", Edge("first", "declared"), expected_version=0)
    graph.remove_declaration("rule", expected_version=1)
    graph.put_declaration("rule", "a", Edge("second", "declared"), expected_version=2)
    with pytest.raises(RevisionConflict):
        graph.put_declaration("rule", "a", Edge("late", "declared"), expected_version=1)
    assert graph.declarations()[0]["version"] == 3


def test_manual_declarations_survive_rebuild_and_require_matching_version(graph):
    publish(graph, "a", "v1", ["generated"])
    evidence = '한😀\n"\\'
    graph.put_declaration(
        "rule-1", "a", Edge("manual", "declared", evidence=evidence), expected_version=0
    )
    with pytest.raises(RevisionConflict):
        graph.put_declaration("rule-1", "a", Edge("lost", "declared"), expected_version=0)
    reopened = GraphStore(graph.path, SCOPE)
    with reopened._connect() as db:
        payloads = db.execute(
            "SELECT CAST(d.payload AS BLOB),CAST(e.payload AS BLOB) FROM declarations d "
            "JOIN edges e ON e.id='declared:'||d.id WHERE d.id='rule-1'"
        ).fetchone()
    assert payloads[0] == payloads[1]
    assert reopened.declarations()[0]["edge"]["evidence"] == evidence
    graph.rebuild()
    assert [e["target"] for e in graph.query("a")["edges"]] == ["manual"]
    assert graph.query("a")["edges"][0]["confidence"] == "declared"
    assert graph.declarations()[0]["version"] == 1
    with pytest.raises(RevisionConflict):
        graph.remove_declaration("rule-1", expected_version=0)
    graph.remove_declaration("rule-1", expected_version=1)
    assert graph.query("a")["edges"] == []


def test_paginated_fanout_is_complete_and_rejects_mixed_revision(graph):
    publish(graph, "a", "v1", [f"target-{i}" for i in range(2101)])
    seen = set()
    cursor = None
    progress = FixtureProgress(2101 + 32, "store fanout fixture")
    while True:
        progress.step(cursor)
        page = graph.query("a", limit=100, cursor=cursor)
        seen.update(e["target"] for e in page["edges"])
        cursor = page["next_cursor"]
        if cursor is None:
            break
    assert len(seen) == 2101
    first = graph.query("a", limit=2)
    publish(graph, "a", "v2", ["new"])
    with pytest.raises(RevisionConflict):
        graph.query("a", limit=2, cursor=first["next_cursor"])


@pytest.mark.parametrize(
    "scope",
    [
        GraphScope("other", "editor-a", "project-a"),
        GraphScope("user-a", "other", "project-a"),
        GraphScope("user-a", "editor-a", "other"),
    ],
)
def test_graph_identity_prevents_cross_scope_database_reuse(graph, scope):
    with pytest.raises(ValueError, match="identity"):
        GraphStore(graph.path, scope)
    assert GraphStore(graph.path, SCOPE).status()["revision"] == 0


def test_scope_keys_separate_data_grants_and_cursors(tmp_path):
    first = GraphStore.open(tmp_path, SCOPE)
    second = GraphStore.open(tmp_path, GraphScope("user-b", "editor-a", "project-a"))
    assert first.path != second.path
    first.set_source("external:settings", {"root": "allowed"}, expected_version=0)
    assert not any(source["provider"] == "external:settings" for source in second.sources())
    publish(first, "a", "v1", ["b", "c"])
    publish(second, "a", "v1", ["d", "e"])
    cursor = first.query("a", limit=1)["next_cursor"]
    with pytest.raises(ValueError, match="cursor"):
        second.query("a", cursor=cursor)
    assert {edge["target"] for edge in second.query("a")["edges"]} == {"d", "e"}


def test_unowned_database_is_preserved(tmp_path):
    path = tmp_path / "unrelated.sqlite"
    with closing(sqlite3.connect(path)) as connection:
        connection.execute("CREATE TABLE unrelated(value)")
        connection.commit()
    before = path.read_bytes()
    with pytest.raises(ValueError, match="owned"):
        GraphStore(path, SCOPE)
    assert path.read_bytes() == before


def test_symlink_store_path_cannot_write_outside_owned_directory(tmp_path):
    actual = tmp_path / "actual"
    actual.mkdir()
    link = tmp_path / "link"
    try:
        link.symlink_to(actual, target_is_directory=True)
    except (OSError, NotImplementedError):
        pytest.skip("Symlink creation is unavailable for this account")
    with pytest.raises(ValueError, match="link"):
        GraphStore(link / "graph.sqlite", SCOPE)
    assert list(actual.iterdir()) == []


def test_optional_lookup_indexes_retry_after_capacity_recovers(tmp_path, monkeypatch):
    from services.reference_graph.workspace import GraphWorkspace
    from services.reference_graph.storage_budget import StorageBudgetError
    from contextlib import contextmanager

    scope = GraphScope("user", "editor", "project")
    store = GraphStore.open(tmp_path, scope)
    GraphWorkspace(store)
    store.put_declaration("saved", "owner", Edge("target", "declared"), expected_version=0)
    expected = {
        "rules_enabled",
        "external_edges_provider",
        "observations_provider",
        "graph_analysis_provider",
        "graph_issues_provider",
        "graph_policy_version",
    }
    with store._connect(write=True) as db:
        for name in expected:
            db.execute("DROP INDEX " + name)
    original = GraphStore._connect

    @contextmanager
    def constrained(self, *args, **kwargs):
        with original(self, *args, **kwargs) as db:
            yield db
            if (
                kwargs.get("write")
                and db.execute(
                    "SELECT 1 FROM sqlite_master WHERE name IN ('rules_enabled','graph_analysis_provider')"
                ).fetchone()
            ):
                raise StorageBudgetError("fixture index capacity")

    with monkeypatch.context() as limited:
        limited.setattr(GraphStore, "_connect", constrained)
        reopened = GraphStore.open(tmp_path, scope)
        GraphWorkspace(reopened)
        assert reopened.query("owner")["edges"][0]["target"] == "target"
        with reopened._connect() as db:
            assert not expected.intersection(
                r[0] for r in db.execute("SELECT name FROM sqlite_master")
            )
    recovered = GraphStore.open(tmp_path, scope)
    GraphWorkspace(recovered)
    with recovered._connect() as db:
        assert expected.issubset(r[0] for r in db.execute("SELECT name FROM sqlite_master"))
        assert (
            "rules_enabled"
            in db.execute(
                "EXPLAIN QUERY PLAN SELECT * FROM rules WHERE COALESCE(json_extract(payload,'$.enabled'),1) ORDER BY id"
            ).fetchone()[3]
        )


def test_optional_indexes_need_room_for_all_missing_roots(tmp_path, monkeypatch):
    from contextlib import contextmanager

    store = GraphStore.open(tmp_path, GraphScope("user", "editor", "project"))
    with store._connect(write=True) as db:
        db.execute("DROP INDEX rules_enabled")
        db.execute("DROP INDEX external_edges_provider")
    connect = store._connect
    ddl = []
    room = 65

    @contextmanager
    def limited(**options):
        with connect(**options) as db:
            if options.get("write"):
                used = (
                    db.execute("PRAGMA page_count").fetchone()[0]
                    - db.execute("PRAGMA freelist_count").fetchone()[0]
                )
                db.execute(f"PRAGMA max_page_count={used + room}")
                db.set_trace_callback(
                    lambda sql: ddl.append(sql) if sql.startswith("CREATE INDEX") else None
                )
            yield db

    monkeypatch.setattr(store, "_connect", limited)
    store._ensure_store_indexes()
    store._ensure_store_indexes()
    assert not ddl
    # Two roots fit but their contents do not leave the reserve. A long idle
    # interval alone must not trigger the same DDL and rollback.
    import time

    with connect(write=True) as db:
        db.executemany(
            "INSERT INTO edges VALUES (?,?,'external:batch',?,'manual','{}')",
            ((str(i), "a", "b") for i in range(1000)),
        )
    room = 66
    store._ensure_store_indexes()
    assert ddl
    ddl.clear()
    now = time.monotonic()
    with monkeypatch.context() as later:
        later.setattr(time, "monotonic", lambda: now + 61)
        store._ensure_store_indexes()
    assert not ddl
    room = 128
    store._ensure_store_indexes()
    assert ddl
    with connect() as db:
        assert {"rules_enabled", "external_edges_provider"} <= {
            r[0] for r in db.execute("SELECT name FROM sqlite_master")
        }

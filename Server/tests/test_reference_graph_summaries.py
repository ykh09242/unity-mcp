"""Aggregate summaries stay exact across transactions and independent writers."""

from contextlib import contextmanager
from concurrent.futures import ThreadPoolExecutor
import threading

import pytest

from services.reference_graph.store import Edge, GraphScope, GraphStore
from services.reference_graph.workspace import GraphWorkspace


@pytest.fixture
def graph(tmp_path):
    store = GraphStore.open(tmp_path, GraphScope("user", "editor", "project"))
    workspace = GraphWorkspace(store)
    assert workspace.acquire("worker")
    asset = {
        "guid": "a",
        "path": "Assets/A.prefab",
        "source_format": "none",
        "addressables": "ready",
        "addressables_version": "1",
    }
    workspace.record_page("worker", [asset], {}, "scan")
    generation = store.observe("a", "code", "1")
    store.publish("a", "code", generation, [Edge("b", "load")])
    return store, workspace, asset


def test_unchanged_summaries_skip_repeated_aggregates(graph, monkeypatch):
    store, workspace, _ = graph
    statements = []
    connect = store._connect

    @contextmanager
    def traced(**kwargs):
        with connect(**kwargs) as db:
            db.set_trace_callback(statements.append)
            yield db

    monkeypatch.setattr(store, "_connect", traced)
    for read in (store.status, workspace.counts, workspace.provider_status):
        first = read()
        statements.clear()
        assert read() == first
        assert not any("count(*)" in sql.lower() for sql in statements)


def test_only_changed_inputs_rescan_after_another_writer_commits(graph, monkeypatch):
    store, workspace, asset = graph
    other = GraphWorkspace(GraphStore(store.path, store.scope))
    statements = []
    connect = store._connect

    @contextmanager
    def traced(**kwargs):
        with connect(**kwargs) as db:
            db.set_trace_callback(statements.append)
            yield db

    monkeypatch.setattr(store, "_connect", traced)

    def read():
        statements.clear()
        status, counts, providers = store.status(), workspace.counts(), workspace.provider_status()
        aggregates = [sql for sql in statements if "count(*)" in sql.lower()]
        return status, counts, providers["addressables"], aggregates

    before, original_counts, original_provider, scans = read()
    assert len(scans) == 6
    other.store.put_declaration("manual", "a", Edge("c", "uses"), expected_version=0)
    status, counts, provider, scans = read()
    assert status == {**before, "revision": before["revision"] + 1}
    assert (counts, provider, scans) == (original_counts, original_provider, [])

    other.store.observe("other", "code", "1")
    status, counts, provider, scans = read()
    assert status["pending"] == 1
    assert (counts, provider) == (original_counts, original_provider)
    assert len(scans) == 1 and "FROM observations" in scans[0]

    other.clean_asset("worker", asset["guid"])
    _, counts, _, scans = read()
    assert counts["dirty_assets"] == 0
    assert len(scans) == 1 and "WHERE dirty=1" in scans[0]
    other.fail_asset("worker", asset, ValueError("unavailable"))
    status, counts, _, scans = read()
    assert (status["errors"], counts["unresolved"], counts["failed_assets"]) == (1, 1, 1)
    assert len(scans) == 3
    assert all(
        any(table in sql for sql in scans)
        for table in ("observations", "graph_issues", "graph_asset_failures")
    )

    other.record_page("worker", [{**asset, "addressables_version": "2"}], {}, "scan2", force=False)
    _, _, provider, scans = read()
    assert provider["versions"] == ["2"]
    assert len(scans) == 1 and "FROM graph_addressables" in scans[0]
    other.set_policy({"exclude": ["Assets/**"]}, expected_version=0)
    status, counts, provider, _ = read()
    assert (
        status["ready"],
        status["errors"],
        counts["assets"],
        counts["unresolved"],
        provider["states"],
    ) == (0, 0, 0, 0, {})


def test_legacy_database_observation_and_writable_clock_migration(graph):
    store, workspace, _ = graph
    before = store.status(), workspace.counts(), workspace.provider_status()
    with store._connect(write=True) as db:
        triggers = db.execute(
            "SELECT name FROM sqlite_master WHERE type='trigger' AND name GLOB 'graph_summary_*'"
        ).fetchall()
        for (trigger,) in triggers:
            db.execute(f"DROP TRIGGER {trigger}")
        db.execute("DROP TABLE graph_summary_generations")

    passive = GraphWorkspace(GraphStore(store.path, store.scope, read_only=True))
    assert (passive.store.status(), passive.counts(), passive.provider_status()) == before
    with passive.store._connect() as db:
        assert not db.execute(
            "SELECT 1 FROM sqlite_master WHERE name='graph_summary_generations'"
        ).fetchone()

    migrated = GraphWorkspace(GraphStore(store.path, store.scope))
    assert (migrated.store.status(), migrated.counts(), migrated.provider_status()) == before
    migrated.store.observe("new", "code", "1")
    assert passive.store.status()["pending"] == 1
    reopened = GraphWorkspace(GraphStore(store.path, store.scope))
    assert reopened.store.status()["pending"] == 1


def test_reclaim_hidden_rows_preserves_clocks_and_unexcluding_a_visible_issue_refreshes_it(graph):
    store, workspace, _ = graph
    other = GraphStore(store.path, store.scope)
    with other._connect(write=True) as db:
        db.execute("INSERT INTO observations VALUES ('retired','runtime:old','x',1,'ready',NULL)")
        db.execute("INSERT INTO graph_excluded_nodes VALUES ('retired',''),('issue-only','')")
        db.execute("INSERT INTO graph_issues VALUES ('issue-only','code',0,'{}')")
    assert workspace.counts()["unresolved"] == 0
    with other._connect(write=True) as db:
        before = dict(db.execute("SELECT name,generation FROM graph_summary_generations"))
        db.execute("DELETE FROM graph_excluded_nodes WHERE id='retired'")
        db.execute("DELETE FROM observations WHERE owner='retired'")
        assert dict(db.execute("SELECT name,generation FROM graph_summary_generations")) == before
        db.execute("DELETE FROM graph_excluded_nodes WHERE id='issue-only'")
    assert workspace.counts()["unresolved"] == 1


def test_summary_copies_and_other_writer_invalidation(graph):
    store, workspace, asset = graph
    status = store.status()
    counts = workspace.counts()
    providers = workspace.provider_status()
    status["ready"] = -1
    counts["dirty_assets"] = -1
    providers["addressables"]["states"]["ready"] = -1
    providers["addressables"]["versions"].append("wrong")
    assert store.status()["ready"] == 1
    assert workspace.counts()["dirty_assets"] == 1
    assert workspace.provider_status()["addressables"]["versions"] == ["1"]
    other = GraphWorkspace(GraphStore(store.path, store.scope))
    revision = store.status()["revision"]
    other.clean_asset("worker", asset["guid"])
    # Cleaning doesn't invalidate graph cursors but must invalidate counts.
    assert store.status()["revision"] == revision
    assert workspace.counts()["dirty_assets"] == 0
    other.fail_asset("worker", asset, ValueError("unavailable"))
    assert workspace.counts()["failed_assets"] == 1
    assert store.status()["errors"] == 1
    other.clean_asset("worker", asset["guid"])
    assert workspace.counts()["failed_assets"] == 0
    other.record_page("worker", [{**asset, "addressables": "unavailable"}], {}, "scan2")
    assert workspace.provider_status()["addressables"]["errors"] == 1
    other.remove_path("worker", asset["path"])
    assert workspace.counts()["assets"] == 0
    assert workspace.provider_status()["addressables"]["states"] == {}


def test_summary_rollback_and_source_policy_changes(graph, monkeypatch):
    store, workspace, asset = graph
    original = workspace.counts()
    write = workspace._write

    @contextmanager
    def rollback(owner):
        with write(owner) as db:
            yield db
            raise RuntimeError("rollback")

    with monkeypatch.context() as patch:
        patch.setattr(workspace, "_write", rollback)
        with pytest.raises(RuntimeError):
            workspace.clean_asset("worker", asset["guid"])
    assert workspace.counts() == original
    workspace.set_source("external:sample", {}, expected_version=0)
    other = GraphStore(store.path, store.scope)
    generation = other.observe("external-owner", "external:sample", "1", source_version=1)
    other.publish("external-owner", "external:sample", generation, [])
    assert store.status()["ready"] == 2
    other.set_source("external:sample", {}, expected_version=1, enabled=False)
    assert store.status()["ready"] == 1
    workspace.set_policy({"exclude": ["Assets/**"]}, expected_version=0)
    assert workspace.counts() == {
        "assets": 0,
        "dirty_assets": 0,
        "failed_assets": 0,
        "unresolved": 0,
    }
    assert workspace.provider_status()["addressables"]["states"] == {}
    assert store.status()["ready"] == 0


def test_old_reader_cannot_poison_new_revision_summary(graph, monkeypatch):
    store, _, _ = graph
    connect = store._connect
    reached, resume = threading.Event(), threading.Event()
    first = True

    class PausedConnection:
        def __init__(self, db):
            self.db = db

        def execute(self, sql, *args):
            nonlocal first
            if "GROUP BY o.state" in sql and first:
                first = False
                reached.set()
                assert resume.wait(10)
            return self.db.execute(sql, *args)

    @contextmanager
    def paused(**kwargs):
        with connect(**kwargs) as db:
            yield PausedConnection(db)

    monkeypatch.setattr(store, "_connect", paused)
    with ThreadPoolExecutor(max_workers=1) as pool:
        old = pool.submit(store.status)
        try:
            assert reached.wait(5)
            other = GraphStore(store.path, store.scope)
            other.observe("new", "code", "1")
            current = store.status()
            assert current["pending"] == 1
        finally:
            resume.set()
        assert old.result()["pending"] == 0
    assert store.status() == current


def test_replaced_database_with_same_revision_does_not_reuse_summary(graph, tmp_path):
    import os

    store, workspace, _ = graph
    before = store.status()
    workspace.counts()
    workspace.provider_status()
    replacement = GraphStore(tmp_path / "replacement.sqlite", store.scope)
    GraphWorkspace(replacement)
    with replacement._connect(write=True) as db:
        db.execute("UPDATE graph_meta SET revision=?", (before["revision"],))
    os.replace(replacement.path, store.path)
    assert store.status()["ready"] == 0
    assert workspace.counts()["assets"] == 0
    assert workspace.provider_status()["addressables"]["states"] == {}


def test_progress_and_external_verification_do_not_rescan_workspace_counts(graph, monkeypatch):
    store, workspace, _ = graph
    workspace.set_source("external:sample", {}, expected_version=0)
    assert workspace.acquire("worker")
    before = workspace.counts()
    statements = []
    connect = store._connect

    @contextmanager
    def traced(**kwargs):
        with connect(**kwargs) as db:
            db.set_trace_callback(statements.append)
            yield db

    monkeypatch.setattr(store, "_connect", traced)
    workspace.set_progress("worker", {"phase": "idle"})
    workspace.external_scan(
        "worker",
        {"provider": "external:sample", "version": 1},
        {"state": "verified_at_scan", "last_verified_at": 123},
    )
    assert workspace.counts() == before
    assert not any("count(*)" in sql.lower() for sql in statements)
    assert workspace.provider_status()["external:sample"]["last_verified_at"] == 123
    workspace.external_scan(
        "worker",
        {"provider": "external:sample", "version": 1},
        {"state": "error", "last_verified_at": 456},
    )
    assert workspace.provider_status()["external:sample"]["state"] == "error"


def test_repeated_clean_keeps_summary_generation_and_cached_counts(graph):
    store, workspace, asset = graph
    workspace.clean_asset("worker", asset["guid"])
    generation = workspace.state("summary_generation")
    counts = workspace.counts()
    workspace.clean_asset("worker", asset["guid"])
    workspace.clean_asset("worker", "absent")
    assert workspace.state("summary_generation") == generation
    assert workspace.counts() == counts
    assert store.status()["ready"] == 1


def test_replacement_between_identity_check_and_open_rejects_cached_counts(
    graph, tmp_path, monkeypatch
):
    import os
    import sqlite3
    from services.reference_graph.store import RevisionConflict

    store, _, _ = graph
    before = store.status()
    replacement = GraphStore(tmp_path / "replacement-race.sqlite", store.scope)
    GraphWorkspace(replacement)
    with replacement._connect(write=True) as db:
        db.execute("UPDATE graph_meta SET revision=?", (before["revision"],))
    connect = sqlite3.connect
    replaced = False

    def replace_before_open(path, *args, **kwargs):
        nonlocal replaced
        if path == store.path and not replaced:
            replaced = True
            os.replace(replacement.path, store.path)
        return connect(path, *args, **kwargs)

    monkeypatch.setattr(sqlite3, "connect", replace_before_open)
    with pytest.raises(RevisionConflict, match="database changed"):
        store.status()
    assert replaced
    assert store.status()["ready"] == 0

"""Derived state and recovery share the graph's identity and SQLite transaction."""

import time
import json
from contextlib import contextmanager

import pytest

from services.reference_graph.analysis import Analysis
from services.reference_graph.store import (
    Edge,
    GraphScope,
    GraphStore,
    Observation,
    RevisionConflict,
)
from services.reference_graph.workspace import GraphWorkspace


@pytest.mark.parametrize(
    "glob", ["Assets/Ignore/**", "Assets/a?b*/*.json", "**/Config", "Assets", "a/*/?", "?/x**/y"]
)
def test_glob_literal_shortcut_preserves_nfa(glob):
    from services.reference_graph.external import _pattern

    pattern = _pattern(glob)
    for path in (
        "Assets",
        "Assets/Ignore",
        "Assets/Ignore/",
        "Assets/Ignore/first",
        "Assets/axb2/f.json",
        "Config",
        "Path/Config",
        "a/b/c",
        "a/xx/y",
        "a/x/y",
        "a/x\\/y",
        "a/x\ny",
    ):
        assert pattern.fullmatch(path) == (len(pattern.tokens) in pattern._states(path))


@pytest.fixture
def workspace(tmp_path):
    store = GraphStore.open(tmp_path, GraphScope("user", "editor", "project"))
    result = GraphWorkspace(store)
    assert result.acquire("worker")
    return result


def test_diagnostics_keyset_pages_are_scope_revision_and_owner_bound(workspace, tmp_path):
    # Given ordered issues spanning provider boundaries.
    with workspace.store._connect(write=True) as db:
        db.executemany(
            "INSERT INTO sources VALUES (?,1,?,'{}')", [("alpha", 1), ("az", 0), ("beta", 1)]
        )
        db.executemany(
            "INSERT INTO graph_issues VALUES ('owner',?,?,?)",
            [
                (provider, ordinal, json.dumps({"number": index}))
                for index, (provider, ordinal) in enumerate(
                    (p, n) for p in ("alpha", "beta") for n in range(3)
                )
            ],
        )
        db.executemany("INSERT INTO graph_issues VALUES ('owner',?,0,'{}')", [("ay",), ("az",)])
    first = workspace.diagnostics("owner", limit=2)
    cursor = first["next_cursor"]
    # When a continuation is reused, it gives the same next page.
    second = workspace.diagnostics("owner", cursor=cursor, limit=2)
    assert workspace.diagnostics("owner", cursor=cursor, limit=2) == second
    third = workspace.diagnostics("owner", cursor=second["next_cursor"], limit=2)
    assert [i["number"] for p in (first, second, third) for i in p["issues"]] == list(range(6))
    assert third["next_cursor"] is None
    legacy = workspace.diagnostics("owner", offset=2, revision=first["revision"], limit=2)
    assert legacy["issues"] == second["issues"]
    # Then a cursor cannot cross owner, database scope, or graph revision.
    with pytest.raises(ValueError, match="cursor"):
        workspace.diagnostics("different", cursor=cursor)
    other = GraphWorkspace(
        GraphStore.open(tmp_path / "other", GraphScope("other", "editor", "project"))
    )
    with pytest.raises(ValueError, match="cursor"):
        other.diagnostics("owner", cursor=cursor)
    with workspace.store._connect(write=True) as db:
        workspace.store._bump(db)
    with pytest.raises(RevisionConflict):
        workspace.diagnostics("owner", cursor=cursor)


def test_diagnostics_keyset_traversal_has_bounded_sql_work(workspace, monkeypatch):
    # Given 20,100 visible issues and two large disabled-provider ranges.
    with workspace.store._connect(write=True) as db:
        db.execute("INSERT INTO sources VALUES ('provider',1,1,'{}')")
        db.executemany(
            "INSERT INTO sources VALUES (?,1,0,'{}')", [("inactive-before",), ("retired",)]
        )
        db.executemany(
            "INSERT INTO graph_issues VALUES ('owner',?,?,'{}')",
            ((provider, i) for provider in ("inactive-before", "retired") for i in range(50000)),
        )
        db.executemany(
            "INSERT INTO graph_issues VALUES ('owner','provider',?,?)",
            [(i, json.dumps({"number": i})) for i in range(20000)],
        )
        db.executemany(
            "INSERT INTO graph_issues VALUES ('owner','unity',?,?)",
            [(i, json.dumps({"number": i})) for i in range(20000, 20100)],
        )
    original_connect = workspace.store._connect
    steps = 0

    def tick():
        nonlocal steps
        steps += 1
        return 0

    @contextmanager
    def counted_connect(*args, **kwargs):
        with original_connect(*args, **kwargs) as db:
            db.set_progress_handler(tick, 1)
            try:
                yield db
            finally:
                db.set_progress_handler(None, 0)

    monkeypatch.setattr(workspace.store, "_connect", counted_connect)
    # When traversed completely twice, each page does work proportional to its rows.
    for _ in range(2):
        cursor, seen, costs = None, [], []
        for _ in range(201):
            steps = 0
            page = workspace.diagnostics("owner", cursor=cursor, limit=100)
            costs.append(steps)
            seen.extend(item["number"] for item in page["issues"])
            cursor = page["next_cursor"]
            if cursor is None:
                break
        assert seen == list(range(20100))
        assert max(costs) < 12000, costs
        # Permit statement preparation and final-page differences, not offset scans.
        assert max(costs[2:]) < min(costs[2:]) * 2, costs


def test_diagnostics_keyset_keeps_long_identifiers_out_of_cursor(workspace):
    # Given deliverable rows whose owner/provider would overflow a cursor token.
    owner, provider = "owner" * 1000, "provider" * 1000
    with workspace.store._connect(write=True) as db:
        db.execute("INSERT INTO sources VALUES (?,1,1,'{}')", (provider,))
        db.executemany(
            "INSERT INTO graph_issues VALUES (?,?,?,'{}')", [(owner, provider, i) for i in range(3)]
        )
    # When seeking to the next page, the compact cursor remains reusable.
    page = workspace.diagnostics(owner, limit=1)
    assert len(page["next_cursor"]) <= 2048
    for _ in range(2):
        page = workspace.diagnostics(owner, limit=1, cursor=page["next_cursor"])
        assert len(page["issues"]) == 1
    assert page["next_cursor"] is None


def test_diagnostics_cursor_delivery_can_borrow_read_snapshot(workspace):
    # Given diagnostics delivered inside the service's shared read snapshot.
    with workspace.store.read_snapshot():
        # When a page needs cursor encoding, it must not initialize query storage.
        assert workspace.diagnostics("owner")["next_cursor"] is None


def test_diagnostics_cursor_rejects_out_of_range_row_before_sqlite_binding(workspace):
    from services.reference_graph.queries import decode_cursor, encode_cursor

    with workspace.store._connect(write=True) as db:
        db.executemany("INSERT INTO graph_issues VALUES ('owner','unity',?,'{}')", [(0,), (1,)])
    cursor = workspace.diagnostics("owner", limit=1)["next_cursor"]
    position = decode_cursor(workspace.store.scope.key, cursor)
    position["row"] = 2**63
    with pytest.raises(ValueError, match="cursor"):
        workspace.diagnostics("owner", cursor=encode_cursor(workspace.store.scope.key, position))


def row(guid="a" * 32, path="Assets/Resources/Fixture.prefab"):
    return {
        "guid": guid,
        "path": path,
        "kind": "asset",
        "source_format": "none",
        "keys": [{"scheme": "resources", "value": "Fixture"}],
    }


@pytest.mark.parametrize("path", ["Assets/Root", "Assets/한글", "Assets/🎮"])
def test_remove_path_uses_indexed_exact_and_descendant_ranges(workspace, monkeypatch, path):
    paths = [
        path,
        path + "/child.prefab",
        path + "/deep/child.prefab",
        path + "Sibling/a.prefab",
        path + "0/a.prefab",
    ]
    workspace.record_page(
        "worker", [row(f"{i:032x}", value) for i, value in enumerate(paths)], {}, "scan"
    )
    workspace.record_page(
        "worker",
        [row(f"{i:032x}", f"Assets/Noise/{i}.prefab") for i in range(10, 2010)],
        {},
        "scan",
    )
    statements = []
    connect = workspace.store._connect
    with connect(write=True) as connection:
        # A policy-hidden identity can exist only in the path catalog.
        connection.execute("DELETE FROM graph_assets WHERE guid=?", (f"{1:032x}",))

    @contextmanager
    def capture(**kwargs):
        with connect(**kwargs) as connection:
            connection.set_trace_callback(statements.append)
            yield connection

    monkeypatch.setattr(workspace.store, "_connect", capture)
    workspace.remove_path("worker", path)
    with connect(write=True) as connection:
        remaining = {item[0] for item in connection.execute("SELECT path FROM graph_asset_paths")}
        assert not set(paths[:3]) & remaining
        assert set(paths[3:]) <= remaining
        selection = next(
            sql for sql in statements if sql.startswith("SELECT guid FROM graph_assets WHERE path=")
        )
        plan = [item[3] for item in connection.execute("EXPLAIN QUERY PLAN " + selection)]
        assert not any(
            "SCAN graph_assets" in item or "SCAN graph_asset_paths" in item for item in plan
        ), plan
        assert sum("SEARCH" in item for item in plan) >= 4, plan
        # SQLite may count statement preparation in progress callbacks. Prepare
        # once before comparing execution work with and without unrelated rows.
        assert not connection.execute(selection).fetchall()
        steps = 0

        def tick():
            nonlocal steps
            steps += 1
            return 0

        connection.set_progress_handler(tick, 1)
        assert not connection.execute(selection).fetchall()
        connection.set_progress_handler(None, 0)
        assert steps < 200, steps
        large_steps = steps
        # A forced-scan control demonstrates that these unrelated rows would
        # exceed the same work budget if the indexed ranges regressed.
        scan_selection = selection.replace(
            "graph_assets WHERE", "graph_assets NOT INDEXED WHERE"
        ).replace("graph_asset_paths WHERE", "graph_asset_paths NOT INDEXED WHERE")
        assert not connection.execute(scan_selection).fetchall()
        steps = 0
        connection.set_progress_handler(tick, 1)
        assert not connection.execute(scan_selection).fetchall()
        connection.set_progress_handler(None, 0)
        assert steps > 10 * max(large_steps, 200), (steps, large_steps)
        for table in ("graph_assets", "graph_asset_paths"):
            connection.execute(
                "DELETE FROM " + table + " WHERE path>=? AND path<?",
                ("Assets/Noise/", "Assets/Noise0"),
            )
        steps = 0
        connection.set_progress_handler(tick, 1)
        assert not connection.execute(selection).fetchall()
        connection.set_progress_handler(None, 0)
        assert large_steps <= steps + 20, (large_steps, steps)


def test_same_path_replacement_rolls_back_identity_retirement_with_failed_page(workspace):
    original = row()
    workspace.record_page("worker", [original], {}, "before")

    def interrupted():
        yield row("b" * 32, original["path"])
        raise OSError("interrupted page")

    with pytest.raises(OSError, match="interrupted page"):
        workspace.record_page("worker", interrupted(), {}, "after")
    assert workspace.catalog() == [original]
    assert workspace.dirty_assets() == [original]


def test_legacy_external_diagnostics_redact_raw_keys_without_changing_native_issues(workspace):
    # Given old persisted external diagnostics and ordinary native diagnostics.
    with workspace.store._connect(write=True) as connection:
        connection.execute(
            "INSERT INTO sources(provider,config,version,enabled) VALUES (?,?,?,?)",
            ("external:settings", "{}", 1, 1),
        )
        connection.executemany(
            "INSERT INTO graph_issues VALUES (?,?,?,?)",
            [
                (
                    "owner",
                    "external:settings",
                    0,
                    '{"reason":"key_not_found","key":"private-scalar"}',
                ),
                ("owner", "code", 0, '{"reason":"key_not_found","key":"native-key"}'),
            ],
        )
    # When diagnostics are delivered, then only the external raw key is redacted.
    issues = {issue["provider"]: issue for issue in workspace.diagnostics("owner")["issues"]}
    assert issues["external:settings"] == {
        "provider": "external:settings",
        "reason": "key_not_found",
        "key_redacted": True,
    }
    assert issues["code"]["key"] == "native-key"


def test_document_state_hydrates_from_observation_after_schema5(workspace):
    generation = workspace.observe("worker", Observation("owner", "code", "hash"))
    with workspace.store._connect(write=True) as connection:
        connection.execute(
            "INSERT INTO graph_documents VALUES (?,?,?,?,?)",
            ("owner", "csharp", "hash", "{}", "assembly-signature"),
        )
    workspace.publish("worker", "owner", "code", generation, Analysis())
    assert workspace.documents()[0]["state"] == "ready"


def test_streamed_analysis_is_atomic_batched_and_cleans_cancelled_staging(workspace):
    generation = workspace.observe("worker", Observation("owner", "code", "old"))
    workspace.publish("worker", "owner", "code", generation, Analysis([Edge("old", "load")]))
    generation = workspace.observe("worker", Observation("owner", "code", "new"))

    def events():
        for index in range(900):
            if index == 600:
                assert {edge["target"] for edge in workspace.store.query("owner")["edges"]} == {
                    "old"
                }
                with workspace.store._connect() as connection:
                    assert (
                        connection.execute("SELECT count(*) FROM graph_staging").fetchone()[0] > 0
                    )
            yield Edge(f"target{index}", "load")
        yield {"reason": "dynamic_key"}

    workspace.publish_events("worker", "owner", generation, events(), lambda: {"dependency"})
    with workspace.store._connect() as connection:
        assert (
            connection.execute("SELECT count(*) FROM edges WHERE owner='owner'").fetchone()[0]
            == 900
        )
        assert connection.execute("SELECT count(*) FROM graph_staging").fetchone()[0] == 0
    assert workspace.diagnostics("owner")["issues"][0]["reason"] == "dynamic_key"
    generation = workspace.observe("worker", Observation("owner", "code", "next"))

    def interrupted():
        yield from (Edge(f"partial{index}", "load") for index in range(600))
        raise InterruptedError("cancelled")

    with pytest.raises(InterruptedError):
        workspace.publish_events("worker", "owner", generation, interrupted(), set)
    with workspace.store._connect() as connection:
        assert connection.execute("SELECT count(*) FROM graph_staging").fetchone()[0] == 0
        assert (
            connection.execute("SELECT count(*) FROM edges WHERE owner='owner'").fetchone()[0]
            == 900
        )


def test_streamed_analysis_cannot_commit_after_generation_or_worker_changes(workspace):
    generation = workspace.observe("worker", Observation("owner", "code", "source"))

    def stale():
        yield Edge("target", "load")
        workspace.observe("worker", Observation("owner", "code", "changed"))

    with pytest.raises(RevisionConflict):
        workspace.publish_events("worker", "owner", generation, stale(), set)
    assert workspace.store.query("owner")["edges"] == []


def test_version_one_upgrade_preserves_evidence_and_progress(workspace):
    workspace.record_page("worker", [row()], {"phase": "collect", "after": 7}, "scan")
    generation = workspace.observe("worker", Observation("owner", "code", "hash"))
    workspace.publish("worker", "owner", "code", generation, Analysis([Edge("target", "load")]))
    workspace.store.put_declaration("manual", "owner", Edge("other", "manual"), expected_version=0)
    before = workspace.store.query("owner")
    with workspace.store._connect(write=True) as connection:
        connection.execute("DROP TABLE graph_asset_failures")
        connection.execute("ALTER TABLE graph_documents DROP COLUMN compilation_signature")
        connection.execute("UPDATE graph_workspace SET version=1")
    restored = GraphWorkspace(GraphStore(workspace.store.path, workspace.store.scope))
    assert restored.store.query("owner") == before
    assert restored.progress()["after"] == 7
    assert restored.counts()["failed_assets"] == 0
    with restored.store._connect() as connection:
        assert connection.execute("SELECT version FROM graph_workspace").fetchone()[0] == 12


def test_version_two_upgrade_retains_addressables_failures(workspace):
    asset = {**row(), "addressables": "unavailable", "addressables_error": "IOException"}
    workspace.record_page("worker", [asset], {}, "scan")
    with workspace.store._connect(write=True) as connection:
        connection.execute("DROP TABLE graph_addressables")
        connection.execute("ALTER TABLE graph_documents DROP COLUMN compilation_signature")
        connection.execute("UPDATE graph_workspace SET version=2")
    restored = GraphWorkspace(workspace.store)
    assert restored.provider_status()["addressables"]["errors"] == 1
    assert restored.diagnostics("asset:" + asset["guid"])["coverage"][0]["state"] == "failed"
    restored.remove_path("worker", asset["path"])
    assert restored.provider_status()["addressables"]["errors"] == 0


def test_version_six_publication_without_catalog_keys_is_invalidated(workspace):
    generation = workspace.observe("worker", Observation("owner", "code", "hash"))
    workspace.publish("worker", "owner", "code", generation, Analysis([Edge("target", "load")]))
    with workspace.store._connect(write=True) as connection:
        connection.execute("DELETE FROM graph_dependencies")
        connection.execute("UPDATE graph_workspace SET version=6")
    restored = GraphWorkspace(workspace.store)
    assert not restored.store.query("owner")["edges"][0]["stale"]
    restored.record_page("worker", [row()], {}, "scan")
    assert restored.store.query("owner")["edges"][0]["stale"]


def test_version_seven_upgrade_requeues_previously_filtered_native_publications_once(workspace):
    asset = row()
    owner = "asset:" + asset["guid"]
    workspace.record_page("worker", [asset], {}, "scan")
    observation = Observation(owner, "unity", "same-dependency-hash")
    generation = workspace.observe("worker", observation)
    workspace.publish("worker", owner, "unity", generation, Analysis([]))
    workspace.clean_asset("worker", asset["guid"])
    with workspace.store._connect(write=True) as db:
        db.execute("UPDATE graph_workspace SET version=7")

    restored = GraphWorkspace(workspace.store)
    assert restored.dirty_assets() == [asset]
    assert not restored.store.publish(owner, "unity", generation, [])
    with pytest.raises(RevisionConflict):
        workspace.clean_asset("worker", asset["guid"])
    assert restored.acquire("after-upgrade")
    current = restored.observe("after-upgrade", observation)
    assert current > generation
    assert restored.publish("after-upgrade", owner, "unity", current, Analysis([]))
    restored.clean_asset("after-upgrade", asset["guid"])
    assert not GraphWorkspace(workspace.store).dirty_assets()


def test_catalog_change_during_stream_cannot_promote_old_evidence(workspace):
    revision = workspace.state("catalog_revision", 0)
    generation = workspace.observe("worker", Observation("owner", "code", "hash"))

    def events():
        yield Edge("stale", "load")
        workspace.record_page("worker", [row()], {}, "scan")

    with pytest.raises(RevisionConflict, match="Catalog changed"):
        workspace.publish_events(
            "worker", "owner", generation, events(), set, catalog_revision=revision
        )
    assert workspace.store.query("owner")["edges"] == []


def test_version_four_migrates_compilation_signature_without_losing_facts(workspace):
    asset = {**row(), "source_format": "csharp", "path": "Assets/Caller.cs"}
    owner = "asset:" + asset["guid"]
    workspace.record_page("worker", [asset], {}, "scan")
    workspace.save_document(
        "worker", owner, "csharp", "bytes", {"build": {"binding_revision": "assembly-a"}}
    )
    workspace.clean_asset("worker", asset["guid"])
    with workspace.store._connect(write=True) as connection:
        connection.execute("ALTER TABLE graph_documents DROP COLUMN compilation_signature")
        connection.execute("UPDATE graph_workspace SET version=4")
    restored = GraphWorkspace(workspace.store)
    assert restored.compilation_candidates()[0]["signature"] == "assembly-a"
    assert restored.documents([owner])[0]["fingerprint"] == "bytes"


def test_existing_workspace_adds_csharp_compilation_index_without_changing_assets(workspace):
    code = {**row("a" * 32, "Assets/Caller.cs"), "source_format": "csharp"}
    dirty = {**row("b" * 32, "Assets/Dirty.cs"), "source_format": "csharp"}
    prefab = row("c" * 32)
    workspace.record_page("worker", [code, dirty, prefab], {}, "scan")
    workspace.clean_asset("worker", code["guid"])
    workspace.clean_asset("worker", prefab["guid"])
    revision = workspace.store.revision()
    with workspace.store._connect(write=True) as db:
        db.execute("DROP INDEX graph_assets_csharp_dirty")

    reopened = GraphWorkspace(workspace.store)
    with reopened.store._connect() as db:
        assert db.execute(
            "SELECT 1 FROM sqlite_schema WHERE type='index' AND name='graph_assets_csharp_dirty'"
        ).fetchone()
    assert GraphWorkspace(reopened.store).store.revision() == revision
    assert reopened.compilation_candidates() == [
        {"guid": code["guid"], "path": code["path"], "signature": None}
    ]
    assert reopened.compilation_candidates(code["guid"]) == []


def test_source_guard_observes_concurrent_revocation_without_a_pinned_snapshot(workspace):
    source = "external:fixture"
    workspace.store.set_source(source, {}, expected_version=0)
    with workspace.source_guard(source, 1) as require_source:
        require_source()
        # A distinct writer must be visible on the next guard check, even while
        # the scan's connection remains open. This is not a cached grant.
        other = GraphStore(workspace.store.path, workspace.store.scope)
        other.set_source(source, {}, expected_version=1, enabled=False)
        with pytest.raises(RevisionConflict, match="grant changed"):
            require_source()


def test_retired_worker_cannot_record_failure_or_replace_diagnostics(workspace):
    workspace.record_page("worker", [row()], {}, "scan")
    workspace.release("worker")
    assert workspace.acquire("replacement")
    before = workspace.store.status()
    with pytest.raises(RevisionConflict):
        workspace.fail_asset("worker", row(), ValueError("retired input"))
    assert workspace.store.status() == before
    assert workspace.counts()["failed_assets"] == 0


def test_worker_lease_excludes_other_server_and_fences_expired_owner(workspace):
    other = GraphWorkspace(GraphStore(workspace.store.path, workspace.store.scope))
    assert not other.acquire("other")
    with workspace.store._connect(write=True) as connection:
        connection.execute("UPDATE graph_worker SET expires=?", (time.time() - 1,))
    assert other.acquire("other")
    with pytest.raises(RevisionConflict):
        workspace.record_page("worker", [row()], {"phase": "census"}, "scan")
    other.release("other")
    assert workspace.acquire("worker")


def test_census_pages_and_cursor_resume_atomically_and_remove_missing_assets(workspace):
    workspace.record_page(
        "worker", [row(), row("b" * 32, "Assets/B.prefab")], {"phase": "census", "offset": 2}, "one"
    )
    restored = GraphWorkspace(GraphStore(workspace.store.path, workspace.store.scope))
    assert restored.progress()["offset"] == 2
    assert len(restored.dirty_assets()) == 2
    generation = workspace.store.observe("asset:" + "b" * 32, "unity", "old")
    workspace.store.publish(
        "asset:" + "b" * 32, "unity", generation, [Edge("asset:" + "a" * 32, "unity_dependency")]
    )
    workspace.record_page("worker", [row()], {"phase": "census", "offset": 1}, "two")
    workspace.finish_census("worker", "two", {"phase": "collect", "epoch": "epoch", "after": 7})
    assert len(workspace.catalog()) == 1
    assert not workspace.store.query("asset:" + "b" * 32)["edges"]
    assert workspace.progress()["after"] == 7


def test_publication_keeps_facts_coverage_and_edges_in_one_generation(workspace):
    owner = "asset:" + "a" * 32
    workspace.record_page("worker", [row()], {}, "scan")
    generation = workspace.store.observe(owner, "unity", "hash")
    result = Analysis(
        [Edge("target", "unity_dependency")], [{"reason": "unavailable"}], coverage="partial"
    )
    assert workspace.publish("worker", owner, "unity", generation, result)
    assert workspace.diagnostics(owner)["issues"][0]["reason"] == "unavailable"
    workspace.store.observe(owner, "unity", "new")
    assert not workspace.publish(
        "worker", owner, "unity", generation, Analysis([Edge("stale", "old")])
    )
    assert workspace.store.query(owner)["edges"][0]["target"] == "target"
    assert workspace.store.query(owner)["edges"][0]["stale"]


def test_optional_exclusion_policy_is_generic_and_cas_clears_generated_cache(workspace):
    workspace.record_page("worker", [row()], {}, "scan")
    workspace.store.put_declaration("kept", "owner", Edge("target", "manual"), expected_version=0)
    assert workspace.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0) == 1
    assert workspace.admitted("Assets/Resources/GameData/Any.asset")
    assert not workspace.admitted("Assets/Private/Any.asset")
    assert workspace.catalog() == []
    assert workspace.store.declarations()[0]["id"] == "kept"
    with pytest.raises(RevisionConflict):
        workspace.set_policy({"exclude": []}, expected_version=0)


def test_reconciliation_preserves_durable_dependency_invalidation(workspace):
    for name in ("wrapper", "caller"):
        generation = workspace.store.observe(name, "code", "hash")
        analysis = Analysis(
            [Edge("asset", "resources_load")],
            dependencies={"wrapper"} if name == "caller" else set(),
        )
        assert workspace.publish("worker", name, "code", generation, analysis)
    workspace.invalidate_dependents("worker", {"wrapper"})
    assert {item["owner"] for item in workspace.store.pending()} == {"caller", "wrapper"}


@pytest.mark.parametrize("provider", ["unity", "code", "external:settings"])
def test_observation_admission_is_fenced_before_any_durable_change(workspace, provider):
    if provider.startswith("external:"):
        workspace.store.set_source(provider, {}, expected_version=0)
    observation = Observation("owner", provider, "hash", source_version=1, force=True)
    generation = workspace.observe("worker", observation)
    workspace.publish(
        "worker", "owner", provider, generation, Analysis([Edge("target", "reference")])
    )
    workspace.release("worker")
    assert workspace.acquire("next")
    before = workspace.store.status()
    with pytest.raises(RevisionConflict):
        workspace.observe("worker", observation)
    assert workspace.store.status() == before
    assert not workspace.store.query("owner")["edges"][0]["stale"]


def test_source_grant_cleanup_and_retirement_are_atomic(workspace):
    workspace.set_source("external:settings", {}, expected_version=0)
    assert workspace.acquire("worker")
    generation = workspace.observe(
        "worker", Observation("owner", "external:settings", "hash", source_version=1)
    )
    workspace.publish(
        "worker",
        "owner",
        "external:settings",
        generation,
        Analysis([], [{"key": "old-root-value"}]),
    )
    workspace.record_external(
        "worker", "external:settings", "owner", "a.json", "hash", "stamp", "key", "scan"
    )
    with pytest.raises(RevisionConflict):
        workspace.set_source("external:settings", {}, expected_version=0)
    assert workspace.diagnostics("owner")["issues"]
    assert workspace.set_source("external:settings", {}, expected_version=1) == 1
    assert workspace.diagnostics("owner")["issues"]
    workspace.set_source("external:settings", {}, expected_version=1, enabled=False)
    assert workspace.diagnostics("owner")["issues"] == []
    assert workspace.store.status()["queue_idle"]
    with pytest.raises(RevisionConflict):
        workspace.record_external(
            "worker", "external:settings", "owner", "a.json", "hash", "stamp", "key", "scan"
        )
    assert not workspace.external_inputs("external:settings")


def test_policy_refresh_stages_only_exclusions_and_preserves_atomicity(workspace, monkeypatch):
    import tracemalloc

    w = workspace
    with w.store._connect(write=True) as db:
        db.executemany(
            "INSERT INTO graph_asset_paths VALUES (?,?,?)",
            ((f"{i:032x}", f"Assets/Public/{i}.asset", "1") for i in range(8192)),
        )
        db.execute(
            "INSERT INTO nodes SELECT 'asset:'||guid,'Assets/Private/old','asset',1 FROM graph_asset_paths"
        )
    tracing = tracemalloc.is_tracing()
    if not tracing:
        tracemalloc.start()
    try:
        w.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
        if not tracing:
            assert tracemalloc.get_traced_memory()[1] < 1024 * 1024
    finally:
        if not tracing:
            tracemalloc.stop()
    with w.store._connect() as db:
        assert not db.execute("SELECT 1 FROM graph_excluded_nodes").fetchone()
    admission = w._admission

    def interrupted(conn, **kwargs):
        test = admission(conn, **kwargs)

        def check(path):
            if path == "Assets/Public/7000.asset":
                raise RuntimeError("interrupted")
            return test(path)

        return check

    with monkeypatch.context() as mp:
        mp.setattr(w, "_admission", interrupted)
        with pytest.raises(RuntimeError, match="interrupted"):
            w.set_policy({"exclude": ["Assets/Public/**"]}, expected_version=1)
    assert w.policy()["exclude"] == ["Assets/Private/**"]
    w.set_policy({"exclude": ["Assets/Other/**"]}, expected_version=1)
    assert w.admitted("Assets/Public/7000.asset")
    with w.store._connect() as db:
        assert not db.execute("SELECT 1 FROM graph_excluded_nodes").fetchone()


def test_static_reset_preserves_runtime_and_manual_rows_and_rolls_back_on_cancel(
    workspace, monkeypatch
):
    from services.reference_graph import store as module

    store = workspace.store

    def rows(db):
        return tuple(
            [tuple(row) for row in db.execute(f"SELECT rowid,* FROM {table} ORDER BY rowid")]
            for table in ("edges", "evidence_context")
        )

    with store._connect(write=True) as db:
        for provider in ("manual", "runtime:retired", "unity"):
            db.execute("INSERT INTO edges VALUES(?, 'x',?,'y','kind','{}')", (provider, provider))
            db.execute("INSERT INTO evidence_context VALUES('x',?,1,'{}','{}')", (provider,))
        before = rows(db)

    def cancel_after_delete():
        raise InterruptedError("cancel reset")

    with monkeypatch.context() as patch:
        patch.setattr(module, "check_graph_work", cancel_after_delete)
        with pytest.raises(InterruptedError):
            workspace.set_policy({"exclude": ["Assets/Ignore/**"]}, expected_version=0)
    with store._connect() as db:
        assert rows(db) == before
    assert workspace.set_policy({"exclude": ["Assets/Ignore/**"]}, expected_version=0) == 1
    with store._connect() as db:
        assert rows(db) == tuple(group[:2] for group in before)


def test_external_evidence_removed_on_delete_and_upgrade_but_pending_is_preserved(workspace):
    store = workspace.store
    with store._connect(write=True) as db:
        for owner in ("deleted", "pending", "error", "ready"):
            db.execute(
                "INSERT INTO evidence_context VALUES(?,'external:data',1,'{}','{}')", (owner,)
            )
            db.execute(
                "INSERT INTO observations VALUES(?,'external:data','f',1,?,NULL)", (owner, owner)
            )
        db.execute("DELETE FROM graph_state WHERE key='removed_external_evidence_pruned'")
    restored = GraphWorkspace(store)
    with store._connect() as db:
        assert {r[0] for r in db.execute("SELECT owner FROM evidence_context")} == {
            "pending",
            "error",
            "ready",
        }
    restored.remove_external("worker", "external:data", ["pending"])
    store.delete("error")
    with store._connect() as db:
        assert [r[0] for r in db.execute("SELECT owner FROM evidence_context")] == ["ready"]


def test_policy_cancellation_after_last_refresh_rolls_back_small_writes(workspace, monkeypatch):
    import threading
    from services.reference_graph.store import guard_graph_work

    stopped = threading.Event()
    refresh = workspace._refresh_admission

    def stop(*args, **kwargs):
        refresh(*args, **kwargs)
        stopped.set()

    def check():
        if stopped.is_set():
            raise InterruptedError("late cancellation")

    workspace.record_page("worker", [row()], {}, "scan")
    monkeypatch.setattr(workspace, "_refresh_admission", stop)
    with guard_graph_work(check), pytest.raises(InterruptedError, match="late cancellation"):
        workspace.set_policy({"exclude": ["Assets/**"]}, expected_version=0)
    restored = GraphWorkspace(workspace.store)
    assert restored.policy()["version"] == 0
    assert restored.catalog()

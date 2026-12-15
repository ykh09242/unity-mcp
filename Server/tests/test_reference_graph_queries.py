"""Disk-backed exploration keeps exact revision and scope boundaries."""

from tests.lifecycle import FixtureProgress
import json

import pytest

from services.reference_graph.action_options import GRAPH_ACTION_OPTIONS
from services.reference_graph.analysis import iter_serialized_references
from services.reference_graph.queries import GraphQueries
from services.reference_graph import queries as query_module
from services.reference_graph import path_proof
from services.reference_graph.response_budget import GraphResponseTooLarge, PageBudget
from services.reference_graph.store import (
    Edge,
    GraphScope,
    GraphStore,
    Observation,
    RevisionConflict,
)


@pytest.fixture
def graph(tmp_path):
    store = GraphStore.open(tmp_path, GraphScope("user", "editor", "project"))
    return store, GraphQueries(store)


def publish(store, owner, targets):
    generation = store.observe(
        owner, "code", str(store.status()["revision"]), path=f"Assets/{owner}.cs"
    )
    store.publish(
        owner,
        "code",
        generation,
        [
            Edge(target, "resources_load", target, 3, "possible", "call:Resources.Load")
            for target in targets
        ],
    )


def snapshot(queries, name="test", limit=2):
    cursor = None
    progress = FixtureProgress(4 * 1200 + 32, "snapshot fixture")
    while True:
        progress.step(cursor)
        result = queries.snapshot(name=name, limit=limit, cursor=cursor)
        cursor = result["next_cursor"]
        if not cursor:
            return result["snapshot"]["id"]


@pytest.mark.parametrize("direction", ["outgoing", "incoming"])
@pytest.mark.parametrize("middle", ["disconnected", "matching", "local_bridge"])
def test_object_path_joins_both_ids_and_pages_the_route(graph, direction, middle):
    store, queries = graph
    a, b, c = (char * 32 for char in "abc")
    start, end = "asset:" + a, "asset:" + c

    def save(guid, yaml):
        owner = "asset:" + guid
        generation = store.observe(owner, "code", "1")
        refs = iter_serialized_references(yaml, owner_guid=guid)
        assert store.publish(owner, "code", generation, (ref.edge() for ref in refs))

    save(a, f"--- !u!1 &11\nA:\n  b: {{fileID: 21, guid: {b}}}\n")
    bridge = "--- !u!1 &21\nB:\n  sibling: {fileID: 22}\n" if middle == "local_bridge" else ""
    anchor = "21" if middle == "matching" else "22"
    save(b, bridge + f"--- !u!1 &{anchor}\nB:\n  c: {{fileID: -31, guid: {c}}}\n")
    # The native provider records a direct asset dependency without object coordinates.
    generation = store.observe(start, "unity", "native")
    assert store.publish(start, "unity", generation, [Edge(end, "dependency")])
    start_id, end_id = "11", "-31"
    if direction == "incoming":
        start, end = end, start
        start_id, end_id = end_id, start_id
    assert queries.path(start, end, direction=direction)["path_scope"] == "asset"
    assert queries.path(start, end, direction=direction)["path_found"]
    options = {
        "node": start,
        "target": end,
        "direction": direction,
        "limit": 1,
        "node_file_id": start_id,
        "target_file_id": end_id,
    }
    page = queries.path(**options)
    route = list(page["edges"])
    progress = FixtureProgress(30, "object path")
    while cursor := page["next_cursor"]:
        progress.step(cursor)
        with pytest.raises(ValueError, match="another"):
            queries.path(**{**options, "target_file_id": "71"}, cursor=cursor)
        page = queries.path(**options, cursor=cursor)
        assert queries.path(**options, cursor=cursor) == page
        route.extend(page["edges"])
    assert page["path_found"] == (middle != "disconnected")
    assert page["path_scope"] == "object" and page["asset_only_evidence_seen"]
    expected = {"matching": 2, "disconnected": 0, "local_bridge": 3}[middle]
    assert [edge["depth"] for edge in route] == list(range(expected, 0, -1))
    assert all(edge["provider"] == "code" for edge in route)
    if middle == "local_bridge":
        assert route[1]["kind"] == "serialized_local_reference"


def test_object_path_endpoint_contract_and_same_asset(graph):
    _, queries = graph
    node = "asset:" + "a" * 32
    assert queries.path(node, node, node_file_id="1", target_file_id="1")["path_found"]
    assert not queries.path(node, node, node_file_id="1", target_file_id="2")["path_found"]
    options = GRAPH_ACTION_OPTIONS["path"]
    assert options.missing({"node": node, "target": node, "node_file_id": "1"}) == [
        "target_file_id"
    ]
    assert options.schema()["dependentRequired"]["target_file_id"] == ["node_file_id"]
    for invalid in (None, 1, True, "0", "1.2", str(2**63)):
        with pytest.raises(ValueError, match="Object paths"):
            queries.path(node, node, node_file_id="1", target_file_id=invalid)
    with pytest.raises(ValueError, match="asset:"):
        queries.path("label", node, node_file_id="1", target_file_id="1")


def test_impact_preserves_cycles_multiple_routes_and_replayable_pages(graph):
    store, queries = graph
    publish(store, "a", ["b", "c"])
    publish(store, "b", ["c"])
    publish(store, "c", ["a"])
    first = queries.impact("a", direction="outgoing", limit=1)
    cursor = first["next_cursor"]
    second = queries.impact("a", direction="outgoing", limit=1, cursor=cursor)
    assert queries.impact("a", direction="outgoing", limit=1, cursor=cursor) == second
    rows = first["edges"] + second["edges"]
    cursor = second["next_cursor"]
    progress = FixtureProgress(4 * 4 + 32, "cyclic impact fixture")
    while cursor:
        progress.step(cursor)
        page = queries.impact("a", direction="outgoing", limit=1, cursor=cursor)
        rows.extend(page["edges"])
        cursor = page["next_cursor"]
    assert {(row["owner"], row["target"]) for row in rows} == {
        ("a", "b"),
        ("a", "c"),
        ("b", "c"),
        ("c", "a"),
    }
    assert len(rows) == 4
    assert queries.release(first["query_id"])


def test_path_retains_one_authorization_record_per_external_file(graph):
    store, queries = graph
    store.set_source(
        "external:fixture", {"root": "/synthetic", "include": ["*.json"]}, expected_version=0
    )
    generation = store.observe(
        "file", "external:fixture", "one", path="data.json", source_version=1
    )
    store.publish(
        "file", "external:fixture", generation, [Edge("one", "external"), Edge("two", "external")]
    )
    first = queries.path("file", "missing", direction="outgoing", limit=1)
    second = queries.path(
        "file", "missing", direction="outgoing", limit=1, cursor=first["next_cursor"]
    )
    assert sum(map(len, path_proof.batches(store, second))) == 1
    assert second["visited_nodes"] == 3


def test_path_retains_only_runtime_authorization_fields(graph):
    store, queries = graph
    with store._connect(write=True) as db:
        db.execute("INSERT INTO sources VALUES ('runtime:fixture',1,1,'{}')")
    generation = store.observe_batch(
        [
            Observation(
                "root",
                "runtime:fixture",
                "one",
                path="Assets/Source.prefab",
                provenance={
                    "path": "Assets/Source.prefab",
                    "target_path": "Assets/Target.prefab",
                    "build": {"metadata": "x" * (1024 * 1024)},
                },
            )
        ]
    )[0]
    store.publish(
        "root", "runtime:fixture", generation, [Edge(f"child{i}", "runtime") for i in range(20)]
    )
    result = queries.path("root", "missing", direction="outgoing", limit=20)
    assert result["visited_nodes"] == 21
    assert all(
        edge["provenance"]
        == {"path": "Assets/Source.prefab", "target_path": "Assets/Target.prefab"}
        for batch in path_proof.batches(store, result)
        for edge in batch
    )


def test_path_durable_proof_exceeds_page_budget_without_blocking_progress(graph, monkeypatch):
    store, queries = graph
    with store._connect(write=True) as db:
        db.execute("INSERT INTO sources VALUES ('runtime:fixture',1,1,'{}')")
    for index in range(12):
        owner = f"owner{index}"
        generation = store.observe_batch(
            [
                Observation(
                    owner, "runtime:fixture", "one", provenance={"path": "Assets/" + "x" * 300}
                )
            ]
        )[0]
        store.publish(owner, "runtime:fixture", generation, [Edge("root", "runtime")])

    class SmallPageBudget(PageBudget):
        def __init__(self, *, max_bytes=None):
            super().__init__(max_bytes=20_000 if max_bytes is None else max_bytes)

    monkeypatch.setattr(query_module, "PageBudget", SmallPageBudget)
    monkeypatch.setattr(path_proof, "PageBudget", SmallPageBudget)
    result = queries.path("root", "missing", direction="incoming", limit=12)
    batches = list(path_proof.batches(store, result))
    assert sum(map(len, batches)) == 12
    assert "_search_evidence" not in result


def test_path_oversized_individual_proof_rolls_back_progress(graph, monkeypatch):
    store, queries = graph
    with store._connect(write=True) as db:
        db.execute("INSERT INTO sources VALUES ('runtime:fixture',1,1,'{}')")
    generation = store.observe_batch(
        [
            Observation(
                "owner", "runtime:fixture", "one", provenance={"path": "Assets/" + "x" * 3000}
            )
        ]
    )[0]
    store.publish("owner", "runtime:fixture", generation, [Edge("root", "runtime")])

    class SmallPageBudget(PageBudget):
        def __init__(self, *, max_bytes=None):
            super().__init__(max_bytes=20_000 if max_bytes is None else max_bytes)

    monkeypatch.setattr(query_module, "PageBudget", SmallPageBudget)
    with pytest.raises(GraphResponseTooLarge):
        queries.path("root", "missing", direction="incoming", limit=1)
    with store._connect() as db:
        assert db.execute("SELECT count(*) FROM graph_queries").fetchone()[0] == 0
        assert db.execute("SELECT count(*) FROM graph_query_proofs").fetchone()[0] == 0


def test_large_fanout_uses_continuations_and_no_total_result_cap(graph):
    store, queries = graph
    publish(store, "root", [f"child{i}" for i in range(1200)])
    cursor, total, pages = None, 0, 0
    progress = FixtureProgress(4 * 1200 + 32, "fanout fixture")
    while True:
        progress.step(cursor)
        result = queries.impact("root", direction="outgoing", limit=73, cursor=cursor)
        assert len(result["edges"]) <= 73
        total += len(result["edges"])
        pages += 1
        cursor = result["next_cursor"]
        if not cursor:
            break
    assert total == 1200 and pages > 16


def test_cursor_is_bound_to_query_revision_and_graph_scope(graph, tmp_path):
    store, queries = graph
    publish(store, "root", ["a", "b"])
    cursor = queries.impact("root", direction="outgoing", limit=1)["next_cursor"]
    other = GraphQueries(GraphStore.open(tmp_path, GraphScope("other", "editor", "project")))
    with pytest.raises(ValueError):
        other.impact("root", direction="outgoing", cursor=cursor)
    with pytest.raises(ValueError):
        queries.impact("different", direction="outgoing", cursor=cursor)
    publish(store, "x", ["y"])
    with pytest.raises(RevisionConflict):
        queries.impact("root", direction="outgoing", limit=1, cursor=cursor)


def test_explain_preserves_evidence_location_and_authored_separation(graph):
    store, queries = graph
    publish(store, "owner", ["target"])
    store.put_declaration("manual", "owner", Edge("target", "declared"), expected_version=0)
    rows = store.query("owner")["edges"]
    for row in rows:
        result = queries.explain(row["id"])["edges"][0]
        assert result["provider"] == row["provider"]
        assert result["source_path"] == "Assets/owner.cs"
        assert result["confidence"] == row["confidence"]
    assert queries.explain("missing")["edges"] == []


def test_snapshot_diff_is_paged_stable_and_keeps_manual_ids(graph):
    store, queries = graph
    publish(store, "owner", ["one"])
    store.put_declaration("manual", "owner", Edge("before", "declared"), expected_version=0)
    before = snapshot(queries, "before")
    publish(store, "owner", ["two"])
    store.put_declaration("manual", "owner", Edge("after", "declared"), expected_version=1)
    after = snapshot(queries, "after")
    rows, cursor = [], None
    progress = FixtureProgress(4 * 4 + 32, "diff fixture")
    while True:
        progress.step(cursor)
        page = queries.diff(before, after, limit=1, cursor=cursor)
        rows.extend(page["changes"])
        cursor = page["next_cursor"]
        if not cursor:
            break
    assert sorted(row["change"] for row in rows) == ["added", "modified", "removed"]
    modified = next(row for row in rows if row["change"] == "modified")
    assert modified["before"]["provider"] == modified["after"]["provider"] == "manual"
    assert queries.delete_snapshot(before)
    with pytest.raises(ValueError):
        queries.diff(before, after)


def test_snapshot_continuation_survives_restart_but_not_source_changes(graph):
    store, queries = graph
    publish(store, "owner", ["one", "two", "three"])
    first = queries.snapshot(name="test", limit=1)
    queries = GraphQueries(GraphStore(store.path, store.scope))
    assert (
        queries.snapshot(name="test", limit=1, cursor=first["next_cursor"])["snapshot"]["id"]
        == first["snapshot"]["id"]
    )
    publish(store, "other", ["next"])
    with pytest.raises(RevisionConflict):
        queries.snapshot(name="test", limit=1, cursor=first["next_cursor"])


def test_historical_source_grant_versions_cannot_be_reused_after_reconfiguration(graph):
    store, queries = graph
    store.set_source(
        "external:fixture", {"root": "/synthetic", "include": ["*.json"]}, expected_version=0
    )
    generation = store.observe_batch(
        [Observation("file", "external:fixture", "one", path="data.json", source_version=1)]
    )[0]
    store.publish("file", "external:fixture", generation, [Edge("target", "external")])
    before = snapshot(queries)
    store.set_source("external:fixture", {}, expected_version=1, enabled=False)
    after = snapshot(queries)
    with pytest.raises(RevisionConflict):
        queries.diff(before, after)


def test_identical_local_backing_completes_without_reading_evidence(graph, monkeypatch):
    store, queries = graph
    publish(store, "root", [f"child{i}" for i in range(1001)])
    before = snapshot(queries, limit=1000)
    after = snapshot(queries, limit=1000)
    queries = GraphQueries(GraphStore(store.path, store.scope))
    original = query_module.bounded_rows

    def bounded_rows(connection, sql, *args, **kwargs):
        assert "graph_snapshot_edges" not in sql
        return original(connection, sql, *args, **kwargs)

    monkeypatch.setattr(query_module, "bounded_rows", bounded_rows)
    result = queries.diff(before, after, limit=1)
    assert result["changes"] == [] and result["next_cursor"] is None
    assert result["compared"] == 0 and result["historical"]
    assert result["before"]["captured"] == result["after"]["captured"] == 1001


def test_unchanged_diff_pages_bound_comparison_work_and_defer_finished_traversal_cleanup(graph):
    store, queries = graph
    publish(store, "root", [f"child{i}" for i in range(1200)])
    store.put_declaration(
        "private", "root", Edge("external:protected", "declared"), expected_version=0
    )
    before = snapshot(queries, limit=1000)
    after = snapshot(queries, limit=1000)
    first = queries.diff(before, after, limit=10)
    assert first["changes"] == []
    assert first["compared"] == 10 and first["next_cursor"]
    following = queries.diff(before, after, limit=10, cursor=first["next_cursor"])
    assert following["compared"] == 10 and following["next_cursor"] != first["next_cursor"]
    nodes = set(first["_history_nodes"]) | set(following["_history_nodes"])
    page = following
    for _ in range(2):
        page = queries.diff(before, after, limit=1000, cursor=page["next_cursor"])
        nodes.update(page["_history_nodes"])
    assert page["next_cursor"] is None
    assert nodes == {"external:protected"}
    result = queries.impact("absent")
    with store._connect() as connection:
        assert (
            connection.execute(
                "SELECT count(*) FROM graph_query_nodes WHERE job=?", (result["query_id"],)
            ).fetchone()[0]
            == 1
        )
    assert queries.release(result["query_id"])
    from services.reference_graph.operations import cleanup
    from services.reference_graph.workspace import GraphWorkspace

    assert not cleanup(GraphWorkspace(store), before=0, limit=10)["more"]
    with store._connect() as connection:
        assert (
            connection.execute(
                "SELECT count(*) FROM graph_query_nodes WHERE job=?", (result["query_id"],)
            ).fetchone()[0]
            == 0
        )


def test_identical_backing_without_capture_proof_keeps_paging(graph):
    store, queries = graph
    publish(store, "root", ["one", "two"])
    before = snapshot(queries)
    after = snapshot(queries)
    with store._connect(write=True) as db:
        # The previous schema has no per-backing authorization proof.
        db.execute("DROP TABLE graph_snapshot_local_backings")
    queries = GraphQueries(GraphStore(store.path, store.scope))
    first = queries.diff(before, after, limit=1)
    assert first["compared"] == 1 and first["next_cursor"]
    second = queries.diff(before, after, limit=1, cursor=first["next_cursor"])
    assert second["compared"] == 1 and second["next_cursor"] is None


def test_shortest_path_is_paged_and_distinguishes_unreachable_from_pending(graph):
    store, queries = graph
    publish(store, "a", ["long", "short"])
    publish(store, "long", ["longer"])
    publish(store, "longer", ["destination"])
    publish(store, "short", ["destination"])
    cursor, route = None, []
    progress = FixtureProgress(4 * 5 + 32, "path fixture")
    while True:
        progress.step(cursor)
        page = queries.path("a", "destination", direction="outgoing", limit=1, cursor=cursor)
        route.extend(page["edges"])
        cursor = page["next_cursor"]
        if not cursor:
            break
    assert page["path_found"] is True
    assert [(edge["owner"], edge["target"]) for edge in reversed(route)] == [
        ("a", "short"),
        ("short", "destination"),
    ]
    assert queries.path("a", "a")["path_found"] is True
    assert queries.path("missing", "a")["path_found"] is False
    incoming = queries.path("destination", "a", limit=100)
    assert incoming["path_found"] and len(incoming["edges"]) == 2


@pytest.mark.parametrize("with_provenance", [False, True])
def test_stale_source_move_preserves_published_path_or_reports_unknown(graph, with_provenance):
    store, queries = graph
    old = {"build": {"revision": "old"}} if with_provenance else None
    generation = store.observe_batch(
        [Observation("owner", "code", "old", path="Assets/Old.cs", provenance=old)]
    )[0]
    store.publish("owner", "code", generation, [Edge("target", "load", line=42)])
    edge = store.query("owner")["edges"][0]
    store.observe_batch(
        [
            Observation(
                "owner",
                "code",
                "new",
                path="Assets/New.cs",
                provenance={"build": {"revision": "new"}},
            )
        ]
    )
    explained = queries.explain(edge["id"])["edges"][0]
    assert explained["stale"] and explained["line"] == 42
    assert explained["source_path"] == ("Assets/Old.cs" if with_provenance else "")
    assert explained["current_source_path"] == "Assets/New.cs"
    assert explained["source_path_origin"] == ("published" if with_provenance else "unavailable")


def test_query_schema_upgrade_preserves_existing_resumable_job(graph):
    store, queries = graph
    publish(store, "a", ["b", "c", "d"])
    page = queries.impact("a", direction="outgoing", limit=1)
    with store._connect(write=True) as db:
        db.execute("DROP TRIGGER graph_query_cleanup_insert")
        db.execute("DROP TRIGGER graph_query_cleanup_update")
        db.execute("DROP TABLE graph_query_cleanup")
        db.execute("DROP INDEX graph_query_cleanup_order")
        db.execute("ALTER TABLE graph_queries DROP COLUMN abandoned")
        db.execute("DROP TABLE graph_query_proofs")
        db.execute("UPDATE graph_queries_schema SET version=1")
    upgraded = GraphQueries(store)
    assert upgraded.impact("a", direction="outgoing", limit=1, cursor=page["next_cursor"])
    with store._connect() as db:
        assert db.execute("SELECT version FROM graph_queries_schema").fetchone()[0] == 7
        assert db.execute("SELECT abandoned FROM graph_queries").fetchone()[0] == 0


@pytest.mark.parametrize("direction", ["incoming", "outgoing"])
@pytest.mark.parametrize(
    ("column", "corrupt", "error"),
    [
        ("payload", "{", json.JSONDecodeError),
        ("payload", "[]", TypeError),
        ("provenance", "{", json.JSONDecodeError),
        ("provenance", "[]", AttributeError),
    ],
)
def test_path_rejects_corrupt_examined_evidence_outside_selected_route(
    graph, direction, column, corrupt, error
):
    # Given: the first examined relationship is outside the final direct route.
    store, queries = graph
    publish(store, "root", ["branch", "destination"])
    with store._connect(write=True) as db:
        rows = db.execute("SELECT id,target FROM edges ORDER BY id").fetchall()
        if direction == "incoming":
            db.execute("UPDATE edges SET owner=target,target='root'")
        if column == "payload":
            db.execute("UPDATE edges SET payload=? WHERE id=?", (corrupt, rows[0]["id"]))
        else:
            db.execute(
                "INSERT OR REPLACE INTO evidence_context VALUES (?,'code',1,'{}',?)",
                (rows[0]["target"] if direction == "incoming" else "root", corrupt),
            )
        target = rows[1]["target"]

    # When/Then: discovery must reject corruption, even though that edge is not returned.
    with pytest.raises(error):
        queries.path("root", target, direction=direction, limit=100)
    with store._connect() as db:
        assert db.execute("SELECT count(*) FROM graph_queries").fetchone()[0] == 0
        assert db.execute("SELECT count(*) FROM graph_query_nodes").fetchone()[0] == 0
        assert db.execute("SELECT count(*) FROM graph_query_queue").fetchone()[0] == 0


def test_failed_path_continuation_preserves_cursor_and_scratch(graph):
    # Given: the next page encounters corrupt evidence after one committed page.
    store, queries = graph
    publish(store, "root", ["a", "b", "c"])
    with store._connect(write=True) as db:
        rows = db.execute("SELECT id FROM edges ORDER BY id").fetchall()
        db.execute("UPDATE edges SET payload='{' WHERE id=?", (rows[1]["id"],))
    first = queries.path("root", "missing", direction="outgoing", limit=1)
    with store._connect() as db:
        before = {
            table: [tuple(row) for row in db.execute(f"SELECT * FROM {table}")]
            for table in ("graph_queries", "graph_query_nodes", "graph_query_queue")
        }

    # When: a resumed query fails while decoding its second relationship.
    with pytest.raises(json.JSONDecodeError):
        queries.path("root", "missing", direction="outgoing", limit=1, cursor=first["next_cursor"])

    # Then: its committed cursor and traversal state remain unchanged.
    with store._connect() as db:
        after = {
            table: [tuple(row) for row in db.execute(f"SELECT * FROM {table}")] for table in before
        }
    assert after == before


def test_delete_snapshot_rejects_query_id_without_invalidating_cursor(graph):
    store, queries = graph
    publish(store, "root", ["a", "b"])
    first = queries.impact("root", direction="outgoing", limit=1)
    assert first["next_cursor"]
    assert not queries.delete_snapshot(first["query_id"])
    second = queries.impact("root", direction="outgoing", limit=1, cursor=first["next_cursor"])
    assert second["edges"]
    identity = snapshot(queries)
    assert queries.delete_snapshot(identity)
    assert not queries.delete_snapshot(identity)


@pytest.mark.parametrize("direction", ["outgoing", "incoming"])
@pytest.mark.parametrize("upgrade", [False, True])
def test_packed_object_chain_reads_each_candidate_once_on_disk(
    graph, direction, upgrade, monkeypatch
):
    store, queries = graph
    owner = "asset:" + "a" * 32
    generation = store.observe(owner, "code", "packed")
    yaml = "".join(f"--- !u!1 &{i}\nA:\n  next: {{fileID: {i + 1}}}\n" for i in range(1, 65))
    assert store.publish(
        owner,
        "code",
        generation,
        (ref.edge() for ref in iter_serialized_references(yaml, owner_guid=owner[6:])),
    )
    if upgrade:
        with store._connect(write=True) as db:
            assert db.execute("SELECT version FROM graph_queries_schema").fetchone()[0] == 7
            assert not db.execute(
                "SELECT 1 FROM sqlite_master WHERE name='edges_object_source'"
            ).fetchone()
        queries = GraphQueries(store)
    original = query_module._object_candidates
    reads = []

    def counted(*args, **kwargs):
        for row in original(*args, **kwargs):
            reads.append(row["id"])
            yield row

    monkeypatch.setattr(query_module, "_object_candidates", counted)
    start, end = ("1", "65") if direction == "outgoing" else ("65", "1")
    options = dict(
        node=owner,
        target=owner,
        node_file_id=start,
        target_file_id=end,
        direction=direction,
        limit=7,
    )
    page = queries.path(**options)
    edges = list(page["edges"])
    while cursor := page["next_cursor"]:
        page = queries.path(**options, cursor=cursor)
        assert queries.path(**options, cursor=cursor) == page
        edges.extend(page["edges"])
    assert page["path_found"] and len(edges) == 64
    assert len(reads) == len(set(reads)) == 64


@pytest.mark.parametrize("path", [False, True])
def test_exclusion_cannot_hide_invalid_or_stale_traversal_cursor(graph, path):
    store, queries = graph
    publish(store, "root", ["one", "two"])

    def page(cursor=None):
        kwargs = {"direction": "outgoing", "limit": 1, "cursor": cursor}
        return (
            queries.path("root", "missing", **kwargs) if path else queries.impact("root", **kwargs)
        )

    cursor = page()["next_cursor"]
    assert cursor
    publish(store, "root", ["three"])
    with store._connect(write=True) as db:
        db.execute("INSERT INTO graph_excluded_nodes VALUES ('root','private')")
    assert page()["excluded"]
    with pytest.raises(RevisionConflict):
        page(cursor)
    with pytest.raises(query_module.InvalidGraphRequest):
        page("broken")


def test_snapshot_listing_recovers_legacy_names_after_restart(graph, tmp_path):
    store, queries = graph
    bound = query_module._SNAPSHOT_NAME_BYTES
    for name in ["x" * (bound + 1), "é" * (bound // 2 + 1)]:
        with pytest.raises(ValueError, match="listing"):
            queries.snapshot(name=name)
    assert not queries.snapshots()["snapshots"]
    name = "\n" * bound
    identity = snapshot(queries, name)
    assert queries.snapshots()["snapshots"][0]["name"] == name
    second = snapshot(queries, "short")
    with store._connect(write=True) as db:
        db.execute("UPDATE graph_snapshots SET name=? WHERE id=?", ("x" * (bound + 1), identity))
    assert queries.snapshots(after=second if second < identity else "", limit=1)["snapshots"][0][
        "name"
    ] == "x" * (bound + 1)
    with store._connect(write=True) as db:
        db.execute("UPDATE graph_snapshots SET name=? WHERE id=?", ("x" * 1500000, identity))
    reopened = GraphQueries(GraphStore.open(tmp_path, GraphScope("user", "editor", "project")))
    first = reopened.snapshots(limit=1)
    last = reopened.snapshots(after=first["next_after"], limit=1)
    rows = {row["id"]: row for page in (first, last) for row in page["snapshots"]}
    assert rows[second]["name"] == "short" and rows[identity]["name"] is None
    assert rows[identity]["name_omitted"] and last["next_after"] is None
    assert reopened.delete_snapshot(identity)
    assert [s["id"] for s in reopened.snapshots()["snapshots"]] == [second]


def test_object_path_authenticates_cursor_before_building_indexes(graph, monkeypatch):
    _, queries = graph
    calls = []
    original = query_module._install_object_indexes

    def install(connection):
        calls.append(True)
        original(connection)

    monkeypatch.setattr(query_module, "_install_object_indexes", install)
    node = "asset:" + "a" * 32
    for cursor in ("broken", "broken", None, "broken"):
        if cursor:
            with pytest.raises(ValueError, match="cursor"):
                queries.path(node, node, node_file_id="1", target_file_id="2", cursor=cursor)
            assert len(calls) <= 1
        else:
            assert not calls
            queries.path(node, node, node_file_id="1", target_file_id="2")
            assert len(calls) == 1


@pytest.mark.parametrize("count", [15, 16, 32])
def test_committed_impact_bounds_endpoints_before_advancing(graph, count):
    from services.reference_graph.commit_evidence import page_nodes
    from services.reference_graph.store import InvalidGraphRequest

    store, queries = graph
    nodes = [f"asset:{i:032x}" for i in range(count * 2 + 1)]
    publish(store, nodes[0], nodes[1 : count + 1])
    for i in range(1, count + 1):
        publish(store, nodes[i], [nodes[count + i]])
    opts = dict(node=nodes[0], direction="outgoing", limit=16, commit="a" * 40)
    seen = []
    cursor = None
    for _ in range(12):
        page = queries.impact(**opts, cursor=cursor)
        assert len(page_nodes(page)) <= 32
        if cursor:
            assert queries.impact(**opts, cursor=cursor) == page
        seen.extend(e["target"] for e in page["edges"])
        cursor = page["next_cursor"]
        if cursor is None:
            break
        with pytest.raises(InvalidGraphRequest):
            queries.impact(**{**opts, "commit": "b" * 40}, cursor=cursor)
    assert cursor is None and sorted(seen) == nodes[1:]


def test_unchanged_large_evidence_is_charged_once_before_compare(graph, monkeypatch):
    from services.reference_graph import response_budget

    store, queries = graph
    store.put_declaration("a", "root", Edge("a", "manual", evidence="x" * 4500), expected_version=0)
    store.put_declaration("b", "root", Edge("b", "manual", evidence="before"), expected_version=0)
    before = snapshot(queries)
    store.put_declaration("b", "root", Edge("b", "manual", evidence="after"), expected_version=1)
    after = snapshot(queries)
    monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
    queries = GraphQueries(GraphStore(store.path, store.scope))
    first = queries.diff(before, after, limit=1)
    assert not first["changes"] and first["compared"] == 1
    second = queries.diff(before, after, limit=1, cursor=first["next_cursor"])
    assert [r["id"] for r in second["changes"]] == ["declared:b"]

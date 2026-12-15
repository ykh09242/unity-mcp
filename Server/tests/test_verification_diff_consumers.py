"""Both consumer traversal directions report the same ordered upstream owners."""

from contextlib import closing
import sqlite3

import pytest

from services.verification.dependency_diff import _consumers
from services.verification.dependency_scan import _initialize, _setup


@pytest.fixture
def consumer_db():
    with closing(sqlite3.connect(":memory:")) as db:
        _setup(db)
        _initialize(db)
        db.execute(
            "CREATE TEMP TABLE affected(side,owner,consumer_mask INTEGER DEFAULT 0,"
            "PRIMARY KEY(side,owner))"
        )
        yield db


def _graph(db, paths, reachable, edges):
    db.executemany(
        "INSERT INTO assets(node,path) VALUES (?,?)", ((str(n), p) for n, p in paths.items())
    )
    db.executemany("INSERT INTO reachable VALUES (?)", ((str(n),) for n in reachable))
    db.executemany(
        "INSERT INTO edges VALUES (?,?,?)",
        ((str(i), str(owner), str(target)) for i, (owner, target) in enumerate(edges)),
    )
    return {"reachable_assets": len(reachable), "scanned_edges": len(edges)}


def _affected(db, nodes):
    db.execute("DELETE FROM affected")
    db.executemany(
        "INSERT INTO affected(side,owner) VALUES ('main',?)", ((str(node),) for node in nodes)
    )


def test_forward_consumers_match_reachable_upstream_paths_and_sort_by_owner_then_path(consumer_db):
    paths = {i: f"Assets/{i}.asset" for i in range(40)}
    paths.update({0: "Z.UNITY", 4: "A.Prefab", 7: "Hidden.prefab", 8: "Disconnected.prefab"})
    reachable = set(paths) - {7}
    edges = [(0, 1), (0, 4), (1, 2), (4, 2), (2, 3), (3, 2), (0, 7), (7, 6)]
    summary = _graph(consumer_db, paths, reachable, edges)
    _affected(consumer_db, [*paths, 99])
    actual = list(_consumers(consumer_db, "main", summary))
    expected = []
    for owner in sorted(paths, key=str):
        upstream = {owner}
        while additions := {a for a, b in edges if a in reachable and b in upstream} - upstream:
            upstream.update(additions)
        for node in sorted(upstream, key=paths.get):
            if node == owner or paths[node].lower().endswith((".unity", ".prefab")):
                expected.append(
                    dict(
                        kind="consumer",
                        side="main",
                        owner=str(owner),
                        node=str(node),
                        path=paths[node],
                        owner_path=paths[owner],
                    )
                )
    assert actual == expected


def _compare_to_individual_searches(db, summary, owners):
    owners = sorted(owners, key=str)
    _affected(db, owners)
    steps = 0

    def count():
        nonlocal steps
        steps += 1
        return 0

    def collect():
        db.set_progress_handler(count, 100)
        try:
            return list(_consumers(db, "main", summary))
        finally:
            db.set_progress_handler(None, 0)

    combined = collect()
    shared_steps, steps = steps, 0
    individual = []
    for owner in owners:
        _affected(db, [owner])
        individual.extend(collect())
    assert combined == individual and len(combined) == 2 * len(owners)
    return shared_steps, steps


@pytest.mark.parametrize("owners,prefabs", [(16, 0), (17, 0), (64, 32)])
def test_unrelated_high_fanout_does_not_scale_with_root_count(consumer_db, owners, prefabs):
    from services.verification.dependency_diff import _reverse_consumers

    db = consumer_db
    paths = {i: f"{i}.asset" for i in range(3 + owners + 5000)}
    paths[0] = "Root.unity"
    paths.update({-i: f"{i}.prefab" for i in range(1, prefabs + 1)})
    edges = (
        [(0, -i) for i in range(1, prefabs + 1)] + [(-i, 2) for i in range(1, prefabs + 1)]
        if prefabs
        else [(0, 1), (1, 2)]
    )
    edges.extend((2, i) for i in range(3, 3 + owners))
    summary = _graph(db, paths, paths, edges)
    _affected(db, range(3, 3 + owners))
    expected = list(_reverse_consumers(db, "main"))

    def measured():
        steps = []
        db.set_progress_handler(lambda: steps.append(None), 100)
        try:
            assert list(_consumers(db, "main", summary)) == expected
        finally:
            db.set_progress_handler(None, 0)
        return len(steps)

    baseline = measured()
    db.executemany(
        "INSERT INTO edges VALUES (?,?,?)",
        ((f"extra{i}", "2", str(i)) for i in range(3 + owners, len(paths) - prefabs)),
    )
    assert measured() < baseline * 2


def test_many_changes_share_a_scene_walk_while_one_change_uses_reverse_search(consumer_db):
    paths = {i: f"{i}.asset" for i in range(512)}
    paths[0] = "Level.unity"
    summary = _graph(consumer_db, paths, paths, [(i, i + 1) for i in range(511)])
    shared_steps, steps = _compare_to_individual_searches(consumer_db, summary, range(450, 482))
    assert shared_steps * 3 < steps


def test_dense_unrelated_branch_does_not_trigger_a_whole_scene_walk(consumer_db):
    paths = {i: f"{i}.asset" for i in range(500)}
    paths[0] = "Level.unity"
    # Sixteen shallow changes share the root with a densely connected branch.
    edges = [(0, i) for i in range(1, 18)]
    edges.extend((i, j) for i in range(17, 500) for j in range(i + 1, 500))
    summary = _graph(consumer_db, paths, paths, edges)
    shared_steps, steps = _compare_to_individual_searches(consumer_db, summary, range(1, 17))
    assert shared_steps <= steps * 1.2


@pytest.mark.parametrize("leaves", [31, 32, 128])
def test_unrelated_prefabs_do_not_force_one_walk_per_owner(consumer_db, leaves):
    paths = {i: f"{i}.asset" for i in range(513)}
    paths[0] = "Level.unity"
    paths.update({-i: f"{i}.prefab" for i in range(1, leaves + 1)})
    edges = [(i, i + 1) for i in range(512)] + [(0, -i) for i in range(1, leaves + 1)]
    summary = _graph(consumer_db, paths, paths, edges)
    shared, individual = _compare_to_individual_searches(consumer_db, summary, range(1, 513))
    assert shared * 10 < individual


@pytest.mark.parametrize("extra", [62, 63, 127])
def test_relevant_prefabs_span_mask_blocks_without_repeating_chain(consumer_db, extra):
    paths = {i: f"item{i}.asset" for i in range(513)}
    paths[0] = "A.unity"
    paths.update({-i: f"B{i}.prefab" for i in range(1, extra + 1)})
    paths[513] = "leaf.asset"
    edges = [(i, i + 1) for i in range(512)] + [(-i, 513) for i in range(1, extra + 1)]
    summary = _graph(consumer_db, paths, paths, edges)
    owners = sorted(range(1, 514), key=str)
    _affected(consumer_db, owners)
    actual = list(_consumers(consumer_db, "main", summary))
    expected = []
    for owner in owners:
        _affected(consumer_db, [owner])
        expected.extend(_consumers(consumer_db, "main", summary))
    assert actual == expected


@pytest.mark.parametrize("leaves", [0, 3, 4, 6])
def test_prefab_probe_does_not_walk_long_unrelated_tail(consumer_db, leaves):
    paths = {i: f"{i}.asset" for i in range(5000)}
    paths[0] = "Root.unity"
    paths.update({-i: f"{i}.prefab" for i in range(1, leaves + 1)})
    edges = (
        [(0, i) for i in range(1, 18)]
        + [(0, -i) for i in range(1, leaves + 1)]
        + [(i, i + 1) for i in range(17, 4999)]
    )
    summary = _graph(consumer_db, paths, paths, edges)
    shared, individual = _compare_to_individual_searches(consumer_db, summary, range(1, 17))
    assert shared < individual * 6


def test_wide_fan_in_keeps_the_shared_tail_on_the_reverse_path(consumer_db):
    n = 2000
    paths = {i: f"{i}.asset" for i in range(n + 17)}
    paths[0] = "Root.unity"
    paths.update({-i: f"{i}.prefab" for i in range(1, 129)})
    edges = (
        [(0, -i) for i in range(1, 129)]
        + [(-i, 1) for i in range(1, 129)]
        + [(i, i + 1) for i in range(1, n)]
        + [(0, i) for i in range(n + 1, n + 17)]
    )
    summary = _graph(consumer_db, paths, paths, edges)
    costs = []
    for count in (15, 16):
        _affected(consumer_db, range(n, n + count))
        cost = []
        consumer_db.set_progress_handler(lambda samples=cost: samples.append(None), 1000)
        try:
            rows = list(_consumers(consumer_db, "main", summary))
        finally:
            consumer_db.set_progress_handler(None, 0)
        assert len(rows) == 128 + 2 * count
        costs.append(len(cost))
    assert costs[1] < costs[0] * 3


@pytest.mark.parametrize("stage", ["ancestors", "branches", "coverage"])
def test_consumer_interruption_keeps_primary_error(consumer_db, stage):
    db = consumer_db
    n = 128
    paths = {i: f"{i}.asset" for i in range(n)}
    paths[0] = "root.unity"
    summary = _graph(db, paths, paths, [(i, i + 1) for i in range(n - 1)])
    _affected(db, range(1, n))
    db.commit()
    db.execute("BEGIN")
    active = False

    def trace(sql):
        nonlocal active
        active = f"INTO {stage}" in sql and "INSERT" in sql

    def interrupt():
        if active:
            db.set_progress_handler(None, 0)
            return 1
        return 0

    db.set_trace_callback(trace)
    db.set_progress_handler(interrupt, 1)
    with pytest.raises(sqlite3.OperationalError, match="interrupted"):
        list(_consumers(db, "main", summary))
    db.set_progress_handler(None, 0)
    db.set_trace_callback(None)
    db.rollback()
    assert len(list(_consumers(db, "main", summary))) == 2 * (n - 1)


@pytest.mark.parametrize("extra", [256, 257])
def test_independent_fan_in_does_not_repeat_a_shared_chain(consumer_db, extra):
    paths = {i: f"{i}.asset" for i in range(258)}
    paths[0] = "root.unity"
    paths.update({-i: f"{i}.prefab" for i in range(1, extra + 1)})
    edges = (
        [(i, i + 1) for i in range(256)]
        + [(-i, 257) for i in range(1, extra + 1)]
        + [(0, -i) for i in range(1, extra + 1)]
    )
    summary = _graph(consumer_db, paths, paths, edges)
    _affected(consumer_db, range(1, 258))
    samples = []
    consumer_db.set_progress_handler(lambda: samples.append(None), 1000)
    result = list(_consumers(consumer_db, "main", summary))
    consumer_db.set_progress_handler(None, 0)
    from services.verification.dependency_diff import _reverse_consumers

    assert result == list(_reverse_consumers(consumer_db, "main"))
    assert len(samples) < 900


def test_sparse_reverse_plan_avoids_ordered_full_asset_scan_and_releases_tables(consumer_db):
    paths = {i: f"{i}.asset" for i in range(2048)}
    paths[0] = "root.unity"
    summary = _graph(consumer_db, paths, paths, [(0, i) for i in range(1, len(paths))])
    _affected(consumer_db, range(1, 65))
    for _ in range(2):
        cost = []
        consumer_db.set_progress_handler(lambda samples=cost: samples.append(None), 1000)
        result = list(_consumers(consumer_db, "main", summary))
        consumer_db.set_progress_handler(None, 0)
        assert len(result) == 128 and len(cost) < 50


def test_three_changed_leaves_do_not_multiply_long_shared_prefab_tail(consumer_db):
    n = 500
    paths = {i: f"{i}.asset" for i in range(n + 19)}
    paths[0] = "root.unity"
    paths.update({-i: f"{i}.prefab" for i in range(1, 129)})
    edges = (
        [(0, -i) for i in range(1, 129)]
        + [(-i, 1) for i in range(1, 129)]
        + [(i, i + 1) for i in range(1, n)]
        + [(0, i) for i in range(n + 1, n + 16)]
        + [(n, i) for i in range(n + 16, n + 19)]
    )
    summary = _graph(consumer_db, paths, paths, edges)
    costs = []
    for k in (17, 18):
        _affected(consumer_db, range(n + 1, n + 1 + k))
        cost = []
        consumer_db.set_progress_handler(lambda samples=cost: samples.append(None), 1000)
        result = list(_consumers(consumer_db, "main", summary))
        consumer_db.set_progress_handler(None, 0)
        assert len(result) == 2 * k + 128 * (k - 15)
        costs.append(len(cost))
    assert costs[1] < 4 * costs[0]

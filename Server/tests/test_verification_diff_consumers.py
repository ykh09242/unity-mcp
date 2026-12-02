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

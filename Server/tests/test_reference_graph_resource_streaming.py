"""Bulk C# and external lookups start emitting before traversing their catalog fanout."""

from concurrent.futures import ThreadPoolExecutor
from dataclasses import asdict

import pytest

from services.reference_graph.analysis import AnalysisIndex, Catalog, parse_csharp
from services.reference_graph.external import document_events
from services.reference_graph.reconcile import Reconciler
from services.reference_graph.store import Edge, GraphScope, GraphStore, RevisionConflict
from services.reference_graph.workspace import GraphWorkspace
from tests.test_reference_graph_reconcile import Editor, allowed


class ObservedKeys(list):
    reads = 0

    def __getitem__(self, index):
        self.reads += 1
        return super().__getitem__(index)


def test_external_scan_budget_charges_matching_memberships_and_preserves_empty_miss_cost():
    catalog = Catalog(
        [
            {
                "guid": "a",
                "path": "Assets/a",
                "keys": [
                    {"scheme": "addressables", "value": "hit"},
                    {"scheme": "addressables_label", "value": "hit"},
                ],
            }
        ]
    )

    def scan(value):
        visits = 0

        def visit():
            nonlocal visits
            visits += 1

        edges = list(document_events("doc.json", value, catalog, [], visit=visit))
        return edges, visits

    # The same JSON array and scalar take the same parser work. An unmatched
    # string's five fixed index probes do not consume extra collection items.
    _, parser_cost = scan("[123]")
    assert scan('["absent"]') == ([], parser_cost)
    edges, visits = scan('["hit"]')
    assert [edge.target for edge in edges] == ["asset:a"]
    assert visits == parser_cost + 2


@pytest.mark.parametrize("consumer", ["csharp", "mapped", "unmapped", "folder"])
def test_bulk_catalog_first_edge_work_is_bounded_and_delta_is_current(consumer):
    size = 20000
    keys = [
        {"scheme": "addressables", "value": "group"},
        {"scheme": "addressables_label", "value": "group"},
    ]
    catalog = Catalog(
        {
            "guid": f"{i:032x}",
            "path": f"Assets/{i}",
            "keys": [*keys, {"scheme": "resources", "value": f"group/{i}"}],
        }
        for i in reversed(range(size))
    )
    visits = 0
    cancelled = False

    def visit():
        nonlocal visits
        visits += 1
        if cancelled:
            raise InterruptedError("cancelled bulk lookup")

    def events():
        if consumer == "csharp":
            caller = parse_csharp(
                "caller",
                "Assets/C.cs",
                'class C { void M() { UnityEngine.AddressableAssets.Addressables.LoadAssetsAsync<object>("group", null); } }',
            )
            index = AnalysisIndex([caller], catalog)
            index.check = visit
            return index.events("caller")
        mappings = (
            []
            if consumer == "unmapped"
            else [
                {
                    "field": "/value",
                    "scheme": "resources" if consumer == "folder" else "addressables",
                    "mode": "all",
                }
            ]
        )
        return document_events("doc.json", '{"value":"group"}', catalog, mappings, visit=visit)

    stream = events()
    try:
        assert next(stream).target == "asset:" + "0" * 32
        print(f"{consumer} first edge for {size} targets: {visits} visits")
        assert visits < 64
        assert next(stream).target == "asset:" + f"{1:032x}"
        cancelled = True
        with pytest.raises(InterruptedError, match="cancelled bulk lookup"):
            next(stream)
    finally:
        stream.close()
    catalog.update([], removed=[f"{i:032x}" for i in range(2)])
    cancelled = False
    stream = events()
    try:
        assert next(stream).target == "asset:" + f"{2:032x}"
    finally:
        stream.close()


def make_index(size=2000):
    assets = [
        {
            "guid": f"{i:032x}",
            "path": f"Assets/{i}",
            "keys": [{"scheme": "resources", "value": f"Folder/{i:04}"}],
        }
        for i in reversed(range(size))
    ]
    catalog = Catalog(assets)
    catalog.resource_keys = ObservedKeys(catalog.resource_keys)
    facts = parse_csharp(
        "caller",
        "Assets/Caller.cs",
        'class Caller { void M() { UnityEngine.Resources.LoadAll("Folder"); } }',
    )
    return AnalysisIndex([facts], catalog, []), catalog


def test_staging_failure_releases_catalog_with_publication_traceback_retained(
    tmp_path, monkeypatch
):
    workspace = GraphWorkspace(GraphStore.open(tmp_path, GraphScope("user", "editor", "project")))
    engine = Reconciler(workspace, Editor(), allowed)
    assert workspace.acquire(engine.worker)
    index, catalog = make_index(300)
    row = {
        "owner": "caller",
        "format": "csharp",
        "fingerprint": "1",
        "data": asdict(index.facts["caller"]),
    }

    def fail_stage(*args, **kwargs):
        raise RevisionConflict("stale catalog")

    monkeypatch.setattr(workspace, "publish_events", fail_stage)
    with pytest.raises(RevisionConflict) as failure:
        engine._analyze_batch([row], index, 0)

    def check_unlocked():
        if not catalog._lock.acquire(blocking=False):
            return False
        catalog._lock.release()
        return True

    with ThreadPoolExecutor(max_workers=1) as pool:
        assert pool.submit(check_unlocked).result()
    assert failure.value.args == ("stale catalog",)


def test_first_load_all_evidence_does_not_scan_every_resource_key():
    index, catalog = make_index()
    events = index.events("caller")
    try:
        first = next(events)
        assert isinstance(first, Edge)
        assert first.target == "asset:" + "0" * 32
        assert catalog.resource_keys.reads < 30
    finally:
        events.close()


def test_load_all_cancellation_interrupts_catalog_traversal():
    index, catalog = make_index()

    def stop():
        if catalog.resource_keys.reads >= 20:
            raise InterruptedError("stop resource walk")

    index.check = stop
    with pytest.raises(InterruptedError, match="stop resource walk"):
        list(index.events("caller"))
    assert catalog.resource_keys.reads < 30
    # Closing the cancelled iterator must release the catalog lock for future updates.
    catalog.update([{"guid": "new", "path": "Assets/New"}])


def test_streamed_resources_remain_deduplicated_ordered_and_current_after_delta():
    index, catalog = make_index(3)
    catalog.update(
        [
            {
                "guid": "0" * 32,
                "path": "Assets/0",
                "keys": [
                    {"scheme": "resources", "value": "Folder"},
                    {"scheme": "resources", "value": "Folder/0000"},
                    {"scheme": "resources", "value": "Folder/alias"},
                ],
            }
        ]
    )
    targets = [event.target for event in index.events("caller") if isinstance(event, Edge)]
    assert targets == ["asset:" + f"{i:032x}" for i in range(3)]
    assert set(targets) == catalog.resolve("resources", "Folder", "all")[0]
    catalog.update([], removed=["0" * 32])
    assert [event.target for event in index.events("caller") if isinstance(event, Edge)] == targets[
        1:
    ]

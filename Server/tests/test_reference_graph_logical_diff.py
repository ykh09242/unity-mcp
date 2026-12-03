"""Snapshot comparisons preserve authored YAML identity across reserialization."""

from pathlib import Path
import hashlib
import json

import pytest

from services.reference_graph.analysis import iter_serialized_references
from services.reference_graph.queries import GraphQueries
from services.reference_graph.store import Edge, InvalidGraphRequest
from tests.test_reference_graph_operations import setup as service_setup  # noqa: F401
from tests.test_reference_graph_queries import graph, snapshot  # noqa: F401
from tests.test_reference_graph_reconcile import setup as collection_setup  # noqa: F401


def capture(store, queries, source):
    generation = store.observe(
        "asset:scene", "code", str(store.revision()), path="Assets/Scene.unity"
    )
    store.publish(
        "asset:scene",
        "code",
        generation,
        [ref.edge() for ref in iter_serialized_references(source)],
    )
    return snapshot(queries, limit=2)


def changes(queries, before, after, **options):
    result = []
    cursor = None
    while True:
        page = queries.diff(before, after, limit=1, cursor=cursor, **options)
        result.extend(page["changes"])
        if not (cursor := page["next_cursor"]):
            return result


def test_scene_line_movement_is_visible_only_in_evidence_comparison(graph):
    store, queries = graph
    source = (
        Path(__file__).resolve().parents[2]
        / "TestProjects/UnityMCPTests/Assets/Scenes/SampleScene.unity"
    ).read_text()
    old = capture(store, queries, source)
    new = capture(
        store,
        queries,
        source.replace("RenderSettings:\n", "RenderSettings:\n  # unchanged targets\n"),
    )
    evidence = changes(queries, old, new)
    assert sorted(row["change"] for row in evidence) == ["added", "added", "removed", "removed"]
    assert changes(GraphQueries(store), old, new, comparison="logical") == []
    cursor = queries.diff(old, new, limit=1, comparison="logical")["next_cursor"]
    with pytest.raises(InvalidGraphRequest, match="another comparison"):
        queries.diff(old, new, cursor=cursor)


def test_logical_comparison_distinguishes_fields_targets_objects_and_occurrences(graph):
    store, queries = graph
    target = f"{{fileID: -10, guid: {'b' * 32}}}"
    source = f"""--- !u!114 &-1 stripped
Component:
  first: {target}
  second: {target}
  escaped/key~:
  - ref: {target}
  - ref: {target}
  duplicate: {target}
  duplicate: {target}
--- !u!114 &2
Component:
  first: {target}
"""
    before = capture(store, queries, source)
    new = (
        source.replace("fileID: -10", "fileID: 12", 1)
        .replace("  second: " + target, "  second: " + target.replace("b" * 32, "c" * 32))
        .replace("  duplicate: " + target + "\n", "")
        .replace("&2\n", "&3\n")
    )
    after = capture(store, queries, new)
    diff = changes(queries, before, after, comparison="logical")
    delta = {
        (
            row["change"],
            edge["source_file_id"],
            edge["source_field_path"],
            edge["target"],
            edge["target_file_id"],
            row["count"],
        )
        for row in diff
        for edge in [row["before"] or row["after"]]
    }
    b, c = "asset:" + "b" * 32, "asset:" + "c" * 32
    assert len(diff) == 7
    assert delta == {
        ("removed", "-1", "/Component/first/guid", b, "-10", 1),
        ("added", "-1", "/Component/first/guid", b, "12", 1),
        ("removed", "-1", "/Component/second/guid", b, "-10", 1),
        ("added", "-1", "/Component/second/guid", c, "-10", 1),
        ("removed", "-1", "/Component/duplicate/guid", b, "-10", 2),
        ("removed", "2", "/Component/first/guid", b, "-10", 1),
        ("added", "3", "/Component/first/guid", b, "-10", 1),
    }
    assert {
        ref.source_field_path
        for ref in iter_serialized_references(source)
        if "escaped" in ref.source_field_path
    } == {"/Component/escaped~1key~0/0/ref/guid", "/Component/escaped~1key~0/1/ref/guid"}


def test_legacy_snapshot_and_unanchored_evidence_keep_original_comparison(graph):
    store, queries = graph
    source = "ref: {fileID: 7, guid: " + "b" * 32 + "}"
    before = capture(store, queries, source)
    store.put_declaration("manual", "asset:scene", Edge("target", "manual"), expected_version=0)
    after = capture(store, queries, "\n" + source)
    delta = changes(queries, before, after, comparison="logical")
    assert len(delta) == 3 and all(row["comparison"] == "evidence" for row in delta)
    with store._connect(write=True) as db:
        db.execute("UPDATE graph_snapshot_refs SET version='legacy' WHERE snapshot=?", (before,))
    with pytest.raises(InvalidGraphRequest, match="lacks a logical comparison index"):
        queries.diff(before, after, comparison="logical")
    assert len(changes(queries, before, after)) == 3


@pytest.mark.asyncio
@pytest.mark.parametrize("version", [21, 22])
async def test_upgrade_recollects_old_field_paths_even_when_yaml_bytes_are_unchanged(
    collection_setup, monkeypatch, version
):
    from services.reference_graph import reconcile

    monkeypatch.setattr(reconcile, "ANALYSIS_VERSION", version)
    store, workspace, editor, engine = collection_setup
    guid = "b" * 32
    source = f"--- !u!114 &123\nComponent:\n  ref: {{fileID: 6, guid: {guid}}}\n"
    owner = editor.add(1, "Assets/Fixture.unity", source)
    script = editor.add(2, "Assets/Fixture.cs", "class Fixture {}")
    editor.assets[owner[6:]]["source_format"] = "unity_yaml"

    async def collect(action, **params):
        page = await editor(action, **params)
        if action == "source" and params["guid"] == owner[6:]:
            page["source_format"] = "unity_yaml"
        return page

    engine._collector = collect
    assert await engine.reconcile()
    with store._connect(write=True) as db:
        workspace._set(db, "analysis_version", 20)
        db.execute(
            "UPDATE graph_documents SET fingerprint=?,payload=? WHERE owner=?",
            (
                hashlib.sha256(source.encode()).hexdigest(),
                (json.dumps([guid, 3, "6", "", ""]) + "\n").encode(),
                owner,
            ),
        )
    assert workspace.documents([owner])[0]["data"]["references"][0].source_field_path == ""
    editor.calls.clear()
    assert await engine.reconcile()
    requested = {p["guid"] for action, p in editor.calls if action == "source"}
    # v21 enriched YAML paths. v22 also refreshed C# call analysis.
    expected = {owner[6:]} if version == 21 else {owner[6:], script[6:]}
    assert requested == expected
    assert (
        workspace.documents([owner])[0]["data"]["references"][0].source_field_path
        == "/Component/ref/guid"
    )
    assert store.query(owner)["edges"][0]["source_file_id"] == "123"


@pytest.mark.asyncio
async def test_diff_tool_routes_logical_comparison(service_setup):
    service, ctx = service_setup
    try:
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        queries = entry.workspace.queries()
        source = "--- !u!114 &1\nC:\n  ref: {fileID: 4, guid: " + "c" * 32 + "}"
        before = capture(queries.store, queries, source)
        after = capture(queries.store, queries, source.replace("C:\n", "C:\n  # comment\n"))
        result = await service.execute(
            ctx, "diff", {"before": before, "after": after, "comparison": "logical"}
        )
        assert result["data"]["changes"] == [] and result["data"]["comparison"] == "logical"
    finally:
        await service.aclose()

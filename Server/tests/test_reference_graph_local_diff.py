"""Opt-in snapshot coverage of same-asset references in saved Unity YAML."""

import hashlib
from pathlib import Path

import pytest

from services.reference_graph.analysis import iter_serialized_references
from services.reference_graph.queries import GraphQueries
from services.reference_graph.store import InvalidGraphRequest
from tests.lifecycle import FixtureProgress
from tests.test_reference_graph_logical_diff import changes
from tests.test_reference_graph_operations import setup as service_setup  # noqa: F401
from tests.test_reference_graph_reconcile import setup as collection_setup  # noqa: F401


def test_only_anchored_non_null_single_field_mappings_are_local():
    source = """--- !u!114 &-3 stripped
Component:
  refs:
  - ref: {fileID: -18}
  - ref: {fileID: 0}
  - ref: {fileID: -000}
  - ref: {fileID: 10, guid: 00000000000000000000000000000000}
  - ref: {fileID: 10, guid: {}}
  - ref: {fileID: 10, guid: abcdefabcdefabcdefabcdefabcdefab}
  custom: {fileID: 10, weight: 5}
---
Component:
  ref: {fileID: -18}
"""
    refs = list(iter_serialized_references(source, owner_guid="a" * 32))
    local, external = (ref.edge() for ref in refs)
    assert (local.source_file_id, local.source_field_path, local.target_file_id) == (
        "-3",
        "/Component/refs/0/ref/fileID",
        "-18",
    )
    assert local.kind == "serialized_local_reference" and local.target == "asset:" + "a" * 32
    assert external.kind == "serialized_object_reference"
    assert external.target == "asset:abcdefabcdefabcdefabcdefabcdefab"


def snapshot(queries, **options):
    page = queries.snapshot(limit=3, **options)
    progress = FixtureProgress(100, "sample scene snapshot")
    while page["next_cursor"]:
        progress.step(page["next_cursor"])
        page = queries.snapshot(limit=3, cursor=page["next_cursor"], **options)
    return page["snapshot"]["id"]


@pytest.mark.asyncio
async def test_sample_scene_local_sun_reference_clears_restores_and_moves(collection_setup):
    store, workspace, editor, engine = collection_setup
    scene_path = "Assets/Scenes/SampleScene.unity"
    sample = Path(__file__).resolve().parents[2] / "TestProjects/UnityMCPTests" / scene_path
    source = sample.read_text()
    sun = "  m_Sun: {fileID: 705507994}"
    assert source.count(sun) == 1 and "--- !u!108 &705507994" in source

    async def collect(action, **params):
        result = await editor(action, **params)
        if action == "source":
            result["source_format"] = "unity_yaml"
        return result

    engine._collector = collect
    owner = editor.add(1, scene_path, source)
    editor.assets[owner[6:]]["source_format"] = "unity_yaml"
    assert await engine.reconcile()
    queries = workspace.queries()
    before = snapshot(queries, include_local_references=True)
    default = snapshot(queries)
    saved = {row["id"]: row for row in queries.snapshots()["snapshots"]}
    assert saved[before]["include_local_references"]
    assert "include_local_references" not in saved[default]
    first = queries.snapshot(limit=1, include_local_references=True)
    with pytest.raises(InvalidGraphRequest, match="Cursor belongs"):
        queries.snapshot(limit=1, cursor=first["next_cursor"])
    assert queries.release(first["query_id"])
    assert all(row["target"] != owner for row in store.query(owner)["edges"])
    assert all(
        row["target"] != owner for row in queries.impact(owner, direction="outgoing")["edges"]
    )
    with pytest.raises(InvalidGraphRequest, match="same include_local_references"):
        queries.diff(default, before)

    async def edit(text):
        editor.sources[owner[6:]] = text.encode()
        editor.event(scene_path)
        assert await engine.reconcile()
        return snapshot(queries, include_local_references=True)

    cleared = await edit(source.replace(sun, "  m_Sun: {fileID: 0}"))
    assert changes(queries, default, snapshot(queries), comparison="logical") == []
    restored = await edit(source)
    for old, new, action in [(before, cleared, "removed"), (cleared, restored, "added")]:
        delta = changes(queries, old, new, comparison="logical")
        assert len(delta) == 1
        change = delta[0]
        assert (change["change"], change["count"]) == (action, 1)
        edge = change["before"] or change["after"]
        assert (edge["owner"], edge["target"]) == (owner, owner)
        assert (edge["source_file_id"], edge["target_file_id"], edge["source_field_path"]) == (
            "2",
            "705507994",
            "/RenderSettings/m_Sun/fileID",
        )
    adjacent = "  m_IndirectSpecularColor: {r: 0, g: 0, b: 0, a: 1}"
    moved = await edit(source.replace(sun + "\n" + adjacent, adjacent + "\n" + sun))
    assert changes(GraphQueries(store), restored, moved, comparison="logical") == []
    sun_changes = [
        row["change"]
        for row in changes(queries, restored, moved)
        if (row["before"] or row["after"]).get("source_field_path")
        == "/RenderSettings/m_Sun/fileID"
    ]
    assert sorted(sun_changes) == ["added", "removed"]


@pytest.mark.asyncio
@pytest.mark.parametrize("previous_version", [22, 23])
async def test_upgrade_recollects_unchanged_previously_empty_yaml(
    collection_setup, previous_version
):
    from services.reference_graph.store import _hash

    store, workspace, editor, engine = collection_setup
    source = "--- !u!114 &9\nComponent:\n  field: {fileID: -8}\n"
    owner = editor.add(1, "Assets/OnlyLocal.asset", source)
    editor.assets[owner[6:]]["source_format"] = "unity_yaml"

    async def collect(action, **params):
        page = await editor(action, **params)
        if action == "source":
            page["source_format"] = "unity_yaml"
        return page

    engine._collector = collect
    assert await engine.reconcile()
    with store._connect(write=True) as db:
        workspace._set(db, "analysis_version", previous_version)
        db.execute(
            "UPDATE graph_documents SET payload=?,fingerprint=? WHERE owner=?",
            (
                b"",
                _hash(("serialized_field_paths_v1", hashlib.sha256(source.encode()).hexdigest())),
                owner,
            ),
        )
        db.execute("DELETE FROM edges WHERE owner=?", (owner,))
    editor.calls.clear()
    assert await engine.reconcile()
    assert any(action == "source" for action, _ in editor.calls)
    [edge] = workspace.queries().snapshot(include_local_references=True)["edges"]
    assert edge["owner"] == edge["target"] == owner and edge["target_file_id"] == "-8"
    editor.calls.clear()
    assert await engine.reconcile()
    assert not any(action == "source" for action, _ in editor.calls)


@pytest.mark.asyncio
async def test_snapshot_tool_accepts_boolean_and_binds_the_capture_mode(service_setup):
    service, ctx = service_setup
    try:
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        options = {"include_local_references": True}
        result = await service.execute(ctx, "snapshot", options)
        assert result["data"]["snapshot"]["include_local_references"] is True
        with pytest.raises(InvalidGraphRequest, match="must be a boolean"):
            await service.execute(ctx, "snapshot", {"include_local_references": "false"})
    finally:
        await service.aclose()

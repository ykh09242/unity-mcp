from copy import deepcopy
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from services.script_quality.impact import declaration_changes, inspect_script_impact


def result(name="count", kind="field", type_name="int", former=None):
    return {
        "source_token": "a" * 64,
        "project_id": "project",
        "environment_signature": "env",
        "complete": True,
        "stale": False,
        "declarations_complete": True,
        "selected_files": [{"path": "Assets/C.cs", "guid": "b" * 32, "bytes_sha256": "c" * 64}],
        "declarations": [
            {
                "path": "Assets/C.cs",
                "container": "C",
                "kind": kind,
                "name": name,
                "type": type_name,
                "signature": name + "(" + type_name + ")",
                "serialized": kind == "field",
                "former_names": former or [],
            }
        ],
    }


def test_field_rename_with_migration_is_reported_without_claiming_safe_conversion():
    delta = declaration_changes(result(), result("total", former=["count"]))
    assert delta["complete"]
    assert delta["changes"][0]["change"] == "field_renamed_with_alias"
    assert delta["changes"][0]["name"] == "count"
    assert delta["changes"][0]["replacement_name"] == "total"
    assert (
        declaration_changes(result(), result("total"))["changes"][0]["change"]
        == "field_removed_or_renamed"
    )
    assert (
        declaration_changes(result(), result(type_name="string"))["changes"][0]["change"]
        == "serialized_type_changed"
    )


@pytest.mark.parametrize(
    "kind,old,new,reason",
    [
        ("field", {"type": "int*[4]"}, {"type": "int*[8]"}, "serialized_type_changed"),
        (
            "field",
            {"serializable_attribute": True},
            {"serializable_attribute": False},
            "field_type_serializability_changed",
        ),
        (
            "type",
            {"serializable_attribute": True},
            {"serializable_attribute": False},
            "serializable_attribute_changed",
        ),
        ("type", {"type": "A"}, {"type": "B"}, "base_type_changed"),
    ],
)
def test_layout_changes_use_declared_facts(kind, old, new, reason):
    before = result(kind=kind)
    before["declarations"][0].update(old)
    assert declaration_changes(before, before)["changes"] == []
    after = deepcopy(before)
    after["declarations"][0].update(new)
    assert declaration_changes(before, after)["changes"][0]["change"] == reason


@pytest.mark.parametrize(
    "current,reason",
    [
        (result("<HitPoints>k__BackingField"), "field_removed_or_renamed"),
        (
            result("<HitPoints>k__BackingField", former=["<Health>k__BackingField"]),
            "field_renamed_with_alias",
        ),
        (result("<Health>k__BackingField", type_name="string"), "serialized_type_changed"),
    ],
)
def test_backing_field_changes_compare_the_stored_name(current, reason):
    before = result("<Health>k__BackingField")
    assert declaration_changes(before, current)["changes"][0]["change"] == reason
    deleted = result()
    deleted["declarations"] = []
    assert (
        declaration_changes(before, deleted)["changes"][0]["change"] == "field_removed_or_renamed"
    )


def test_method_rename_and_signature_changes_are_not_assumed_to_migrate_events():
    assert (
        declaration_changes(result("Click", "method"), result("Other", "method"))["changes"][0][
            "change"
        ]
        == "method_removed_or_renamed"
    )
    assert (
        declaration_changes(result("Click", "method"), result("Click", "method", "string"))[
            "changes"
        ][0]["change"]
        == "method_signature_changed"
    )


@pytest.mark.parametrize(
    "key,value",
    [
        ("complete", False),
        ("stale", True),
        ("declarations_complete", False),
        ("environment_signature", "other"),
    ],
)
def test_incomplete_or_incompatible_declarations_cannot_claim_changes(key, value):
    current = result("total")
    current[key] = value
    delta = declaration_changes(result(), current)
    assert not delta["complete"] and not delta["changes"]


def graph_page(revision=4, cursor=None):
    return {
        "success": True,
        "data": {
            "revision": revision,
            "scope": "graph-scope",
            "edges": [
                {
                    "id": "edge",
                    "owner": "asset:" + "d" * 32,
                    "target": "asset:" + "b" * 32,
                    "source_path": "Assets/C.prefab",
                    "kind": "unity_dependency",
                    "provider": "unity",
                }
            ],
            "next_cursor": cursor,
            "graph_status": {
                "current": True,
                "revision": revision,
                "consistency": "checked_snapshot",
                "providers": {"unity": {"current": True}},
            },
        },
    }


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "current,reason,names",
    [
        (result("total"), "field_alias_removed", ["count"]),
        (result("sum", former=["total"]), "field_renamed_with_alias", ["total", "count"]),
        (result("total", former=["count", "older"]), None, []),
    ],
)
async def test_only_retired_aliases_request_old_yaml_evidence(current, reason, names):
    before = result("total", former=["count"])
    graph = SimpleNamespace(execute=AsyncMock(return_value=graph_page()))
    native = AsyncMock(
        return_value={
            "success": True,
            "data": {"assets": [{"path": "Assets/C.prefab", "members": []}]},
        }
    )
    page = await inspect_script_impact(
        None,
        current,
        before,
        options={"analysis_id": "e" * 32},
        owner=("u", "p"),
        secret=b"test",
        graph=graph,
        native=native,
    )
    assert page["comparison_complete"]
    if reason:
        assert page["changes"][0]["change"] == reason
        assert page["changes"][0]["retired_aliases"] == ["count"]
    else:
        assert page["changes"] == []
    assert [row["name"] for row in native.call_args.args[0]["members"]] == names


@pytest.mark.asyncio
async def test_renamed_members_report_owning_asset_observed_method_and_new_aliased_field():
    before = result("oldCount")
    after = result("newCount", former=["oldCount"])
    before["declarations"].extend(result("OldClick", "method")["declarations"])
    after["declarations"].extend(result("RenamedClick", "method")["declarations"])
    members = [
        {
            "kind": "field",
            "name": "oldCount",
            "certainty": "confirmed_reference",
            "basis": "serialized_top_level_field",
        },
        {
            "kind": "method",
            "name": "OldClick",
            "certainty": "confirmed_reference",
            "basis": "persistent_call_local_target",
        },
    ]
    graph = SimpleNamespace(execute=AsyncMock(return_value=graph_page()))
    native = AsyncMock(
        return_value={
            "success": True,
            "data": {"assets": [{"path": "Assets/C.prefab", "members": members}]},
        }
    )
    page = await inspect_script_impact(
        None,
        after,
        before,
        options={"analysis_id": "e" * 32},
        owner=("u", "p"),
        secret=b"test",
        graph=graph,
        native=native,
    )
    (finding,) = page["findings"]
    assert finding["asset_path"] == "Assets/C.prefab"
    assert finding["member_evidence"] == members
    changes = {row["name"]: row for row in finding["changed_members"]}
    assert changes["oldCount"]["change"] == "field_renamed_with_alias"
    assert changes["oldCount"]["replacement_name"] == "newCount"
    assert changes["OldClick"]["change"] == "method_removed_or_renamed"


@pytest.mark.asyncio
async def test_dependency_is_only_potential_and_missing_baseline_still_returns_references():
    graph = SimpleNamespace(execute=AsyncMock(return_value=graph_page()))
    native = AsyncMock(
        return_value={"success": True, "data": {"assets": [], "coverage_gaps": ["binary_asset"]}}
    )
    page = await inspect_script_impact(
        None,
        result(),
        None,
        options={"analysis_id": "e" * 32},
        owner=("u", "p"),
        secret=b"secret",
        graph=graph,
        native=native,
    )
    assert "change_comparison_unavailable" in page["coverage_gaps"]
    assert page["findings"][0]["certainty"] == "potential_reference"
    assert page["findings"][0]["member_evidence"] == []
    assert not page["complete"]
    assert graph.execute.call_args_list[0].args[2]["consistency"] == "checked"


@pytest.mark.asyncio
async def test_graph_drift_during_native_observation_refuses_page():
    graph = SimpleNamespace(execute=AsyncMock(side_effect=[graph_page(), graph_page(5)]))
    with pytest.raises(ValueError, match="graph_revision_changed"):
        await inspect_script_impact(
            None,
            result("total"),
            result(),
            options={"analysis_id": "e" * 32},
            owner=("u", "p"),
            secret=b"secret",
            graph=graph,
            native=AsyncMock(return_value={"success": True, "data": {"assets": []}}),
        )


@pytest.mark.asyncio
async def test_cursor_is_bound_to_analysis_baseline_owner_and_graph_revision():
    graph = SimpleNamespace(
        execute=AsyncMock(side_effect=[graph_page(cursor="next"), graph_page()])
    )
    native = AsyncMock(return_value={"success": True, "data": {"assets": []}})
    options = {"analysis_id": "e" * 32, "baseline_id": "f" * 32}
    page = await inspect_script_impact(
        None,
        result("total"),
        result(),
        options=options,
        owner=("u", "p"),
        secret=b"secret",
        graph=graph,
        native=native,
    )
    assert page["next_cursor"]
    graph.execute.reset_mock()
    with pytest.raises(ValueError, match="invalid_impact_cursor"):
        await inspect_script_impact(
            None,
            result("total"),
            result(),
            options={**options, "cursor": page["next_cursor"]},
            owner=("other", "p"),
            secret=b"secret",
            graph=graph,
            native=native,
        )
    graph.execute.assert_not_awaited()
    graph.execute.side_effect = [graph_page(5)]
    with pytest.raises(ValueError, match="graph_revision_changed"):
        await inspect_script_impact(
            None,
            result("total"),
            result(),
            options={**options, "cursor": page["next_cursor"]},
            owner=("u", "p"),
            secret=b"secret",
            graph=graph,
            native=native,
        )


def test_guid_move_preserves_declaration_comparison_but_duplicate_guid_is_ambiguous():
    current = result("total")
    current["selected_files"][0]["path"] = "Assets/Moved.cs"
    current["declarations"][0]["path"] = "Assets/Moved.cs"
    assert declaration_changes(result(), current)["complete"]
    current["selected_files"].append(deepcopy(current["selected_files"][0]))
    assert not declaration_changes(result(), current)["complete"]


@pytest.mark.asyncio
@pytest.mark.parametrize("identity_state", ["absent", "present", "relocated", "indeterminate"])
async def test_baseline_only_script_is_observed_before_classifying_deletion(identity_state):
    baseline = result()
    current = result()
    current["selected_files"][0].update(path="Assets/Survivor.cs", guid="9" * 32)
    current["declarations"] = []
    graph = SimpleNamespace(execute=AsyncMock(return_value=graph_page()))

    async def observe(request):
        if request["action"] == "identity":
            return {"success": True, "data": {"state": identity_state}}
        assert request["expected_missing"] is True
        assert request["script_guid"] == "b" * 32
        return {"success": True, "data": {"assets": [], "coverage_gaps": []}}

    native = AsyncMock(side_effect=observe)
    page = await inspect_script_impact(
        None,
        current,
        baseline,
        options={"analysis_id": "e" * 32},
        owner=("u", "p"),
        secret=b"secret",
        graph=graph,
        native=native,
    )
    assert native.call_args_list[0].args[0]["action"] == "identity"
    assert page["script_identity"]["state"] == identity_state
    if identity_state == "absent":
        assert any(row["change"] == "script_removed" for row in page["changes"])
        assert page["findings"][0]["script_path"] == "Assets/C.cs"
        assert page["findings"][0]["certainty"] == "potential_reference"
        assert "deleted_script_reference_coverage" in page["coverage_gaps"]
    else:
        assert not page["changes"]
        assert "baseline_script_deletion_unconfirmed" in page["coverage_gaps"]
        graph.execute.assert_not_awaited()


@pytest.mark.asyncio
async def test_duplicate_edges_retain_confirmed_evidence_and_mark_truncation():
    from services.script_quality.pages import encoded_size

    graph_result = graph_page()
    edges = graph_result["data"]["edges"]
    edges.extend(dict(edges[0], id=str(i)) for i in range(9))
    members = [{"name": "n" * 150, "certainty": "potential_reference"}] * 500 + [
        {"name": "late", "certainty": "confirmed_reference"}
    ]
    page = await inspect_script_impact(
        None,
        result("newCount"),
        result("oldCount"),
        options={"analysis_id": "e" * 32},
        owner=("u", "p"),
        secret=b"test",
        graph=SimpleNamespace(execute=AsyncMock(return_value=graph_result)),
        native=AsyncMock(
            return_value={
                "success": True,
                "data": {"assets": [{"path": "Assets/C.prefab", "members": members}]},
            }
        ),
    )
    assert not page["complete"] and "impact_page_limit" in page["coverage_gaps"]
    assert encoded_size(page) <= 500 * 1024 and len(page["findings"]) == 10
    for item in page["findings"]:
        assert item["member_evidence"][0]["name"] == "late"
        assert item["certainty"] == "confirmed_reference"


@pytest.mark.asyncio
@pytest.mark.parametrize("history", [False, True])
async def test_real_incoming_edge_reaches_native_asset_and_reports_member(tmp_path, history):
    from services.reference_graph.store import Edge, GraphScope, GraphStore

    store = GraphStore.open(tmp_path, GraphScope("user", "editor", "project"))
    owner = "asset:" + "d" * 32
    node = "asset:" + "b" * 32
    path = "Assets/C.prefab"
    generation = store.observe(owner, "unity", "snapshot", path=path)
    assert store.publish(owner, "unity", generation, [Edge(node, "unity_dependency")])
    page = graph_page()
    page["data"].update(store.query(node, direction="incoming"))
    assert len(page["data"]["edges"]) == 1
    if history:
        edges = page["data"]["edges"]
        edges.append(
            dict(
                edges[0],
                provider="runtime:test",
                provenance={"historical_runtime": True},
                id="past",
            )
        )

    async def observe(params):
        assert params["assets"] == [path]
        return {
            "success": True,
            "data": {
                "assets": [
                    {
                        "path": path,
                        "members": [{"name": "count", "certainty": "confirmed_reference"}],
                    }
                ]
            },
        }

    response = await inspect_script_impact(
        None,
        result("newCount"),
        result(),
        options={"analysis_id": "e" * 32},
        owner=("u", "p"),
        secret=b"test",
        graph=SimpleNamespace(execute=AsyncMock(return_value=page)),
        native=observe,
    )
    if history:
        assert response["findings"][1]["certainty"] == "potential_reference"
        assert not response["findings"][1]["member_evidence"]
        assert "reference_source_unavailable" in response["coverage_gaps"]
    assert response["complete"] is (not history)
    assert response["findings"][0]["asset_path"] == path
    assert response["findings"][0]["certainty"] == "confirmed_reference"


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "reason",
    [
        "excluded_by_collection_policy",
        "serialized_observation_unavailable",
        "member_limit",
        "impact_page_limit",
        None,
    ],
)
async def test_last_page_retains_earlier_coverage_gaps(reason):
    before, after = result(), result("other")
    initial = graph_page(cursor="second")
    if reason in {"excluded_by_collection_policy", "member_limit"}:
        initial["data"].update(
            excluded=reason == "excluded_by_collection_policy", edges=[], next_cursor=None
        )
        for payload in (before, after):
            payload["selected_files"].append(
                dict(payload["selected_files"][0], path="Assets/D.cs", guid="f" * 32)
            )
    if reason == "member_limit":
        before["declarations"] = [
            dict(before["declarations"][0], name=f"old{i}") for i in range(129)
        ]
        after["declarations"] = []
    members = (
        [{"name": "x" * 300, "certainty": "potential_reference"}] * 1800
        if reason == "impact_page_limit"
        else []
    )
    observation = {
        "success": reason != "serialized_observation_unavailable",
        "data": {"assets": [{"path": "Assets/C.prefab", "members": members}]},
    }
    graph = SimpleNamespace(
        execute=AsyncMock(side_effect=[initial, graph_page(), graph_page(), graph_page()])
    )
    native = AsyncMock(
        side_effect=[
            observation,
            {"success": True, "data": {"assets": [{"path": "Assets/C.prefab", "members": []}]}},
        ]
    )
    opts = {"analysis_id": "e" * 32}

    async def read():
        return await inspect_script_impact(
            None,
            after,
            before,
            options=opts,
            owner=("u", "p"),
            secret=b"test",
            graph=graph,
            native=native,
        )

    first = await read()
    assert first["next_cursor"] and not first["complete"]
    opts["cursor"] = first["next_cursor"]
    terminal = await read()
    assert terminal["next_cursor"] is None
    assert terminal["complete"] is (reason is None)
    assert terminal["coverage_gaps"] == ([reason] if reason else [])


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "reply",
    [
        # Dispatcher and handler faults normalize to a failed reply whose data is null.
        {"success": False, "message": None, "error": "Asset exceeds 2 MiB", "data": None},
        # A typed failure serialized without empty fields carries no data key.
        {"success": False, "error": "Asset exceeds 2 MiB"},
        # A structured refusal keeps its data object and its own coverage gaps.
        {
            "success": False,
            "error": "script_quality_unavailable",
            "data": {"reason": "asset_limit", "coverage_gaps": ["asset_limit"]},
        },
    ],
    ids=["null_data", "missing_data", "structured_refusal"],
)
async def test_failed_native_observation_keeps_graph_findings_with_a_coverage_gap(reply):
    graph = SimpleNamespace(execute=AsyncMock(return_value=graph_page()))
    page = await inspect_script_impact(
        None,
        result("total"),
        result(),
        options={"analysis_id": "e" * 32},
        owner=("u", "p"),
        secret=b"secret",
        graph=graph,
        native=AsyncMock(return_value=reply),
    )
    expected = {"serialized_observation_unavailable"}
    if isinstance(reply.get("data"), dict):
        expected.add("asset_limit")
    assert set(page["coverage_gaps"]) == expected
    assert not page["complete"]
    (finding,) = page["findings"]
    assert finding["asset_path"] == "Assets/C.prefab"
    assert finding["certainty"] == "potential_reference"
    assert finding["member_evidence"] == []
    assert finding["changed_members"][0]["change"] == "field_removed_or_renamed"

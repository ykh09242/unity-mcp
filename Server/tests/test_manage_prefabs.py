"""Tests for manage_prefabs tool."""

import asyncio
import inspect
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from services.tools.manage_prefabs import manage_prefabs
from services.registry import get_registered_tools


@pytest.mark.asyncio
async def test_trace_property_uses_exact_leaf_and_preserves_dirty_state(mock_unity, monkeypatch):
    guard = AsyncMock(return_value=None)
    monkeypatch.setattr("services.tools.manage_prefabs.preflight", guard)
    ctx = SimpleNamespace()
    result = await manage_prefabs(
        ctx, action="trace_property", target=314, object_id=315, property_path="m_Intensity"
    )
    assert result["success"]
    assert mock_unity["params"] == {
        "action": "trace_property",
        "target": 314,
        "objectId": 315,
        "propertyPath": "m_Intensity",
    }
    guard.assert_awaited_once_with(ctx, wait_for_no_compile=True, refresh_if_dirty=False)


@pytest.mark.asyncio
@pytest.mark.parametrize("path", [None, "", " ", "x" * 513])
async def test_trace_requires_a_single_bounded_path(mock_unity, path):
    result = await manage_prefabs(
        SimpleNamespace(), action="trace_property", target=1, property_path=path
    )
    assert result["success"] is False
    assert "params" not in mock_unity


@pytest.mark.asyncio
async def test_contents_preview_forwards_flag_and_preserves_edit_payload(mock_unity):
    properties = {"RectTransform": {"m_AnchoredPosition": {"x": 12, "y": 34}}}
    result = await manage_prefabs(
        SimpleNamespace(),
        action="modify_contents",
        prefab_path="Assets/Panel.prefab",
        component_properties=properties,
        preview_only=True,
    )
    assert result["success"] is True
    assert mock_unity["params"]["previewOnly"] is True
    assert mock_unity["params"]["componentProperties"] == properties


@pytest.mark.asyncio
async def test_component_preview_preserves_explicit_scope(mock_unity):
    result = await manage_prefabs(
        SimpleNamespace(),
        action="modify_contents",
        prefab_path="Assets/Panel.prefab",
        component_properties={"RectTransform": {"m_AnchoredPosition.x": 42}},
        preview_only=True,
        preview_scope="components",
    )
    assert result["success"] is True
    assert mock_unity["params"]["previewScope"] == "components"


@pytest.mark.asyncio
@pytest.mark.parametrize("preview", [True, False])
async def test_revision_checked_hierarchy_target_reaches_preview_and_write(mock_unity, preview):
    target = {"hierarchyKey": "0/1", "revision": "observed"}
    result = await manage_prefabs(
        SimpleNamespace(),
        action="modify_contents",
        prefab_path="Assets/Panel.prefab",
        target=target,
        set_active=False,
        preview_only=preview,
    )
    assert result["success"]
    assert mock_unity["params"]["target"] == target


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("action", "target"),
    [
        ("modify_contents", {"hierarchyKey": "0/1"}),
        ("modify_contents", {"hierarchyKey": "0/1", "revision": ""}),
        ("create_from_gameobject", {"hierarchyKey": "0/1", "revision": "observed"}),
    ],
)
async def test_incomplete_or_misplaced_hierarchy_target_is_refused(mock_unity, action, target):
    result = await manage_prefabs(
        SimpleNamespace(), action=action, prefab_path="Assets/Panel.prefab", target=target
    )
    assert result["success"] is False
    assert "params" not in mock_unity


@pytest.mark.asyncio
async def test_preview_limit_follow_up_preserves_selected_editor(monkeypatch, mock_unity):
    arguments = {
        "action": "modify_contents",
        "prefab_path": "Assets/Panel.prefab",
        "preview_only": True,
        "preview_scope": "components",
    }
    response = {
        "success": False,
        "code": "prefab_preview_limit_exceeded",
        "data": {"follow_up": {"next_call": {"tool": "prefab_contents", "arguments": arguments}}},
    }
    monkeypatch.setattr(
        "services.tools.manage_prefabs.send_with_unity_instance", AsyncMock(return_value=response)
    )
    monkeypatch.setattr(
        "services.tools.manage_prefabs.get_unity_instance_from_context",
        AsyncMock(return_value="Selected@abc"),
    )
    result = await manage_prefabs(
        SimpleNamespace(),
        action="modify_contents",
        prefab_path="Assets/Panel.prefab",
        preview_only=True,
    )
    assert result["data"]["follow_up"]["next_call"]["arguments"]["unity_instance"] == "Selected@abc"


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "changes",
    [
        {"preview_only": False},
        {"preview_scope": "unknown"},
        {"component_properties": {}},
        {"name": "renamed"},
        {"set_active": False},
        {"position": [1, 2, 3]},
        {"components_to_add": ["Rigidbody"]},
        {"delete_child": "Child"},
        {"action": "get_info"},
    ],
)
async def test_component_preview_rejects_broader_actions_before_transport(mock_unity, changes):
    request = dict(
        action="modify_contents",
        prefab_path="Assets/Panel.prefab",
        component_properties={"RectTransform": {"m_AnchoredPosition.x": 42}},
        preview_only=True,
        preview_scope="components",
    )
    request.update(changes)
    result = await manage_prefabs(SimpleNamespace(), **request)
    assert result["success"] is False
    assert "params" not in mock_unity


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "action", ["save_prefab_stage", "apply_preview", "preview_modify_contents"]
)
async def test_contents_preview_flag_cannot_accidentally_select_a_saving_action(mock_unity, action):
    result = await manage_prefabs(
        SimpleNamespace(),
        action=action,
        prefab_path="Assets/Panel.prefab",
        preview_only=True,
    )
    assert result["success"] is False
    assert "params" not in mock_unity


@pytest.mark.asyncio
async def test_override_listing_forwards_filters_and_paging(mock_unity):
    result = await manage_prefabs(
        SimpleNamespace(),
        action="list_overrides",
        target=-42,
        object_id=-7,
        property_filter="m_Size",
        offset=5,
        page_size=25,
    )
    assert result["success"] is True
    assert mock_unity["params"] == {
        "action": "list_overrides",
        "target": -42,
        "objectId": -7,
        "propertyFilter": "m_Size",
        "offset": 5,
        "pageSize": 25,
    }


@pytest.mark.asyncio
@pytest.mark.parametrize("action", ["revert_overrides", "apply_overrides"])
async def test_override_writes_forward_only_explicit_selection(mock_unity, action):
    result = await manage_prefabs(
        SimpleNamespace(),
        action=action,
        target="Parent/Child",
        prefab_path="Assets/Prefab.prefab",
        override_ids=["property:-42:m_IsTrigger"],
    )
    assert result["success"] is True
    assert mock_unity["params"]["overrideIds"] == ["property:-42:m_IsTrigger"]
    assert mock_unity["params"]["target"] == "Parent/Child"


@pytest.mark.asyncio
@pytest.mark.parametrize("action", ["apply_overrides", "revert_overrides"])
async def test_override_writes_forward_reviewed_property_fingerprints(mock_unity, action):
    expected = {"property:-42:m_Size": "a" * 32}
    result = await manage_prefabs(
        SimpleNamespace(),
        action=action,
        target=42,
        prefab_path="Assets/Source.prefab",
        override_ids=list(expected),
        expected_fingerprints=expected,
    )
    assert result["success"] is True
    assert mock_unity["params"]["expectedFingerprints"] == expected


@pytest.mark.asyncio
@pytest.mark.parametrize("expected", [{}, {"other": "a" * 32}, {"id": None}, {"id": ""}])
async def test_override_writes_require_one_fingerprint_per_selected_id(mock_unity, expected):
    result = await manage_prefabs(
        SimpleNamespace(),
        action="revert_overrides",
        target=42,
        override_ids=["id"],
        expected_fingerprints=expected,
    )
    assert result["success"] is False
    assert "params" not in mock_unity


@pytest.mark.asyncio
@pytest.mark.parametrize("values", [[], [""], ["id", "id"], ["id"] * 101, "id", [42]])
async def test_override_writes_reject_bad_selection_without_transport(mock_unity, values):
    result = await manage_prefabs(
        SimpleNamespace(), action="revert_overrides", target=42, override_ids=values
    )
    assert result["success"] is False
    assert "params" not in mock_unity


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "kwargs",
    [
        {"offset": -1},
        {"offset": True},
        {"page_size": 0},
        {"page_size": 501},
        {"page_size": 1.5},
        {"object_id": True},
        {"object_id": 2**31},
        {"property_filter": "x" * 513},
    ],
)
async def test_override_listing_rejects_invalid_bounds(mock_unity, kwargs):
    result = await manage_prefabs(SimpleNamespace(), action="list_overrides", target=42, **kwargs)
    assert result["success"] is False
    assert "params" not in mock_unity


@pytest.mark.asyncio
async def test_override_apply_requires_destination_and_writes_reject_filters(mock_unity):
    result = await manage_prefabs(
        SimpleNamespace(), action="apply_overrides", target=42, override_ids=["id"]
    )
    assert result["success"] is False
    result = await manage_prefabs(
        SimpleNamespace(),
        action="revert_overrides",
        target=42,
        override_ids=["id"],
        property_filter="m_Size",
    )
    assert result["success"] is False
    assert "params" not in mock_unity


# ── Fixture ──────────────────────────────────────────────────────────


@pytest.fixture
def mock_unity(monkeypatch):
    captured: dict[str, object] = {}

    async def fake_send(send_fn, unity_instance, tool_name, params):
        captured["unity_instance"] = unity_instance
        captured["tool_name"] = tool_name
        captured["params"] = params
        return {"success": True, "message": "ok"}

    monkeypatch.setattr(
        "services.tools.manage_prefabs.get_unity_instance_from_context",
        AsyncMock(return_value="unity-instance-1"),
    )
    monkeypatch.setattr(
        "services.tools.manage_prefabs.send_with_unity_instance",
        fake_send,
    )
    monkeypatch.setattr(
        "services.tools.manage_prefabs.preflight",
        AsyncMock(return_value=None),
    )
    return captured


# ── component_properties ─────────────────────────────────────────────


class TestManagePrefabsComponentProperties:
    """Tests for the component_properties parameter on manage_prefabs."""

    def test_component_properties_parameter_exists(self):
        """The manage_prefabs tool should have a component_properties parameter."""
        sig = inspect.signature(manage_prefabs)
        assert "component_properties" in sig.parameters

    def test_component_properties_parameter_is_optional(self):
        """component_properties should default to None."""
        sig = inspect.signature(manage_prefabs)
        param = sig.parameters["component_properties"]
        assert param.default is None

    def test_tool_description_mentions_component_properties(self):
        """The tool description should mention component_properties."""
        prefab_tool = next(
            (t for t in get_registered_tools() if t["name"] == "manage_prefabs"), None
        )
        assert prefab_tool is not None
        desc = prefab_tool.get("description") or prefab_tool.get("kwargs", {}).get(
            "description", ""
        )
        assert "component_properties" in desc

    def test_required_params_include_modify_contents(self):
        """modify_contents should be a valid action requiring prefab_path."""
        from services.tools.manage_prefabs import REQUIRED_PARAMS

        assert "modify_contents" in REQUIRED_PARAMS
        assert "prefab_path" in REQUIRED_PARAMS["modify_contents"]


# ── delete_child ─────────────────────────────────────────────────────


class TestManagePrefabsTargets:
    @pytest.mark.parametrize(
        "target",
        [-19340, "-19340", "McpProbeCube", "Parent/McpProbeCube", "/Parent/McpProbeCube", 0],
    )
    def test_create_target_forwards_id_name_and_path(self, mock_unity, target):
        result = asyncio.run(
            manage_prefabs(
                SimpleNamespace(),
                action="create_from_gameobject",
                target=target,
                prefab_path="Assets/Prefabs/ProbeCube.prefab",
            )
        )
        assert result["success"] is True
        assert mock_unity["params"]["target"] == target

    def test_create_response_keeps_saved_root_identity(self, monkeypatch, mock_unity):
        response = {
            "success": True,
            "data": {
                "instanceName": "McpProbeCube",
                "instanceId": -19340,
                "prefabPath": "Assets/Prefabs/ProbeCube.prefab",
                "rootObjectName": "ProbeCube",
                "rootObjectPath": "ProbeCube",
            },
        }

        async def fake_send(*_args):
            return response

        monkeypatch.setattr("services.tools.manage_prefabs.send_with_unity_instance", fake_send)
        result = asyncio.run(
            manage_prefabs(
                SimpleNamespace(),
                action="create_from_gameobject",
                target=-19340,
                prefab_path="Assets/Prefabs/ProbeCube.prefab",
            )
        )
        assert result is response
        assert result["data"]["rootObjectPath"] == "ProbeCube"


class TestManagePrefabsDeleteChild:
    """Tests for the delete_child parameter on manage_prefabs."""

    def test_delete_child_parameter_exists(self):
        """The manage_prefabs tool should have a delete_child parameter."""
        sig = inspect.signature(manage_prefabs)
        assert "delete_child" in sig.parameters

    def test_delete_child_parameter_is_optional(self):
        """delete_child should default to None."""
        sig = inspect.signature(manage_prefabs)
        param = sig.parameters["delete_child"]
        assert param.default is None

    def test_tool_description_mentions_delete_child(self):
        """The tool description should mention delete_child."""
        prefab_tool = next(
            (t for t in get_registered_tools() if t["name"] == "manage_prefabs"), None
        )
        assert prefab_tool is not None
        desc = prefab_tool.get("description") or prefab_tool.get("kwargs", {}).get(
            "description", ""
        )
        assert "delete_child" in desc

    def test_delete_child_string_forwards_to_unity(self, mock_unity):
        """A single string delete_child should be forwarded as-is."""
        result = asyncio.run(
            manage_prefabs(
                SimpleNamespace(),
                action="modify_contents",
                prefab_path="Assets/Prefabs/Test.prefab",
                delete_child="Child1",
            )
        )
        assert result["success"] is True
        assert mock_unity["tool_name"] == "manage_prefabs"
        assert mock_unity["params"]["deleteChild"] == "Child1"

    def test_delete_child_list_forwards_to_unity(self, mock_unity):
        """A list of delete_child paths should be forwarded as-is."""
        result = asyncio.run(
            manage_prefabs(
                SimpleNamespace(),
                action="modify_contents",
                prefab_path="Assets/Prefabs/Test.prefab",
                delete_child=["Child1", "Child2/Grandchild"],
            )
        )
        assert result["success"] is True
        assert mock_unity["params"]["deleteChild"] == ["Child1", "Child2/Grandchild"]

    def test_delete_child_none_omitted_from_params(self, mock_unity):
        """When delete_child is None, deleteChild should not appear in params."""
        asyncio.run(
            manage_prefabs(
                SimpleNamespace(),
                action="modify_contents",
                prefab_path="Assets/Prefabs/Test.prefab",
            )
        )
        assert "deleteChild" not in mock_unity["params"]


# ── Prefab Stage Actions ────────────────────────────────────────────


class TestManagePrefabsStageActions:
    """Tests for open/save/close prefab stage actions on manage_prefabs."""

    def test_description_mentions_open_prefab_stage(self):
        """The tool description should mention open_prefab_stage."""
        prefab_tool = next(
            (t for t in get_registered_tools() if t["name"] == "manage_prefabs"), None
        )
        assert prefab_tool is not None
        desc = prefab_tool.get("description") or prefab_tool.get("kwargs", {}).get(
            "description", ""
        )
        assert "open_prefab_stage" in desc

    def test_description_mentions_save_prefab_stage(self):
        """The tool description should mention save_prefab_stage."""
        prefab_tool = next(
            (t for t in get_registered_tools() if t["name"] == "manage_prefabs"), None
        )
        assert prefab_tool is not None
        desc = prefab_tool.get("description") or prefab_tool.get("kwargs", {}).get(
            "description", ""
        )
        assert "save_prefab_stage" in desc

    def test_open_prefab_stage_forwards_prefab_path(self, mock_unity):
        """open_prefab_stage should forward prefab_path as prefabPath."""
        result = asyncio.run(
            manage_prefabs(
                SimpleNamespace(),
                action="open_prefab_stage",
                prefab_path="Assets/Prefabs/Test.prefab",
            )
        )
        assert result["success"] is True
        assert mock_unity["params"]["action"] == "open_prefab_stage"
        assert mock_unity["params"]["prefabPath"] == "Assets/Prefabs/Test.prefab"
        assert mock_unity["tool_name"] == "manage_prefabs"

    def test_open_prefab_stage_requires_prefab_path(self, mock_unity):
        """open_prefab_stage should fail without prefab_path."""
        result = asyncio.run(
            manage_prefabs(
                SimpleNamespace(),
                action="open_prefab_stage",
            )
        )
        assert result["success"] is False
        assert "prefab_path" in result["message"]

    def test_save_prefab_stage_forwards_to_unity(self, mock_unity):
        """save_prefab_stage should forward to Unity."""
        result = asyncio.run(
            manage_prefabs(
                SimpleNamespace(),
                action="save_prefab_stage",
            )
        )
        assert result["success"] is True
        assert mock_unity["params"]["action"] == "save_prefab_stage"
        assert mock_unity["tool_name"] == "manage_prefabs"

    def test_close_prefab_stage_forwards_to_unity(self, mock_unity):
        """close_prefab_stage should forward to Unity."""
        result = asyncio.run(
            manage_prefabs(
                SimpleNamespace(),
                action="close_prefab_stage",
            )
        )
        assert result["success"] is True
        assert mock_unity["params"]["action"] == "close_prefab_stage"
        assert mock_unity["tool_name"] == "manage_prefabs"


@pytest.mark.asyncio
@pytest.mark.parametrize("target", ["", "  "])
async def test_explicit_blank_is_not_a_root_modification(mock_unity, target):
    result = await manage_prefabs(
        SimpleNamespace(),
        action="modify_contents",
        prefab_path="Assets/A.prefab",
        target=target,
        position=[1, 2, 3],
    )
    assert result["success"] is False
    assert "params" not in mock_unity

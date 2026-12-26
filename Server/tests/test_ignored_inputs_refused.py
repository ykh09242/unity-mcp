"""Inputs an Editor action would ignore are refused before dispatch, or forwarded where consumed."""

import importlib
from unittest.mock import AsyncMock

import pytest

components = importlib.import_module("services.tools.manage_components")
material = importlib.import_module("services.tools.manage_material")
scene = importlib.import_module("services.tools.manage_scene")
gameobject = importlib.import_module("services.tools.manage_gameobject")

MODULES = (components, material, scene, gameobject)


@pytest.fixture
def bridge(monkeypatch):
    send = AsyncMock(return_value={"success": True, "data": {"preview_id": "fixture"}})
    for tool in MODULES:
        monkeypatch.setattr(
            tool, "get_unity_instance_from_context", AsyncMock(return_value="fixture")
        )
        monkeypatch.setattr(tool, "preflight", AsyncMock(return_value=None), raising=False)
        monkeypatch.setattr(tool, "send_with_unity_instance", send)
    return send


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("call", "message"),
    [
        (
            lambda: components.manage_components(
                None,
                "set_property",
                target="Enemy",
                component_type="Rigidbody",
                properties={"mass": 2},
                value=None,
            ),
            "value requires",
        ),
        (
            lambda: components.manage_components(
                None, "add", target="Enemy", component_type="Rigidbody", property="mass", value=5
            ),
            "does not accept property/value",
        ),
        (
            lambda: components.manage_components(
                None, "add", target="Enemy", component_type="Rigidbody", value=5
            ),
            "does not accept property/value",
        ),
        (
            lambda: components.manage_components(
                None, "remove", target="Enemy", component_type="Rigidbody", properties={"mass": 1}
            ),
            "remove does not accept properties",
        ),
        (
            lambda: material.manage_material(
                None,
                "set_renderer_color",
                target="Cube",
                color=[1, 0, 0, 1],
                property="_EmissionColor",
            ),
            "does not accept property",
        ),
        (
            lambda: gameobject.manage_gameobject(
                None, "duplicate", target="Cube", rotation=[0, 90, 0], sibling_index=0
            ),
            "rotation, sibling_index",
        ),
        (
            lambda: gameobject.manage_gameobject(
                None, "duplicate", target="Cube", name="Copy", tag="Enemy", set_active=False
            ),
            "tag, set_active, name",
        ),
        (
            lambda: gameobject.manage_gameobject(None, "modify", target="Cube", offset=[1, 0, 0]),
            "does not apply offset",
        ),
        (
            lambda: components.manage_components(
                None, "add", target="Enemy", component_type="Rigidbody", component_index=0
            ),
            "add cannot select an existing component",
        ),
        (
            lambda: scene.manage_scene(None, "get_hierarchy", path="Assets/Other.unity"),
            "does not accept name/path/scene_name/scene_path",
        ),
        (
            lambda: scene.manage_scene(None, "get_hierarchy", scene_name="Other"),
            "does not accept name/path/scene_name/scene_path",
        ),
        (
            lambda: scene.manage_scene(None, "get_hierarchy", scene_path="Assets/Other.unity"),
            "does not accept name/path/scene_name/scene_path",
        ),
    ],
)
async def test_ignored_inputs_never_dispatch(bridge, call, message):
    result = await call()
    assert result["success"] is False
    assert message in result["message"]
    bridge.assert_not_awaited()


@pytest.mark.asyncio
async def test_add_with_properties_still_dispatches(bridge):
    result = await components.manage_components(
        None, "add", target="Enemy", component_type="Rigidbody", properties={"mass": 2}
    )
    assert result["success"] is True
    assert bridge.call_args.args[3]["properties"] == {"mass": 2}


@pytest.mark.asyncio
async def test_duplicate_supported_inputs_still_dispatch(bridge):
    await gameobject.manage_gameobject(
        None, "duplicate", target="Cube", new_name="Copy", position=[1, 2, 3], parent="Root"
    )
    params = bridge.call_args.args[3]
    assert params["new_name"] == "Copy"
    assert params["parent"] == "Root"
    assert "world_space" not in params


@pytest.mark.asyncio
async def test_modify_name_alias_forwards_new_name(bridge):
    await gameobject.manage_gameobject(None, "modify", name="Player", new_name="Hero")
    params = bridge.call_args.args[3]
    assert params["name"] == "Player"
    assert params["new_name"] == "Hero"
    assert "target" not in params


@pytest.mark.asyncio
async def test_duplicate_name_alias_without_target_still_dispatches(bridge):
    await gameobject.manage_gameobject(None, "duplicate", name="Cube", new_name="Copy")
    params = bridge.call_args.args[3]
    assert params["name"] == "Cube"
    assert params["new_name"] == "Copy"

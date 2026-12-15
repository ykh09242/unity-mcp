"""Texture, capture, asset search and force inputs the Editor would ignore are refused first."""

import importlib
from unittest.mock import AsyncMock

import pytest

texture = importlib.import_module("services.tools.manage_texture")
camera = importlib.import_module("services.tools.manage_camera")
asset = importlib.import_module("services.tools.manage_asset")
physics = importlib.import_module("services.tools.manage_physics")


@pytest.mark.asyncio
@pytest.mark.parametrize("preview", [True, False])
async def test_preview_requires_an_action_that_will_consume_it(monkeypatch, preview):
    from services.tools.manage_gameobject import manage_gameobject
    from services.tools.manage_ui import manage_ui
    from services.batch_member_checks import refused_member_input, direct_only_member

    for tool in (manage_gameobject, manage_ui):
        result = await tool(None, "delete", target="Body", preview=preview)
        assert (
            not result["success"]
            and "preview" in result["message"].lower()
            or (not result["success"] and "patch_source" in result["message"])
        )
    for name in ("manage_gameobject", "gameobject_edit", "manage_ui"):
        assert refused_member_input(name, {"action": "delete", "preview": preview})
        assert not refused_member_input(name, {"action": "delete", "target": "Body"})
        if name != "manage_ui":
            assert "target" in refused_member_input(name, {"action": "delete"})
    assert direct_only_member(
        "manage_camera", {"action": "screenshot", "captureSource": "scene_view"}
    )
    assert not direct_only_member("manage_camera", {"action": "screenshot"})


@pytest.mark.asyncio
@pytest.mark.parametrize("action", ["configure_joint", "remove_joint", "assign_physics_material"])
async def test_unsupported_dimension_refused_before_lookup(bridge, action):
    from services.batch_member_checks import refused_member_input

    for dimension in ("2d", "3d"):
        args = {"action": action, "dimension": dimension, "target": "Body", "component_index": 0}
        assert refused_member_input("manage_physics", args)
        result = await physics.manage_physics(None, **args)
        assert not result["success"] and "dimension" in result["message"]
    bridge.assert_not_awaited()


def test_rgb_integer_pixels_are_bytes_even_at_one():
    from cli.commands.texture import _normalize_pixels as cli_pixels

    pixels = [[255, 0, 0, 255], [0, 0, 0, 1], [1, 2, 1], [0.0, 1.0, 0.0, 1.0]]
    expected = [pixels[0], pixels[1], [1, 2, 1, 255], [0, 255, 0, 255]]
    assert texture._normalize_pixels(pixels, 2, 2) == (expected, None)
    assert cli_pixels(pixels, 2, 2, "region") == expected


@pytest.fixture
def bridge(monkeypatch):
    calls = AsyncMock(return_value={"success": True})
    for tool in (texture, camera, asset, physics):
        for name in ("get_unity_instance_from_context", "send_with_unity_instance", "preflight"):
            monkeypatch.setattr(tool, name, calls, raising=False)
    return calls


PNG = "Assets/T.png"


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("call", "message"),
    [
        (lambda: texture.manage_texture(None, "create", PNG, noise_scale=0.2), "noise_scale"),
        (lambda: texture.manage_texture(None, "create", PNG, palette=[[0, 0, 0, 255]]), "palette"),
        (
            lambda: texture.manage_texture(
                None, "create", PNG, pattern="dots", fill_color=[1, 1, 1, 1]
            ),
            "omit fill_color",
        ),
        (
            lambda: texture.manage_texture(None, "delete", PNG, width=8),
            "delete does not apply width",
        ),
        (
            lambda: texture.manage_texture(None, "modify", PNG, fill_color=[0, 0, 0, 255]),
            "fill_color",
        ),
        (
            lambda: texture.manage_texture(
                None, "apply_gradient", PNG, gradient_type="radial", gradient_angle=45
            ),
            "gradient_angle",
        ),
        (
            lambda: texture.manage_texture(
                None, "apply_noise", PNG, import_settings={"srgb": False}
            ),
            "import_settings",
        ),
        (
            lambda: texture.manage_texture(
                None, "set_import_settings", PNG, octaves=2, as_sprite=True
            ),
            "octaves",
        ),
        (
            lambda: camera.manage_camera(None, "screenshot_multiview", include_image=False),
            "include_image",
        ),
        (lambda: camera.manage_camera(None, "screenshot_multiview", batch="orbit"), "batch"),
        (lambda: camera.manage_camera(None, "screenshot_multiview", camera="Main"), "camera"),
        (
            lambda: camera.manage_camera(None, "screenshot_multiview", capture_source="scene_view"),
            "capture_source",
        ),
        (lambda: camera.manage_camera(None, "screenshot", orbit_angles=4), "orbit_angles"),
        (lambda: camera.manage_camera(None, "screenshot", target="Main"), "target"),
        (
            lambda: asset.manage_asset(
                None, "search", path="Assets", asset_type="Material", filter_type="Prefab"
            ),
            "asset_type",
        ),
        (
            lambda: physics.manage_physics(
                None, "apply_force", target="Body", force=[0, 1, 0], explosion_radius=2
            ),
            "explosion_radius",
        ),
        (
            lambda: physics.manage_physics(
                None, "apply_force", target="Body", torque=[0, 1, 0], position=[0, 0, 0]
            ),
            "position",
        ),
        (
            lambda: physics.manage_physics(
                None, "apply_force", target="Body", force_type="explosion", force=[0, 1, 0]
            ),
            "force",
        ),
        (
            lambda: physics.manage_physics(
                None, "apply_force", target="Body", force=[0, 1, 0], component_index=1
            ),
            "component_index",
        ),
    ],
)
async def test_ignored_inputs_never_dispatch(bridge, call, message):
    result = await call()
    assert result["success"] is False
    assert message in result["message"]
    bridge.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "call",
    [
        lambda: camera.manage_camera(
            None, "screenshot_multiview", include_image=True, batch="surround", max_resolution=256
        ),
        lambda: camera.manage_camera(None, "screenshot", batch="orbit", orbit_angles=4),
        lambda: physics.manage_physics(
            None, "apply_force", target="Body", force=[0, 1, 0], position=[0, 0, 0]
        ),
        lambda: physics.manage_physics(
            None,
            "apply_force",
            target="Body",
            force_type="explosion",
            explosion_force=5,
            explosion_position=[0, 0, 0],
            explosion_radius=2,
            force_mode="Impulse",
        ),
    ],
)
async def test_consumed_inputs_still_dispatch(bridge, call):
    await call()
    bridge.assert_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("pixels", [[[0, 0, 0, 255]], "AAAA/w=="])
async def test_modify_region_sends_pixels_only_inside_the_region(monkeypatch, pixels):
    send = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(
        texture, "get_unity_instance_from_context", AsyncMock(return_value="editor")
    )
    monkeypatch.setattr(texture, "send_with_unity_instance", send)
    result = await texture.manage_texture(
        None, "modify", PNG, set_pixels={"x": 0, "y": 0, "width": 1, "height": 1, "pixels": pixels}
    )
    assert result["success"] is True
    params = next(arg for arg in send.await_args.args if isinstance(arg, dict))
    assert params["setPixels"]["pixels"] == (
        "base64:" + pixels if isinstance(pixels, str) else pixels
    )
    assert "pixels" not in params

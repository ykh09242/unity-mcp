"""Adapters that rebuild a nested entry refuse the keys they would otherwise drop.

The Editor never receives a key that an adapter removes, so it cannot report it.
Each adapter therefore names the key and the names it forwards, and sends nothing.
"""

import importlib
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from services.batch_member_checks import prepare_raw_command


@pytest.fixture
def batch(monkeypatch):
    module = importlib.import_module("services.tools.batch_execute")
    module.invalidate_cached_max_commands()
    monkeypatch.setattr(module.config, "transport_mode", "http")
    monkeypatch.setattr(module.config, "http_remote_hosted", False)
    monkeypatch.setattr(
        module, "get_unity_instance_from_context", AsyncMock(return_value="Editor@hash")
    )
    sends = []

    async def send(_send_fn, instance, command, params, **_):
        sends.append((command, params))
        if command == "get_editor_state":
            return {"success": True, "data": {"settings": {"batch_execute_max_commands": 100}}}
        return {"success": True, "data": {"results": []}}

    monkeypatch.setattr(module, "send_with_unity_instance", send)
    context = SimpleNamespace(get_state=AsyncMock(return_value=None))
    yield module, context, sends
    module.invalidate_cached_max_commands()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("entry", "key"),
    [
        # A misspelled 'params' used to run the refresh with scope 'all'.
        ({"tool": "refresh_unity", "param": {"scope": "scripts"}}, "param"),
        # The server's own next_call suggestions use 'arguments'.
        ({"tool": "read_console", "arguments": {"count": 5}}, "arguments"),
        ({"tool": "read_console", "params": {}, "id": 7}, "id"),
    ],
)
async def test_batch_entry_with_an_unread_key_is_refused_before_any_request(batch, entry, key):
    module, context, sends = batch
    with pytest.raises(ValueError) as refusal:
        await module.batch_execute(context, [{"tool": "read_console"}, entry])
    message = str(refusal.value)
    assert f"'{key}'" in message and "index 1" in message
    assert "'tool'" in message and "'params'" in message
    assert sends == []


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "entry",
    [
        {"tool": "refresh_unity", "params": {"scope": "scripts"}},
        {"tool": "read_console"},
        {"tool": "read_console", "params": None},
    ],
)
async def test_batch_entry_with_supported_keys_is_sent_as_before(batch, entry):
    module, context, sends = batch
    await module.batch_execute(context, [entry])
    command, payload = sends[-1]
    assert command == "batch_execute"
    assert payload["commands"] == [{"tool": entry["tool"], "params": entry.get("params") or {}}]


@pytest.mark.parametrize("envelope", ["batch_execute", "batch_validate", "batch_apply_preview"])
def test_raw_batch_entry_gets_the_same_refusal(envelope):
    with pytest.raises(ValueError, match="'param'.*'tool'.*'params'"):
        prepare_raw_command(
            envelope,
            {"commands": [{"tool": "refresh_unity", "param": {"scope": "scripts"}}]},
        )
    valid = {"commands": [{"tool": "refresh_unity", "params": {"scope": "scripts"}}]}
    assert prepare_raw_command(envelope, valid) == valid
    # The routing refusal keeps its own message.
    with pytest.raises(ValueError, match="outer batch"):
        prepare_raw_command(
            envelope, {"commands": [{"tool": "read_console", "unity_instance": "A"}]}
        )


@pytest.fixture
def gameobject(monkeypatch):
    module = importlib.import_module("services.tools.manage_gameobject")
    captured = {}

    async def send(_send_fn, _instance, _command, params):
        captured["params"] = params
        return {"success": True, "message": "ok", "data": {}}

    monkeypatch.setattr(
        module, "get_unity_instance_from_context", AsyncMock(return_value="Editor@hash")
    )
    monkeypatch.setattr(module, "send_with_unity_instance", send)
    monkeypatch.setattr(module, "preflight", AsyncMock(return_value=None))
    return module, captured


@pytest.mark.asyncio
@pytest.mark.parametrize("action", ["create", "modify"])
@pytest.mark.parametrize(
    "components",
    [
        [{"typeName": "Rigidbody", "mass": 5}],
        ["BoxCollider", {"type_name": "Rigidbody", "Properties": {"mass": 5}}],
        '[{"typeName": "Rigidbody", "mass": 5}]',
    ],
)
async def test_component_entry_with_an_unread_key_is_refused(gameobject, action, components):
    module, captured = gameobject
    target = {"name": "Probe"} if action == "create" else {"target": "Probe"}
    result = await module.manage_gameobject(
        SimpleNamespace(), action=action, components_to_add=components, **target
    )
    assert result["success"] is False
    key = "Properties" if isinstance(components, list) and len(components) == 2 else "mass"
    assert f"'{key}'" in result["message"]
    for supported in ("typeName", "type_name", "properties"):
        assert f"'{supported}'" in result["message"]
    assert "params" not in captured


@pytest.mark.asyncio
async def test_component_entry_with_supported_keys_is_sent_as_before(gameobject):
    module, captured = gameobject
    result = await module.manage_gameobject(
        SimpleNamespace(),
        action="create",
        name="Probe",
        components_to_add=[
            "BoxCollider",
            {"typeName": "Rigidbody", "properties": {"mass": 5}},
            {"type_name": "Light"},
        ],
    )
    assert result["success"] is True
    assert captured["params"]["componentsToAdd"] == [
        "BoxCollider",
        {"typeName": "Rigidbody", "properties": {"mass": 5}},
        {"typeName": "Light"},
    ]


@pytest.fixture
def texture(monkeypatch):
    module = importlib.import_module("services.tools.manage_texture")
    captured = {}

    async def send(_send_fn, _instance, _command, params, **_):
        captured["params"] = params
        return {"success": True, "message": "ok", "data": {}}

    monkeypatch.setattr(
        module, "get_unity_instance_from_context", AsyncMock(return_value="Editor@hash")
    )
    monkeypatch.setattr(module, "send_with_unity_instance", send)
    monkeypatch.setattr(module, "preflight", AsyncMock(return_value=None))
    return module, captured


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("settings", "key"),
    [
        ({"ppu": 16}, "ppu"),
        ({"pixels_per_unit": 16, "spritePivot": [0, 0]}, "spritePivot"),
        ('{"pivot": [0.5, 0.5], "border": [1, 1, 1, 1]}', "border"),
    ],
)
async def test_sprite_setting_with_an_unread_key_is_refused(texture, settings, key):
    module, captured = texture
    result = await module.manage_texture(
        SimpleNamespace(),
        action="set_import_settings",
        path="Assets/Icon.png",
        as_sprite=settings,
    )
    assert result["success"] is False
    assert f"'{key}'" in result["message"]
    for supported in ("pivot", "pixels_per_unit", "pixelsPerUnit", "spritePixelsPerUnit"):
        assert f"'{supported}'" in result["message"]
    assert "params" not in captured


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("settings", "sent"),
    [
        ({"pixels_per_unit": 16, "pivot": [0, 1]}, {"pixelsPerUnit": 16.0, "pivot": [0.0, 1.0]}),
        ({"pixelsPerUnit": 32}, {"pixelsPerUnit": 32.0}),
        ({"spritePixelsPerUnit": 8}, {"pixelsPerUnit": 8.0}),
        (True, {"pivot": [0.5, 0.5], "pixelsPerUnit": 100}),
        ({}, {}),
    ],
)
async def test_sprite_setting_with_supported_keys_is_sent_as_before(texture, settings, sent):
    module, captured = texture
    result = await module.manage_texture(
        SimpleNamespace(),
        action="set_import_settings",
        path="Assets/Icon.png",
        as_sprite=settings,
    )
    assert result["success"] is True
    assert captured["params"]["spriteSettings"] == sent

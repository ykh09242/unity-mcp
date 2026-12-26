"""Adapters that rebuild a nested entry refuse the keys they would otherwise drop.

The Editor never receives a key that an adapter removes, so it cannot report it.
Each adapter therefore names the key and the names it forwards, and sends nothing.
"""

import importlib
from pathlib import Path
import re
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from services.batch_member_checks import PREFAB_CHILD_KEYS, prepare_raw_command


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


BAD_ADDITIONS = [
    {"typeName": "Rigidbody", "type_name": "BoxCollider"},
    {"type_name": "BoxCollider", "typeName": "Rigidbody"},
    {"type_name": "Light", "typeName": ""},
    {"typeName": "Light", "type_name": None},
    {"type_name": " "},
    {"typeName": "Light", "mass": 1},
    {"typeName": "Light", "properties": []},
    "  ",
]


@pytest.mark.asyncio
@pytest.mark.parametrize("entry", BAD_ADDITIONS)
async def test_malformed_addition_refused_before_any_member_or_preflight(batch, gameobject, entry):
    module, captured = gameobject
    additions = ["SphereCollider", entry]
    for action, target in (("create", {"name": "Probe"}), ("modify", {"target": "Probe"})):
        result = await module.manage_gameobject(
            SimpleNamespace(), action=action, components_to_add=additions, **target
        )
        assert result["success"] is False and not captured
    module.preflight.assert_not_awaited()
    runner, context, sends = batch
    for name, params in (
        ("gameobject_create", {"name": "Probe", "components_to_add": additions}),
        ("gameobject_edit", {"action": "modify", "target": 5, "componentsToAdd": additions}),
        ("manage_gameobject", {"action": "create", "name": "P", "componentsToAdd": additions}),
        ("manage_prefabs", {"action": "modify_contents", "componentsToAdd": additions}),
        (
            "prefab_contents",
            {
                "action": "modify_contents",
                "create_child": [
                    {"name": "First"},
                    {"name": "Second", "components_to_add": additions},
                ],
            },
        ),
    ):
        commands = [{"tool": "read_console"}, {"tool": name, "params": params}]
        with pytest.raises(ValueError, match="components_to_add"):
            prepare_raw_command(name, params)
        for envelope in ("batch_execute", "batch_validate", "batch_apply_preview"):
            with pytest.raises(ValueError, match="components_to_add"):
                prepare_raw_command(envelope, {"commands": commands})
        with pytest.raises(ValueError, match="index 1.*components_to_add"):
            await runner.batch_execute(context, commands)
        assert sends == []


@pytest.mark.asyncio
async def test_prefab_child_unknown_field_recognized_on_every_route(batch):
    runner, context, sends = batch
    child = {"name": "Second", "components_to_ad": ["Light"]}
    params = {"action": "modify_contents", "createChild": [{"name": "First"}, child]}
    member = {"tool": "prefab_contents", "params": params}
    commands = [{"tool": "read_console", "params": {}}, member]
    with pytest.raises(ValueError, match="components_to_ad'.*'components_to_add'"):
        await runner.batch_execute(context, commands)
    with pytest.raises(ValueError, match="components_to_ad'.*'components_to_add'"):
        prepare_raw_command("manage_prefabs", params)
    assert not sends
    child["components_to_add"] = child.pop("components_to_ad")
    await runner.batch_execute(context, commands)
    assert sends[-1][1]["commands"] == commands


def test_component_descriptor_and_prefab_child_readers_match_admission():
    tools = Path(__file__).resolve().parents[2] / "MCPForUnity" / "Editor" / "Tools"
    prefab = (tools / "Prefabs" / "ManagePrefabs.cs").read_text(encoding="utf-8")
    fields = prefab.split("string[] ChildFields =", 1)[1].split("};", 1)[0]
    assert set(re.findall(r'"(\w+)"', fields)) == set(PREFAB_CHILD_KEYS)
    assert set(re.findall(r'childParams\["(\w+)"\]', prefab)) == set(PREFAB_CHILD_KEYS)
    # A new direct type-name reader could silently bypass alias admission.
    readers = {
        path.name
        for area in ("GameObjects", "Prefabs")
        for path in (tools / area).rglob("*.cs")
        if re.search(
            r'(?:\[|Value<string>\()"type(?:Name|_name)"', path.read_text(encoding="utf-8")
        )
    }
    assert readers == {"ManageGameObjectCommon.cs"}


@pytest.mark.asyncio
async def test_equal_aliases_normalize_only_entry_keys_and_preserve_preview_inputs(
    batch, gameobject
):
    module, captured = gameobject
    props = {"type_name": "a", "typeName": "b", "mass": 5}
    entry = {"typeName": "Rigidbody", "type_name": "Rigidbody", "properties": props}
    await module.manage_gameobject(
        SimpleNamespace(), action="create", name="Probe", components_to_add=[entry]
    )
    assert captured["params"]["componentsToAdd"] == [{"typeName": "Rigidbody", "properties": props}]
    runner, context, sends = batch
    params = {"action": "modify", "target": 5, "components_to_add": [entry]}
    commands = [{"tool": "gameobject_edit", "params": params}]
    await runner.batch_execute(context, commands)
    assert sends[-1][1]["commands"] == commands
    assert prepare_raw_command("batch_validate", {"commands": commands})["commands"] == commands
    assert entry["type_name"] == "Rigidbody"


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

"""Adapters that rebuild a nested entry refuse the keys they would otherwise drop.

The Editor never receives a key that an adapter removes, so it cannot report it.
Each adapter therefore names the key and the names it forwards, and sends nothing.
"""

import importlib
import json
from pathlib import Path
import re
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from services.batch_member_checks import PREFAB_CHILD_KEYS, prepare_raw_command
from tests.batch_fixtures import successful_batch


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
        return successful_batch(params["commands"])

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
    "source",
    [
        '[{"typeName":"Light","typeName":"Camera"}]',
        '{"type_name":"Camera","type_name":"Light"}',
    ],
)
async def test_json_string_component_rejects_duplicate_names(gameobject, source):
    module, captured = gameobject
    result = await module.manage_gameobject(
        SimpleNamespace(), action="create", name="Probe", components_to_add=source
    )
    assert not result["success"] and "duplicate" in result["message"].lower()
    assert not captured


@pytest.mark.asyncio
async def test_json_string_component_properties_reject_repeated_keys_and_keep_distinct_names(
    gameobject,
):
    module, captured = gameobject
    request = {"action": "modify", "target": "Lamp"}
    result = await module.manage_gameobject(
        None, **request, component_properties='{"Light":{"enabled":true,"enabled":1}}'
    )
    assert not result["success"] and not captured
    await module.manage_gameobject(
        None, **request, component_properties='{"Light":{"typeName":true,"type_name":1}}'
    )
    props = captured["params"]["componentProperties"]["Light"]
    assert props["typeName"] is True and type(props["type_name"]) is int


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


@pytest.mark.parametrize("left,right", [(True, 1), (False, 0), (1, 1.0)])
@pytest.mark.parametrize("reverse", [True, False])
def test_raw_component_and_child_aliases_compare_nested_json_types(left, right, reverse):
    def additions(value):
        return [{"typeName": "Light", "properties": {"nested": [value]}}]

    def children(value):
        return [{"name": "Lamp", "componentsToAdd": additions(value)}]

    for tool, canonical, alias, make in (
        ("gameobject_create", "componentsToAdd", "components_to_add", additions),
        ("manage_gameobject", "componentsToAdd", "components_to_add", additions),
        ("manage_prefabs", "componentsToAdd", "components_to_add", additions),
        ("prefab_contents", "createChild", "create_child", children),
    ):
        first, second = (alias, canonical) if reverse else (canonical, alias)
        conflict = {"name": "Lamp", first: make(left), second: make(right)}
        with pytest.raises(ValueError, match="Conflicting aliases"):
            prepare_raw_command(tool, conflict)
        with pytest.raises(ValueError, match="Conflicting aliases"):
            prepare_raw_command("batch_execute", {"commands": [{"tool": tool, "params": conflict}]})
        same = {**conflict, second: make(left)}
        assert prepare_raw_command(tool, same) == same


@pytest.mark.parametrize(
    "canonical,alias,left,right",
    [
        ("sourcePrefabPath", "source_prefab_path", "Assets/A.prefab", "Assets/B.prefab"),
        ("primitiveType", "primitive_type", "Cube", "Sphere"),
        ("setActive", "set_active", True, 1),
    ],
)
def test_prefab_child_aliases_check_original_values(canonical, alias, left, right):
    for first, second in ((canonical, alias), (alias, canonical)):
        child = {"name": "Lamp", first: left, second: right}
        params = {"action": "modify_contents", "create_child": child}
        with pytest.raises(ValueError, match="Conflicting aliases"):
            prepare_raw_command("prefab_contents", params)
        child[second] = left
        assert prepare_raw_command("prefab_contents", params) == params


@pytest.mark.parametrize("reverse", [True, False])
@pytest.mark.asyncio
async def test_prefab_child_retains_property_types_before_discarding_an_alias(
    monkeypatch, batch, reverse
):
    module = importlib.import_module("services.tools.manage_prefabs")
    send = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(module, "send_with_unity_instance", send)
    monkeypatch.setattr(module, "get_unity_instance_from_context", AsyncMock(return_value="Editor"))
    monkeypatch.setattr(module, "preflight", AsyncMock(return_value=None))
    left, right = (1, True) if reverse else (True, 1)
    child = {
        "name": "Lamp",
        "componentsToAdd": [{"typeName": "Light", "properties": {"enabled": left}}],
        "components_to_add": [{"properties": {"enabled": right}, "typeName": "Light"}],
    }
    params = {"action": "modify_contents", "prefab_path": "Assets/A.prefab", "create_child": child}
    result = await module.manage_prefabs(None, **params)
    assert not result["success"] and "Conflicting aliases" in result["message"]
    module.preflight.assert_not_awaited()
    send.assert_not_awaited()
    runner, context, sends = batch
    with pytest.raises(ValueError, match="Conflicting aliases"):
        await runner.batch_execute(context, [{"tool": "prefab_contents", "params": params}])
    assert not sends
    child["components_to_add"][0]["properties"]["enabled"] = left
    assert (await module.manage_prefabs(None, **params))["success"]
    sent = send.await_args.args[3]["createChild"]
    assert "components_to_add" not in sent
    assert type(sent["componentsToAdd"][0]["properties"]["enabled"]) is type(left)


@pytest.mark.parametrize(
    "tool",
    [
        "gameobject_create",
        "gameobject_edit",
        "manage_gameobject",
        "manage_prefabs",
        "prefab_contents",
    ],
)
def test_descriptor_duplicate_keys_are_checked_before_raw_decoders_erase_them(tool):
    from cli.utils.parsers import CLIInputError, native_json_params, parse_batch_commands
    from transport.rest_command_input import InputFailure, _decode_envelope

    source = '{"componentsToAdd":[{"typeName":"Light","typeName":"Camera"}]}'
    if "prefab" in tool:
        source = '{"createChild":' + source + "}"
    members = '[{"tool":"' + tool + '","params":' + source + "}]"
    with pytest.raises(CLIInputError):
        parse_batch_commands(members)
    for name, body in (
        (tool, source),
        *(
            (batch, '{"commands":' + members + "}")
            for batch in ("batch_execute", "batch_validate", "batch_apply_preview")
        ),
    ):
        with pytest.raises(CLIInputError):
            native_json_params(name, body)
        envelope = '{"type":"' + name + '","params":' + body + "}"
        assert _decode_envelope(envelope, False) is InputFailure.INVALID
        valid = envelope.replace(
            '"typeName":"Camera"', '"properties":{"typeName":true,"type_name":1}'
        )
        assert _decode_envelope(valid, False) == json.loads(valid)
        assert (
            native_json_params(name, json.dumps(json.loads(valid)["params"]))
            == json.loads(valid)["params"]
        )


@pytest.mark.parametrize("tool", ["asset_edit", "manage_asset"])
@pytest.mark.parametrize(
    "key",
    [
        "filterDateAfter",
        "filter_date_after",
        "filterType",
        "filter_type",
        "searchPattern",
        "search_pattern",
        "assetType",
        "asset_type",
        "path",
    ],
)
@pytest.mark.parametrize("reverse", [False, True])
def test_destructive_duplicate_keys_are_rejected_before_cli_or_rest_dispatch(tool, key, reverse):
    from cli.utils.parsers import CLIInputError, native_json_params, parse_batch_commands
    from transport.rest_command_input import InputFailure, _decode_envelope

    first = '"Assets/Other.asset"' if key == "path" else '"2099-01-01"'
    second = '"Assets/Subject.asset"' if key == "path" else "null"
    if reverse:
        first, second = second, first
    prefix = '{"action":"delete",' + ("" if key == "path" else '"path":"Assets/Subject.asset",')
    raw = prefix + f'"{key}":{first},"{key}":{second}' + "}"
    members = '[{"tool":"read_console"},{"params":' + raw + ',"tool":"' + tool + '"}]'
    with pytest.raises(CLIInputError):
        parse_batch_commands(members)
    for name in (tool, "batch_execute", "batch_validate", "batch_apply_preview"):
        body = raw if name == tool else '{"commands":' + members + "}"
        envelope = '{"type":"' + name + '","params":' + body + "}"
        with pytest.raises(CLIInputError):
            native_json_params(name, body)
        for guarded in (False, True):
            assert _decode_envelope(envelope, guarded) is InputFailure.INVALID
        valid = body.replace(raw, '{"action":"delete","path":"Assets/Subject.asset"}')
        assert native_json_params(name, valid) == json.loads(valid)
        assert _decode_envelope(envelope.replace(body, valid), False) == {
            "type": name,
            "params": json.loads(valid),
        }


def test_native_and_python_duplicate_admission_cover_the_same_commands():
    from services.animator_actions import GUARDED_COMMANDS

    transport = Path(__file__).resolve().parents[2] / "MCPForUnity/Editor/Services/Transport"
    source = (transport / "TransportJson.cs").read_text(encoding="utf-8")
    guarded = source.split("GuardedCommands =", 1)[1].split("};", 1)[0]
    assert set(re.findall(r'"(\w+)"', guarded)) == GUARDED_COMMANDS


def test_ignored_input_and_destructive_routes_do_not_lose_duplicate_evidence():
    from services.animator_actions import GUARDED_COMMANDS
    from services.registry.capability_catalog import CAPABILITIES

    tools = Path(__file__).resolve().parents[2] / "MCPForUnity/Editor/Tools"
    helper_owners = {
        "LightBakingOps.cs": "manage_graphics",
        "VolumeOps.cs": "manage_graphics",
        "PhysicsForceOps.cs": "manage_physics",
        "PhysicsMaterialOps.cs": "manage_physics",
        "PhysicsQueryOps.cs": "manage_physics",
        "SceneStructurePlans.cs": "manage_scene_edits",
    }
    for path in tools.rglob("*.cs"):
        source = path.read_text(encoding="utf-8")
        if not re.search(
            r'\.RefuseIgnored\(|case "delete":|action == "delete"|"delete" =>', source
        ):
            continue
        if path.name == "AssetReferenceDiagnostics.cs":
            continue  # Maps an action to preview_delete, with no write.
        owners = set(re.findall(r'\[McpForUnityTool\(\s*"(\w+)"', source))
        if not owners and path.name in helper_owners:
            owners.add(helper_owners[path.name])
        assert owners and owners <= GUARDED_COMMANDS, path
    for capability in CAPABILITIES:
        if any(
            not action.startswith("preview_")
            and {"delete", "remove", "clear", "detach", "revert"}.intersection(action.split("_"))
            for action in capability.native_actions
        ):
            assert {capability.name, capability.source} <= GUARDED_COMMANDS


def test_duplicate_guard_is_scoped_to_owned_tools_in_mixed_batches():
    from cli.utils.parsers import native_json_params
    from transport.rest_command_input import _decode_envelope

    members = (
        '{"commands":[{"tool":"custom_owned","params":{"path":1,"path":2}},'
        '{"tool":"asset_edit","params":{"action":"delete","path":"Assets/Subject.asset"}}]}'
    )
    assert native_json_params("batch_execute", members) == json.loads(members)
    envelope = '{"type":"batch_execute","params":' + members + "}"
    assert _decode_envelope(envelope, False) == json.loads(envelope)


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

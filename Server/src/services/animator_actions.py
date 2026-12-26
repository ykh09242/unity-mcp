"""Wire actions that older Animator handlers reject instead of ignoring a guard flag."""

import json
from collections.abc import Mapping
from typing import Final

from pydantic import JsonValue


RUNTIME_ANIMATOR_ACTIONS: Final = {
    "animator_set_parameter": "animator_set_parameter_runtime",
    "animator_set_enabled": "animator_set_enabled_runtime",
}


def conflicting_clip_file_ids(*sources: Mapping[str, JsonValue]) -> bool:
    """Compare clip selectors before aliases or request layers are merged."""
    ids = [
        value
        for source in sources
        for key, value in source.items()
        if key in {"clip_file_id", "clipFileId"}
    ]
    return len(ids) > 1 and any(str(value) != str(ids[0]) for value in ids[1:])


def unique_input_fields(pairs):
    value = dict(pairs)
    if len(value) != len(pairs):
        raise ValueError("Duplicate JSON input field.")
    return value


GUARDED_COMMANDS = {
    "apply_physics_force",
    "apply_text_edits",
    "asset_edit",
    "asset_labels",
    "capture_camera",
    "execute_code",
    "gameobject_create",
    "gameobject_duplicate",
    "gameobject_edit",
    "manage_animation",
    "manage_asset",
    "manage_audio",
    "manage_build",
    "manage_camera",
    "manage_cameras",
    "manage_cinemachine",
    "manage_components",
    "manage_components_selected",
    "manage_editor",
    "manage_gameobject",
    "manage_graphics",
    "manage_input_actions",
    "manage_light_baking",
    "manage_material",
    "manage_navigation",
    "manage_packages",
    "manage_physics",
    "manage_physics_joints",
    "manage_physics_materials",
    "manage_play_scenario",
    "manage_prefabs",
    "manage_probuilder",
    "manage_render_volumes",
    "manage_renderer_features",
    "manage_scene",
    "manage_scene_edits",
    "manage_script",
    "manage_shader",
    "manage_simulation_profiles",
    "manage_sprite",
    "manage_sprite_atlas",
    "manage_texture",
    "manage_timeline",
    "manage_ui",
    "manage_vfx",
    "prefab_contents",
    "prefab_create",
    "prefab_overrides",
    "query_physics",
    "read_console",
    "run_tests",
    "scene_inspect",
    "scene_lifecycle",
    "script_apply_edits",
    "ui_document",
    "ui_source",
}


def unique_animation_fields(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate animation property")
        result[key] = value
    return result


def _equal_animation_value(key, left, right):
    if (
        key in {"clipFileId", "fileId", "layerIndex"}
        and type(left) in (int, str)
        and type(right) in (int, str)
    ):
        return str(left) == str(right)
    if key == "action" and isinstance(left, str) and isinstance(right, str):
        return left.lower() == right.lower()
    return json.dumps(left, sort_keys=True) == json.dumps(right, sort_keys=True)


# ManageAnimation.ParamAliases permits case-insensitive spellings at the request
# and properties boundaries. Nested authored objects use ordinary snake-to-camel conversion.
_NATIVE_PARAMETER_ALIASES: Final = frozenset(
    {
        "clip_path",
        "controller_path",
        "state_name",
        "from_state",
        "to_state",
        "parameter_name",
        "parameter_type",
        "property_path",
        "default_value",
        "has_exit_time",
        "exit_time",
        "layer_index",
        "is_default",
        "relative_path",
        "function_name",
        "string_parameter",
        "float_parameter",
        "int_parameter",
        "event_index",
        "layer_name",
        "blending_mode",
        "blend_parameter",
        "blend_parameter_x",
        "blend_parameter_y",
        "blend_type",
    }
)


def animation_property_key(name: str, *, allow_aliases: bool = True) -> str:
    lowered = name.lower()
    if lowered == "action":
        return "action"
    if allow_aliases and lowered in _NATIVE_PARAMETER_ALIASES:
        name = lowered
    first, *rest = name.split("_")
    return first + "".join(part[:1].upper() + part[1:] for part in rest)


def _normalized(value, *, allow_aliases=True):
    if isinstance(value, list):
        return [_normalized(child, allow_aliases=False) for child in value]
    if not isinstance(value, dict):
        return value
    result = {}
    for name, val in value.items():
        key = animation_property_key(name, allow_aliases=allow_aliases)
        child = _normalized(val, allow_aliases=False)
        if key in result and not _equal_animation_value(key, result[key], child):
            raise ValueError(f"Conflicting aliases for {name}.")
        result[key] = child
    return result


def _check_animation_overlap(key, left, right):
    if key.endswith(("Id", "Revision")) or key in {
        "guid",
        "clipPath",
        "controllerPath",
        "action",
        "target",
        "searchMethod",
        "layerIndex",
        "layerName",
    }:
        if not _equal_animation_value(key, left, right):
            raise ValueError(f"Conflicting aliases for {key}.")
    elif isinstance(left, dict) and isinstance(right, dict):
        for name in left.keys() & right.keys():
            _check_animation_overlap(name, left[name], right[name])
    elif isinstance(left, list) and isinstance(right, list):
        for a, b in zip(left, right):
            _check_animation_overlap(key, a, b)


def validate_animation_layers(*layers):
    previous = []
    for layer in layers:
        normalized = _normalized(layer)
        for other in previous:
            _check_animation_overlap("", other, normalized)
        previous.append(normalized)


def animator_runtime_opt_in(params: Mapping[str, JsonValue]) -> bool:
    """Read explicit client controls before the native handler flattens its properties."""
    if any(key != "action" and key.replace("_", "").upper() == "ACTION" for key in params):
        raise ValueError("Conflicting Animator action spelling")
    flags = [key for key in params if key.replace("_", "").lower() == "runtimeonly"]
    if not flags:
        return False
    if len(flags) != 1 or flags[0] not in {"runtime_only", "runtimeOnly"}:
        raise ValueError("Ambiguous Animator runtime flag")
    value = params[flags[0]]
    if type(value) is not bool or (value and not isinstance(params.get("action"), str)):
        raise ValueError("The Animator runtime flag requires a Boolean and an explicit action")
    return value


def guarded_animator_parameters(params: dict[str, JsonValue]) -> dict[str, JsonValue]:
    """Route only explicit top-level Boolean opt-ins to the guarded native handlers."""
    containers = [value for key, value in params.items() if key.lower() == "properties"]
    if len(containers) > 1:
        raise ValueError("Conflicting animation properties containers.")
    top = {key: value for key, value in params.items() if key.lower() != "properties"}
    props = containers[0] if containers else None
    if isinstance(props, str):
        props = json.loads(props, object_pairs_hook=unique_animation_fields)
    validate_animation_layers(top, props if isinstance(props, dict) else {})
    if animator_runtime_opt_in(params):
        action = params["action"]
        if isinstance(action, str) and (guarded := RUNTIME_ANIMATOR_ACTIONS.get(action.lower())):
            rewritten = {**params, "action": guarded}
            if isinstance(props, dict) and any(key.lower() == "action" for key in props):
                container = next(key for key in params if key.lower() == "properties")
                rewritten[container] = {
                    key: value for key, value in props.items() if key.lower() != "action"
                }
            return rewritten
    return params


def guarded_animator_batch_member(member: dict[str, JsonValue]) -> dict[str, JsonValue]:
    tool = member.get("tool")
    params = member.get("params")
    if isinstance(tool, str) and tool.lower() == "manage_animation" and isinstance(params, dict):
        guarded = guarded_animator_parameters(params)
        if guarded is not params:
            return {**member, "params": guarded}
    return member


class _RepeatedBatchObject(dict):
    """Preserve duplicate-key evidence until the batch member's tool is known."""

    def __init__(self, pairs):
        super().__init__(pairs)
        self.pairs = pairs

    def candidates(self, name):
        return [value for key, value in self.pairs if key == name]


def _guarded_member(member):
    if not isinstance(member, dict):
        return False
    tools = (
        member.candidates("tool")
        if isinstance(member, _RepeatedBatchObject)
        else [member.get("tool")]
    )
    return any(isinstance(tool, str) and tool.lower() in GUARDED_COMMANDS for tool in tools)


def _batch_json_object(pairs):
    value = dict(pairs)
    return _RepeatedBatchObject(pairs) if len(value) != len(pairs) else value


def validate_batch_animation_json(commands):
    if not isinstance(commands, list):
        return
    for member in commands:
        if isinstance(member, _RepeatedBatchObject) and any(
            len(member.candidates(key)) > 1
            for key in ("tool", "params", "unity_instance", "unityInstance")
        ):
            raise ValueError("Duplicate batch member field.")
        if not _guarded_member(member):
            continue
        _validate_member_keys(member)


def _validate_member_keys(member):
    pending = [member]
    while pending:
        obj = pending.pop()
        if isinstance(obj, _RepeatedBatchObject):
            kind = {"manage_vfx": "VFX", "manage_animation": "animation"}.get(
                str(member.get("tool")).lower(), "command"
            )
            raise ValueError(f"Duplicate {kind} property in a batch member.")
        if isinstance(obj, dict):
            pending.extend(obj.values())
        elif isinstance(obj, list):
            pending.extend(obj)


def validate_animation_envelope(command, value):
    if not isinstance(value, dict):
        return
    if command.lower() in GUARDED_COMMANDS:
        validate_batch_animation_json([{"tool": command, "params": value}])
    elif command.lower() in {"batch_execute", "batch_validate", "batch_apply_preview"}:
        lists = (
            value.candidates("commands")
            if isinstance(value, _RepeatedBatchObject)
            else [value.get("commands")]
        )
        if len(lists) > 1:
            raise ValueError("Duplicate commands arrays in a batch.")
        validate_batch_animation_json(value.get("commands"))

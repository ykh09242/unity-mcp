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


def unique_animation_fields(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate animation property")
        result[key] = value
    return result


def _equal_animation_value(key, left, right):
    if key in {"clipFileId", "fileId"} and type(left) in (int, str) and type(right) in (int, str):
        return str(left) == str(right)
    return json.dumps(left, sort_keys=True) == json.dumps(right, sort_keys=True)


def _normalized(value):
    if isinstance(value, list):
        return [_normalized(child) for child in value]
    if not isinstance(value, dict):
        return value
    result = {}
    for name, val in value.items():
        first, *rest = name.split("_")
        key = first + "".join(part[:1].upper() + part[1:] for part in rest)
        child = _normalized(val)
        if key in result and not _equal_animation_value(key, result[key], child):
            raise ValueError(f"Conflicting aliases for {name}.")
        result[key] = child
    return result


def _check_animation_overlap(key, left, right):
    if isinstance(left, dict) and isinstance(right, dict):
        for name in left.keys() & right.keys():
            _check_animation_overlap(name, left[name], right[name])
    elif isinstance(left, list) and isinstance(right, list):
        for a, b in zip(left, right):
            _check_animation_overlap(key, a, b)
    elif (
        key.endswith(("Id", "Revision")) or key in {"guid", "clipPath", "controllerPath"}
    ) and not _equal_animation_value(key, left, right):
        raise ValueError(f"Conflicting aliases for {key}.")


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
    if containers:
        props = containers[0]
        if isinstance(props, str):
            props = json.loads(props, object_pairs_hook=unique_animation_fields)
        if isinstance(props, dict):
            validate_animation_layers(
                {k: v for k, v in params.items() if k.lower() != "properties"}, props
            )
    if animator_runtime_opt_in(params):
        action = params["action"]
        if isinstance(action, str) and (guarded := RUNTIME_ANIMATOR_ACTIONS.get(action.lower())):
            return {**params, "action": guarded}
    return params


def guarded_animator_batch_member(member: dict[str, JsonValue]) -> dict[str, JsonValue]:
    tool = member.get("tool")
    params = member.get("params")
    if isinstance(tool, str) and tool.lower() == "manage_animation" and isinstance(params, dict):
        guarded = guarded_animator_parameters(params)
        if guarded is not params:
            return {**member, "params": guarded}
    return member

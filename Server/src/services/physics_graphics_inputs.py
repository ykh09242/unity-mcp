"""Input checks shared by the legacy tools, their partitions and batch members."""

from typing import Any


def _ignored(action: str, params: dict[str, Any], *fields: str) -> str | None:
    ignored = []
    for name in fields:
        first, *parts = name.split("_")
        alias = first + "".join(part.title() for part in parts)
        if params.get(name) is not None or params.get(alias) is not None:
            ignored.append(name)
    if ignored:
        return f"{action} does not apply {', '.join(ignored)}."
    return None


# Fixed names only. The Editor resolves shader fields and serialized paths against
# the selected object, where two similar spellings may be different properties.
_LIGHTING_KEYS = {
    "baked_gi": "bakedgi",
    "realtime_gi": "realtimegi",
    "lightmap_resolution": "lightmapresolution",
    "lightmap_max_size": "lightmapmaxsize",
    "direct_sample_count": "directsamplecount",
    "indirect_sample_count": "indirectsamplecount",
    "environment_sample_count": "environmentsamplecount",
    "bounce_count": "bouncecount",
    "maxbounces": "bouncecount",
    "max_bounces": "bouncecount",
    "mixed_bake_mode": "mixedbakemode",
    "compresslightmaps": "lightmapcompression",
    "compress_lightmaps": "lightmapcompression",
    "lightmap_compression": "lightmapcompression",
    "ao_max_distance": "aomaxdistance",
}
_DAMPING_KEYS = {"drag": "lineardamping", "angulardrag": "angulardamping"}


def alias_write_error(action: str, values: dict[str, Any]) -> str | None:
    seen = {}
    for name, value in values.items():
        if not isinstance(name, str):
            continue
        key = name.lower()
        if action == "bake_set_settings":
            key = _LIGHTING_KEYS.get(key, key)
            if value is None:
                if key == "bouncecount":
                    return f"'{name}' cannot be null."
                continue
        elif action in {"configure_rigidbody", "configure_physics_material"}:
            key = key.replace("_", "")
            if action == "configure_rigidbody":
                key = _DAMPING_KEYS.get(key, key)
        elif action != "set_settings":
            # Direct joint keys are case-sensitive reflection member names.
            return None
        if key in seen:
            return f"Conflicting keys '{seen[key]}' and '{name}' target the same property."
        seen[key] = name
    return None


def operation_input_error(source: str, action: str, params: dict[str, Any]) -> str | None:
    if source == "manage_physics" or (
        source == "manage_graphics" and action == "bake_set_settings"
    ):
        values = params.get("settings" if action.endswith("set_settings") else "properties")
        if isinstance(values, dict) and (reason := alias_write_error(action, values)):
            return reason
    if source == "manage_graphics":
        if action == "volume_create":
            return _ignored(action, params, "position", "size")
        if action == "volume_create_profile":
            return _ignored(action, params, "name", "effects")
        if action == "bake_clear":
            return _ignored(action, params, "target")
        if action in {"bake_create_light_probe_group", "bake_create_reflection_probe"}:
            for field in ("position", "grid_size" if action.endswith("_group") else "size"):
                value = params.get(field, params.get("gridSize") if field == "grid_size" else None)
                if value is not None and (
                    not isinstance(value, list) or len(value) < 3 or None in value[:3]
                ):
                    return f"{field} requires at least three non-null components [x, y, z]."
        return None

    if source != "manage_physics":
        return None
    dimension = params.get("dimension")
    if action == "validate" and dimension is not None:
        if not isinstance(dimension, str) or dimension.strip().lower() not in {"2d", "3d", "both"}:
            return "Invalid dimension. Use '3d', '2d' or 'both'."
    only_3d = ("dynamic_friction", "static_friction", "friction_combine", "bounce_combine")
    if action == "create_physics_material":
        excluded = only_3d if str(dimension).lower() == "2d" else ("friction",)
        return _ignored(action, params, *excluded, "properties")
    if action == "configure_physics_material":
        return _ignored(action, params, *only_3d, "friction", "bounciness")
    if action == "shapecast":
        if str(dimension or "3d").lower() != "3d" or str(params.get("shape")).lower() != "capsule":
            return _ignored(action, params, "point1", "point2", "height", "capsule_direction")
        if "point1" in params or "point2" in params:
            for key in ("point1", "point2"):
                point = params.get(key)
                if (
                    not isinstance(point, list)
                    or len(point) != 3
                    or any(type(value) not in (int, float) for value in point)
                ):
                    return "point1 and point2 must both be [x, y, z] with numeric components."
            return _ignored("Capsule endpoints", params, "height", "capsule_direction")
    return None

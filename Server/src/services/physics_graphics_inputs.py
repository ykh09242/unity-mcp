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


def operation_input_error(source: str, action: str, params: dict[str, Any]) -> str | None:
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

from typing import Annotated, Any, Literal, get_args

from fastmcp import Context
from mcp.types import ToolAnnotations
from pydantic import StrictInt

from services.batch_member_checks import gameobject_input_error, unsupported_key_error
from services.registry.capability_adapter import capability_command
from services.registry.action_contracts import used_by_actions
from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
from transport.unity_transport import send_with_unity_instance
from transport.legacy.unity_connection import async_send_command_with_retry
from services.tools.utils import (
    coerce_bool,
    parse_json_payload,
    normalize_vector3,
    normalize_string_list,
)
from services.tools.preflight import RefreshIfDirty, preflight
from services.tools.primitive_validation import primitive_type_error


def _normalize_components_to_add(
    value: Any,
) -> tuple[list[str | dict[str, Any]] | None, str | None]:
    """
    Normalize components_to_add, accepting both plain type-name strings and
    {"typeName": ..., "properties": {...}} objects for setting initial component
    properties at creation time (matching what the C# 'create' handler reads out
    of each componentsToAdd entry).

    Handles various input formats from MCP clients/LLMs:
    - None -> (None, None)
    - list of strings and/or {"typeName": str, "properties": dict} objects -> validated list
    - a single object entry -> wrapped in a list
    - JSON string encoding either form -> parsed and normalized
    - Plain non-JSON string "foo" -> treated as ["foo"]

    Returns:
        Tuple of (parsed_list, error_message). If error_message is set, parsed_list is None.
    """

    def _validate_items(items: list[Any]) -> tuple[list[str | dict[str, Any]] | None, str | None]:
        normalized: list[str | dict[str, Any]] = []
        for item in items:
            if isinstance(item, str):
                normalized.append(item)
                continue
            if isinstance(item, dict):
                if reason := unsupported_key_error(item, ("typeName", "type_name", "properties")):
                    return None, f"components_to_add entry has {reason}"
                type_name = item.get("typeName") or item.get("type_name")
                if not isinstance(type_name, str) or not type_name:
                    return None, (
                        "components_to_add object entries must include a string 'typeName', "
                        f"got: {item}"
                    )
                entry: dict[str, Any] = {"typeName": type_name}
                properties = item.get("properties")
                if properties is not None:
                    if not isinstance(properties, dict):
                        return None, (
                            f"components_to_add entry for '{type_name}' has a non-object "
                            f"'properties': {properties}"
                        )
                    entry["properties"] = properties
                normalized.append(entry)
                continue
            return None, f"components_to_add entries must be strings or objects, got: {item!r}"
        return normalized, None

    if value is None:
        return None, None

    if isinstance(value, (list, tuple)):
        return _validate_items(list(value))

    if isinstance(value, dict):
        # A single {"typeName": ..., "properties": ...} entry without list wrapping.
        return _validate_items([value])

    if isinstance(value, str):
        val_trimmed = value.strip()
        if val_trimmed in ("[object Object]", "undefined", "null", ""):
            return None, (
                f"components_to_add received invalid value: '{value}'. Expected a JSON array "
                'like ["Item1", {"typeName": "Item2", "properties": {...}}]'
            )

        looks_like_json = val_trimmed.startswith("[") or val_trimmed.startswith("{")
        parsed = parse_json_payload(value)
        if isinstance(parsed, list):
            return _validate_items(parsed)
        if isinstance(parsed, dict):
            return _validate_items([parsed])
        if parsed == value and looks_like_json:
            return None, (
                f"components_to_add has invalid JSON syntax: '{value}'. Expected a valid JSON "
                'array like ["item1", "item2"]'
            )
        if parsed == value:
            # Treat as single-element list
            return [value], None

        return (
            None,
            f"components_to_add must be a JSON array (list), got string that parsed to {type(parsed).__name__}",
        )

    return (
        None,
        f"components_to_add must be a list, object, or JSON string, got {type(value).__name__}",
    )


def _normalize_component_properties(
    value: Any,
) -> tuple[dict[str, dict[str, Any]] | None, str | None]:
    """
    Robustly normalize component_properties to a dict.
    Returns (parsed_dict, error_message). If error_message is set, parsed_dict is None.
    """
    if value is None:
        return None, None

    # Already a dict - validate structure
    if isinstance(value, dict):
        for component, properties in value.items():
            if not isinstance(component, str) or not component or not isinstance(properties, dict):
                return (
                    None,
                    "component_properties must map component type names to property objects.",
                )
        return value, None

    # Try parsing as JSON string
    if isinstance(value, str):
        # Check for obviously invalid values
        if value in ("[object Object]", "undefined", "null", ""):
            return (
                None,
                f'component_properties received invalid value: \'{value}\'. Expected a JSON object like {{"ComponentName": {{"property": value}}}}',
            )

        parsed = parse_json_payload(value)
        if isinstance(parsed, dict):
            return _normalize_component_properties(parsed)

        return (
            None,
            f"component_properties must be a JSON object (dict), got string that parsed to {type(parsed).__name__}",
        )

    return None, f"component_properties must be a dict or JSON string, got {type(value).__name__}"


GameObjectAction = Literal[
    "create",
    "modify",
    "delete",
    "duplicate",
    "move_relative",
    "look_at",
    "placement",
]


@mcp_for_unity_tool(
    group="legacy",
    description=(
        "Performs CRUD operations on GameObjects. "
        "Actions: create, modify, delete, duplicate, move_relative, look_at, placement. "
        "Placement previews ordered align/distribute positions; apply requires the unchanged preview token. "
        "NOT for searching — use the find_gameobjects tool to search by name/tag/layer/component/path. "
        "NOT for component management — use the manage_components tool (add/remove/set_property) "
        "or mcpforunity://scene/gameobject/{id}/components resource (read)."
    ),
    annotations=ToolAnnotations(
        title="Manage GameObject",
        destructiveHint=True,
    ),
)
async def manage_gameobject(
    ctx: Context,
    action: Annotated[
        GameObjectAction,
        "Action to perform on GameObject.",
    ]
    | None = None,
    target: Annotated[
        str,
        "GameObject identifier for modify, delete, duplicate, move_relative and look_at. "
        "Single-target actions require one match. ambiguous_target returns candidate instanceIDs "
        "and hierarchy paths; retry with the intended ID and search_method='by_id'.",
    ]
    | None = None,
    search_method: Annotated[
        Literal["by_id", "by_name", "by_path", "by_tag", "by_layer", "by_component"],
        "How to resolve 'target'. If omitted, Unity infers: instance ID -> by_id, "
        "path (contains '/') -> by_path, otherwise by_name. Delete removes all matches, "
        "including inactive objects; use by_id with a current instance ID to delete one object.",
    ]
    | None = None,
    name: Annotated[
        str, "GameObject name for 'create' (initial name) and 'modify' (rename) actions."
    ]
    | None = None,
    tag: Annotated[str, "Tag name - used for both 'create' (initial tag) and 'modify' (change tag)"]
    | None = None,
    parent: Annotated[
        str | StrictInt,
        "Parent name, path or exact integer instance ID for create, modify and duplicate.",
    ]
    | None = None,
    position: Annotated[
        list[float] | dict[str, float] | str,
        "Position as [x, y, z] array, {x, y, z} object, or JSON string",
    ]
    | None = None,
    rotation: Annotated[
        list[float] | dict[str, float] | str,
        "Rotation as [x, y, z] euler angles array, {x, y, z} object, or JSON string",
    ]
    | None = None,
    scale: Annotated[
        list[float] | dict[str, float] | str,
        "Scale as [x, y, z] array, {x, y, z} object, or JSON string",
    ]
    | None = None,
    space: Annotated[
        Literal["local", "world"], "Position/rotation space; local default. Scale is local only."
    ]
    | None = None,
    world_position_stays: Annotated[bool | str, "Preserve world TRS when parenting; true default."]
    | None = None,
    detach: Annotated[
        bool | str, "Modify: explicitly remove parent; conflicts with a nonempty parent."
    ]
    | None = None,
    sibling_index: Annotated[int, "Zero-based final sibling index, validated before mutation."]
    | None = None,
    targets: Annotated[
        list[str], "Placement: 2–128 unique selectors in explicit anchor/endpoint order."
    ]
    | None = None,
    placement_mode: Annotated[
        Literal["align", "distribute"], "Placement along one axis; align uses first target."
    ]
    | None = None,
    axis: Annotated[Literal["x", "y", "z"], "Placement axis; x default."] | None = None,
    preview: Annotated[
        bool | str, "Placement preview defaults true; false applies a validated preview token."
    ]
    | None = None,
    preview_token: Annotated[
        str, "Placement apply: single-use native preview token, expires after five minutes."
    ]
    | None = None,
    components_to_add: Annotated[
        list[str | dict[str, Any]] | dict[str, Any] | str,
        """List of components to add during 'create' or 'modify'. Each entry is either
                                 a plain type name string (e.g. "BoxCollider") or an object
                                 {"typeName": "BoxCollider", "properties": {"size": [2, 2, 2]}} that adds the
                                 component with initial properties applied in the same call. Mixing both forms
                                 in one list is fine.""",
    ]
    | None = None,
    primitive_type: Annotated[str, "Primitive type for 'create' action"] | None = None,
    save_as_prefab: Annotated[
        bool | str,
        "If True, saves the created GameObject as a prefab (accepts true/false or 'true'/'false')",
    ]
    | None = None,
    prefab_path: Annotated[str, "Path for prefab creation"] | None = None,
    prefab_folder: Annotated[str, "Folder for prefab creation"] | None = None,
    # --- Parameters for 'modify' ---
    set_active: Annotated[
        bool | str, "If True, sets the GameObject active (accepts true/false or 'true'/'false')"
    ]
    | None = None,
    layer: Annotated[str, "Layer name"] | None = None,
    is_static: Annotated[
        bool | str,
        "Set the GameObject's static flag. true = all StaticEditorFlags, false = none (accepts true/false or 'true'/'false')",
    ]
    | None = None,
    components_to_remove: Annotated[list[str] | str, "List of component names to remove"]
    | None = None,
    component_properties: Annotated[
        dict[str, dict[str, Any]] | str,
        """Dictionary of component names to their properties to set. Works for both
                                    'create' (applied to components already present on the new GameObject - add
                                    them via components_to_add first) and 'modify'. For example:
                                    `{"MyScript": {"otherObject": {"find": "Player", "method": "by_name"}}}` assigns GameObject
                                    `{"MyScript": {"playerHealth": {"find": "Player", "component": "HealthComponent"}}}` assigns Component
                                    Example set nested property:
                                    - Access shared material: `{"MeshRenderer": {"sharedMaterial.color": [1, 0, 0, 1]}}`""",
    ]
    | None = None,
    # --- Parameters for 'duplicate' ---
    new_name: Annotated[
        str,
        "New name for 'duplicate' (default: SourceName_Copy) or the rename for 'modify'. "
        "With an explicit target, modify refuses a name and new_name that differ; "
        "when name is the target alias, new_name is the rename.",
    ]
    | None = None,
    offset: Annotated[
        list[float] | str,
        "Offset from original/reference position as [x, y, z] array (list or JSON string)",
    ]
    | None = None,
    # --- Parameters for 'move_relative' ---
    reference_object: Annotated[
        str | StrictInt, "Reference name, path or exact integer instance ID for move_relative."
    ]
    | None = None,
    direction: Annotated[
        Literal["left", "right", "up", "down", "forward", "back", "front", "backward", "behind"],
        "Direction for relative movement (e.g., 'right', 'up', 'forward')",
    ]
    | None = None,
    distance: Annotated[float, "Distance to move in the specified direction (default: 1.0)"]
    | None = None,
    world_space: Annotated[
        bool | str,
        "If True (default), use world space directions; if False, use reference object's local directions",
    ]
    | None = None,
    # --- Parameters for 'look_at' ---
    look_at_target: Annotated[
        list[float] | str | StrictInt,
        "World position [x,y,z] or GameObject name/path/ID to look at (for look_at action).",
    ]
    | None = None,
    look_at_up: Annotated[
        list[float] | str, "Optional up vector [x,y,z] for look_at. Defaults to [0,1,0]."
    ]
    | None = None,
    refresh_if_dirty: Annotated[
        RefreshIfDirty, used_by_actions(*get_args(GameObjectAction))
    ] = True,
) -> dict[str, Any]:
    if action not in get_args(GameObjectAction):
        return {
            "success": False,
            "message": "Missing required parameter 'action'. Valid actions: create, modify, delete, duplicate, move_relative, look_at, placement. To SEARCH for GameObjects use the find_gameobjects tool. To manage COMPONENTS use the manage_components tool.",
        }

    if action not in {"placement", "duplicate"} and (
        preview is not None or preview_token is not None
    ):
        return {"success": False, "message": "preview and preview_token require placement."}
    components_to_remove, remove_error = normalize_string_list(
        components_to_remove, "components_to_remove"
    )
    if remove_error:
        return {"success": False, "message": remove_error}
    if problem := gameobject_input_error(action, target, name, components_to_remove):
        return {"success": False, "message": problem}
    # Unity permits 'name' as a target alias only when target is omitted.
    if action not in {"create", "placement"} and not (target if target is not None else name):
        return {
            "success": False,
            "message": f"Action '{action}' requires parameter 'target' or its 'name' alias.",
        }
    if action == "modify" and offset is not None:
        return {
            "success": False,
            "message": "modify does not apply offset; use position, or move_relative for a relative move.",
        }
    if action == "duplicate":
        ignored = [
            field
            for field, value in (
                ("direction", direction),
                ("distance", distance),
                ("world_space", world_space),
                ("reference_object", reference_object),
                ("look_at_target", look_at_target),
                ("look_at_up", look_at_up),
                ("targets", targets),
                ("placement_mode", placement_mode),
                ("axis", axis),
                ("preview", preview),
                ("preview_token", preview_token),
                ("rotation", rotation),
                ("scale", scale),
                ("space", space),
                ("sibling_index", sibling_index),
                ("world_position_stays", world_position_stays),
                ("detach", detach),
                ("tag", tag),
                ("layer", layer),
                ("set_active", set_active),
                ("is_static", is_static),
                ("components_to_add", components_to_add),
                ("components_to_remove", components_to_remove),
                ("component_properties", component_properties),
                ("primitive_type", primitive_type),
                ("save_as_prefab", save_as_prefab),
                ("prefab_path", prefab_path),
                ("prefab_folder", prefab_folder),
                # name is only the target alias when target is omitted; new_name names the copy.
                ("name", name if target is not None else None),
            )
            if value is not None
        ]
        if ignored:
            return {
                "success": False,
                "message": "duplicate accepts target, new_name, position, offset and parent; it does not apply "
                + ", ".join(ignored)
                + ". Modify the duplicate afterwards.",
            }
    if space is not None and space not in {"local", "world"}:
        return {"success": False, "message": "space must be 'local' or 'world'."}
    if space == "world" and scale is not None:
        return {"success": False, "message": "World scale is unsupported; scale is local only."}
    for field, value in (
        ("world_position_stays", world_position_stays),
        ("detach", detach),
        ("preview", preview),
    ):
        if (
            value is not None
            and not isinstance(value, bool)
            and (not isinstance(value, str) or value.lower() not in {"true", "false"})
        ):
            return {"success": False, "message": f"{field} must be true or false."}
    world_position_stays = coerce_bool(world_position_stays)
    detach = coerce_bool(detach)
    if detach and parent is not None and parent != "":
        return {"success": False, "message": "detach conflicts with a nonempty parent."}
    if sibling_index is not None and (
        isinstance(sibling_index, bool) or not isinstance(sibling_index, int) or sibling_index < 0
    ):
        return {"success": False, "message": "sibling_index must be a nonnegative integer."}
    if action == "placement":
        if (
            not isinstance(targets, list)
            or not 2 <= len(targets) <= 128
            or any(not isinstance(item, str) or not item.strip() for item in targets)
            or len(set(targets)) != len(targets)
        ):
            return {
                "success": False,
                "message": "targets must contain 2–128 unique nonempty selectors.",
            }
        if placement_mode not in {None, "align", "distribute"} or axis not in {None, "x", "y", "z"}:
            return {
                "success": False,
                "message": "placement_mode must be align/distribute; axis must be x/y/z.",
            }
        preview = coerce_bool(preview, default=True)
        if not preview and not preview_token:
            return {"success": False, "message": "Placement apply requires preview_token."}
    if action == "move_relative":
        if reference_object is None or reference_object == "":
            return {
                "success": False,
                "message": "Action 'move_relative' requires parameter 'reference_object'.",
            }
        if not direction and offset is None:
            return {
                "success": False,
                "message": "Action 'move_relative' requires 'direction' or 'offset'.",
            }
    if action == "look_at":
        if look_at_target is None or look_at_target == "":
            return {
                "success": False,
                "message": "Action 'look_at' requires parameter 'look_at_target'.",
            }
        # Strings can also be GameObject names, including names resembling JSON.
        if not isinstance(look_at_target, str) and type(look_at_target) is not int:
            _, look_error = normalize_vector3(look_at_target, "look_at_target")
            if look_error:
                return {"success": False, "message": look_error}
        if look_at_up is not None:
            look_at_up, up_error = normalize_vector3(look_at_up, "look_at_up")
            if up_error:
                return {"success": False, "message": up_error}

    # --- Normalize vector parameters with detailed error handling ---
    position, position_error = normalize_vector3(position, "position")
    if position_error:
        return {"success": False, "message": position_error}
    rotation, rotation_error = normalize_vector3(rotation, "rotation")
    if rotation_error:
        return {"success": False, "message": rotation_error}
    scale, scale_error = normalize_vector3(scale, "scale")
    if scale_error:
        return {"success": False, "message": scale_error}
    offset, offset_error = normalize_vector3(offset, "offset")
    if offset_error:
        return {"success": False, "message": offset_error}

    # --- Normalize boolean parameters ---
    save_as_prefab = coerce_bool(save_as_prefab)
    set_active = coerce_bool(set_active)
    is_static = coerce_bool(is_static)
    world_space = coerce_bool(world_space, default=True if action == "move_relative" else None)

    # Instantiating an existing prefab bypasses native primitive fallback entirely.
    if action == "create" and (not prefab_path or save_as_prefab):
        primitive_error = primitive_type_error(primitive_type)
        if primitive_error:
            return {"success": False, "message": primitive_error}

    # --- Normalize component_properties with detailed error handling ---
    component_properties, comp_props_error = _normalize_component_properties(component_properties)
    if comp_props_error:
        return {"success": False, "message": comp_props_error}

    # --- Normalize components_to_add ---
    components_to_add, add_error = _normalize_components_to_add(components_to_add)
    if add_error:
        return {"success": False, "message": add_error}

    try:
        # Prepare parameters, removing None values
        params = {
            "action": action,
            "target": target,
            "searchMethod": search_method,
            "name": name,
            "tag": tag,
            "parent": parent,
            "position": position,
            "rotation": rotation,
            "scale": scale,
            "space": space,
            "world_position_stays": world_position_stays,
            "detach": detach,
            "sibling_index": sibling_index,
            "targets": targets,
            "placement_mode": placement_mode,
            "axis": axis,
            "preview": preview,
            "preview_token": preview_token,
            "componentsToAdd": components_to_add,
            "primitiveType": primitive_type,
            "saveAsPrefab": save_as_prefab,
            "prefabPath": prefab_path,
            "prefabFolder": prefab_folder,
            "setActive": set_active,
            "layer": layer,
            "isStatic": is_static,
            "componentsToRemove": components_to_remove,
            "componentProperties": component_properties,
            # Parameters for 'duplicate'
            "new_name": new_name,
            "offset": offset,
            # Parameters for 'move_relative'
            "reference_object": reference_object,
            "direction": direction,
            "distance": distance,
            "world_space": world_space,
            # Parameters for 'look_at'
            "look_at_target": look_at_target,
            "look_at_up": look_at_up,
        }
        params = {k: v for k, v in params.items() if v is not None}

        # --- Handle Prefab Path Logic ---
        # Check if 'saveAsPrefab' is explicitly True in params
        if action == "create" and params.get("saveAsPrefab"):
            if "prefabPath" not in params:
                if "name" not in params or not params["name"]:
                    return {
                        "success": False,
                        "message": "Cannot create default prefab path: 'name' parameter is missing.",
                    }
                if prefab_folder is not None:
                    if not prefab_folder.strip() or "/" in params["name"] or "\\" in params["name"]:
                        return {
                            "success": False,
                            "message": "Saving to a prefab folder requires a nonblank folder and a single file name.",
                        }
                    folder = prefab_folder.replace("\\", "/").rstrip("/")
                    params["prefabPath"] = f"{folder}/{params['name']}.prefab"
                else:
                    return {
                        "success": False,
                        "message": "'prefab_path' or 'prefab_folder' is required when 'save_as_prefab' is true.",
                    }
            elif not params["prefabPath"].lower().endswith(".prefab"):
                return {
                    "success": False,
                    "message": f"Invalid prefab_path: '{params['prefabPath']}' must end with .prefab",
                }
        # Ensure prefabFolder itself isn't sent if prefabPath was constructed or provided
        # The C# side only needs the final prefabPath
        params.pop("prefabFolder", None)
        # --------------------------------

        # Use centralized retry helper with instance routing
        unity_instance = await get_unity_instance_from_context(ctx)
        gate = await preflight(ctx, wait_for_no_compile=True, refresh_if_dirty=refresh_if_dirty)
        if gate is not None:
            return gate.model_dump()
        response = await send_with_unity_instance(
            async_send_command_with_retry,
            unity_instance,
            capability_command("manage_gameobject"),
            params,
        )

        # Check if the response indicates success
        # If the response is not successful, raise an exception with the error message
        if isinstance(response, dict) and response.get("success"):
            return {
                "success": True,
                "message": response.get("message", "GameObject operation successful."),
                "data": response.get("data"),
            }
        return (
            response if isinstance(response, dict) else {"success": False, "message": str(response)}
        )

    except Exception as e:
        return {"success": False, "message": f"Python error managing GameObject: {e!s}"}

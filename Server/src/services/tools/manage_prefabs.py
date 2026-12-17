from typing import Annotated, Any, Literal, get_args

from fastmcp import Context
from mcp.types import ToolAnnotations
from typing_extensions import TypedDict

from services.registry.capability_adapter import capability_command
from services.registry.preview_continuation import (
    PreviewApply,
    has_field_edits,
    native_plan_id,
    matches_serialized_edit,
)
from services.registry.action_contracts import used_by_actions
from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
from services.tools.utils import coerce_bool, normalize_vector3
from transport.unity_transport import send_with_unity_instance
from transport.legacy.unity_connection import async_send_command_with_retry
from services.tools.preflight import RefreshIfDirty, preflight
from services.tools.primitive_validation import primitive_type_error


# Required parameters for each action
REQUIRED_PARAMS = {
    "get_info": ["prefab_path"],
    "get_hierarchy": ["prefab_path"],
    "create_from_gameobject": ["target", "prefab_path"],
    "modify_contents": ["prefab_path"],
    "preview_modify_contents": ["prefab_path"],
    "apply_preview": ["preview_id"],
    "open_prefab_stage": ["prefab_path"],
    "list_overrides": ["target"],
    "trace_property": ["target", "property_path"],
    "revert_overrides": ["target", "override_ids"],
    "apply_overrides": ["target", "prefab_path", "override_ids"],
}


def _prefab_plan_apply(params, data):
    token = native_plan_id(data)
    path = (params.get("prefab_path") or "").replace("\\", "/")
    # UnityAssetPath.Resolve accepts a path relative to Assets or an explicit Assets root.
    relative = path[7:] if path[:7].lower() == "assets/" else path
    if (
        not token
        or not has_field_edits(data.get("impact"))
        or data.get("atomicity") != "compare_before_save"
        or not relative
        or data.get("prefab_path") != "Assets/" + relative
    ):
        return None
    expected = {}
    for key in ("position", "rotation", "scale"):
        if params.get(key) is not None:
            vector, error = normalize_vector3(params[key], key)
            if error:
                return None
            expected[key] = vector
    if params.get("set_active") is not None:
        expected["setActive"] = coerce_bool(params["set_active"])
    for index, row in enumerate(data["impact"]):
        field = row["property"]
        if (
            field not in expected
            or row.get("target") != "root"
            or type(row.get("index")) is not int
            or row["index"] != index
            or not matches_serialized_edit(expected.pop(field), row)
        ):
            return None
    if expected:
        return None
    return PreviewApply(
        {"action": "apply_preview", "preview_id": token},
        {"check": "Confirm saved, prefab_path and verification in the apply response."},
        editor_executes=True,
    )


class PrefabHierarchyTarget(TypedDict):
    hierarchyKey: str
    revision: str


PrefabAction = Literal[
    "create_from_gameobject",
    "get_info",
    "get_hierarchy",
    "modify_contents",
    "preview_modify_contents",
    "apply_preview",
    "open_prefab_stage",
    "save_prefab_stage",
    "close_prefab_stage",
    "list_overrides",
    "trace_property",
    "revert_overrides",
    "apply_overrides",
]
_REFRESH_ACTIONS = tuple(action for action in get_args(PrefabAction) if action != "trace_property")


@mcp_for_unity_tool(
    preview_contracts={"preview_modify_contents": _prefab_plan_apply},
    group="legacy",
    description=(
        "Manages Unity Prefab assets. get_hierarchy returns bounded sibling-index depth-first "
        "pages: page_size defaults to 50 (1-500), max_depth defaults to 64 (0-128, root depth 0), "
        "and cursor continues the identical revision/options. Deeper descendants are excluded from "
        "that depth scope. Partial totals are unknown. Pages also bound managed work, metadata and "
        "output bytes. Native LoadPrefabContents still loads the full asset synchronously. Cursors "
        "expire after 300 seconds and editor reload; restart after source changes. Prefab instance "
        "IDs belong to one load. For same-name siblings, pass a modify_contents target object "
        "with the item's hierarchyKey and the page's revision. Actions: "
        "get_info, get_hierarchy, create_from_gameobject, modify_contents, open_prefab_stage, "
        "save_prefab_stage, close_prefab_stage. create_from_gameobject accepts a scene/stage "
        "instance ID, unique name or full hierarchy path. Its response includes "
        "rootObjectName/rootObjectPath from the saved prefab; use these for subsequent prefab "
        "edits, or omit target to edit its root. Choose isolated modify_contents for asset edits or"
        " prefab-stage operations for interactive edits, preserving unrelated scene/stage state. "
        "Limit saves to the requested asset. create_child/delete_child accept one item or a batch; "
        "component_properties changes existing components. Resolve property names, types and "
        "reference identities before writing. Set preview_only=true with modify_contents to inspect"
        " a bounded serialized-field diff from the imported source asset to modified isolated "
        "contents without saving. This includes observed load/edit layout changes, supports "
        "component references and child edits, and reports unsupported fields and truncation. It "
        "defaults to preview_scope='prefab'. For component-property edits, preview_scope='components' "
        "observes only the selected target's named components. LoadPrefabContents still loads the "
        "full asset. Inspect scope, complete, whole_prefab_complete and observed counts. Snapshot "
        "limits are 2048 objects, 20000 properties and 4 MiB; limit errors include bounded recovery guidance. It "
        "does not issue an automatic refresh or create an apply token. Save-time callbacks and a "
        "later run may differ; custom callbacks can have external side effects. Supports object "
        'references via {"guid": "..."}, {"path": "Assets/..."}, or {"instanceID": 123}. Use asset '
        "search with filter_type='Prefab' to find the intended asset. preview_modify_contents "
        "supports only root local position/rotation/scale and set_active on a prefab without nested"
        " instances or custom components. Root name edits are refused because Unity normalizes the "
        "name to the asset filename. It returns before/after impact and a source/dependency hash. "
        "apply_preview accepts only its one-attempt token; source or dependency drift rejects "
        "before saving. Asset saves do not promise Undo or callback rollback. For scene prefab "
        "instances, trace_property follows one exact serialized leaf through its source variants "
        "and reports per-layer values, override flags and the supplying layer. "
        "list_overrides returns paged entries and groups with explicit overrideId "
        "values, property paths/current and prefab values, and added/removed components and "
        "GameObjects. Selectively writable properties include reviewFingerprint when their complete "
        "values can be compared in this Editor. revert_overrides/apply_overrides require override_ids from that listing; "
        "apply also requires the returned prefab_path. The nearest nested instance root defines the"
        " scope. Select one structural override per call or up to 100 properties. Array/compound "
        "properties and non-Transform RequireComponent structural dependencies are rejected before "
        "mutation. Check removedGameObjectCapabilities in list_overrides for the active "
        "Editor's removed GameObject list, apply and revert support. Override IDs are "
        "editor-session identifiers; list again after structural edits."
    ),
    annotations=ToolAnnotations(
        title="Manage Prefabs",
        destructiveHint=True,
    ),
)
async def manage_prefabs(
    ctx: Context,
    action: Annotated[
        PrefabAction,
        "Prefab operation to perform.",
    ],
    prefab_path: Annotated[
        str,
        "Prefab asset path (e.g., Assets/Prefabs/MyPrefab.prefab). For save/close, "
        "when supplied it must match the current Prefab Stage.",
    ]
    | None = None,
    target: Annotated[
        str | int | PrefabHierarchyTarget,
        "For create_from_gameobject: scene/stage instance ID, unique name, or full hierarchy path. Stage names/paths take precedence. For modify_contents: saved prefab object name, child path, or {hierarchyKey, revision} from get_hierarchy. The object selector supports preview_only and rejects a changed revision. Omit target for the saved root. Instance IDs are scoped to their load.",
    ]
    | None = None,
    allow_overwrite: Annotated[bool, "Allow replacing existing prefab."] | None = None,
    search_inactive: Annotated[bool, "Include inactive GameObjects in search."] | None = None,
    unlink_if_instance: Annotated[
        bool,
        "Create an independent prefab from the outermost instance root. A failed save restores the scene instance's original links and overrides.",
    ]
    | None = None,
    # modify_contents parameters
    position: Annotated[
        list[float] | dict[str, float] | str,
        "New local position [x, y, z] or {x, y, z} for modify_contents.",
    ]
    | None = None,
    rotation: Annotated[
        list[float] | dict[str, float] | str,
        "New local rotation (euler angles) [x, y, z] or {x, y, z} for modify_contents.",
    ]
    | None = None,
    scale: Annotated[
        list[float] | dict[str, float] | str,
        "New local scale [x, y, z] or {x, y, z} for modify_contents.",
    ]
    | None = None,
    name: Annotated[
        str,
        "Source name for create_from_gameobject when target is omitted. In modify_contents, renames a child. The root uses the prefab asset filename.",
    ]
    | None = None,
    tag: Annotated[str, "New tag for the target object in modify_contents."] | None = None,
    layer: Annotated[str, "New layer name for the target object in modify_contents."] | None = None,
    set_active: Annotated[bool, "Set active state of target object in modify_contents."]
    | None = None,
    parent: Annotated[str, "New parent object name/path within prefab for modify_contents."]
    | None = None,
    components_to_add: Annotated[list[str], "Component types to add in modify_contents."]
    | None = None,
    components_to_remove: Annotated[
        list[str],
        "Remove original target components by unique type or zero-based Type[index], e.g. BoxCollider[1].",
    ]
    | None = None,
    create_child: Annotated[
        dict[str, Any] | list[dict[str, Any]],
        "Create child GameObject(s) in the prefab. Single object or array of objects, each with: name (required), parent (optional, defaults to target), source_prefab_path (optional: asset path to instantiate as nested prefab, e.g. 'Assets/Prefabs/Bullet.prefab'), primitive_type (optional: Cube, Sphere, Capsule, Cylinder, Plane, Quad), position, rotation, scale, components_to_add, tag, layer, set_active. source_prefab_path and primitive_type are mutually exclusive.",
    ]
    | None = None,
    delete_child: Annotated[
        str | list[str],
        "Child name(s) or path(s) to remove from the prefab. Supports single string or array for batch deletion (e.g. 'Child1' or ['Child1', 'Child1/Grandchild']).",
    ]
    | None = None,
    component_properties: Annotated[
        dict[str, dict[str, Any]],
        'Map a unique component type or zero-based Type[index] to properties. Indices count matching components after requested additions and removals. Example: {"Rigidbody": {"mass": 5.0}, "BoxCollider[1]": {"isTrigger": true}}. Supports object references via {"guid": "..."}, {"path": "Assets/..."}, or {"instanceID": 123}. For Sprite sub-assets: {"guid": "...", "spriteName": "<name>"}. Single-sprite textures auto-resolve.',
    ]
    | None = None,
    override_ids: Annotated[
        list[str],
        "Explicit overrideId values from list_overrides; 1-100 unique values. Required for revert_overrides/apply_overrides. Select object/component/property entries via their IDs; no implicit apply-all.",
    ]
    | None = None,
    object_id: Annotated[
        int, "list_overrides filter, or exact component ID on the trace_property target."
    ]
    | None = None,
    property_filter: Annotated[
        str, "list_overrides: case-insensitive property-path substring filter."
    ]
    | None = None,
    offset: Annotated[int, "list_overrides offset, zero or greater."] = 0,
    page_size: Annotated[
        int, "Page size 1-500. get_hierarchy defaults to 50; list_overrides defaults to 100."
    ]
    | None = None,
    cursor: Annotated[str, "get_hierarchy opaque cursor; keep identical page_size/max_depth."]
    | None = None,
    preview_id: Annotated[
        str | None, "One-attempt token from preview_modify_contents, valid 10 minutes."
    ] = None,
    preview_only: Annotated[
        bool | None,
        "modify_contents only: inspect changes without saving; includes load/edit side effects, not save callbacks. No apply token; inspect complete/truncated coverage in data.preview.",
    ] = None,
    preview_scope: Annotated[
        Literal["prefab", "components"] | None,
        "Requires preview_only=true. Default prefab observes the whole prefab. components observes only components named by component_properties on the selected target and accepts only component-property edits. Inspect data.preview.scope, complete and whole_prefab_complete.",
    ] = None,
    max_depth: Annotated[
        int, "get_hierarchy inclusive depth scope, root=0; default 64, maximum 128."
    ] = 64,
    property_path: Annotated[str | None, "trace_property only: exact serialized leaf path."] = None,
    refresh_if_dirty: Annotated[RefreshIfDirty, used_by_actions(*_REFRESH_ACTIONS)] = True,
    expected_fingerprints: Annotated[
        dict[str, str] | None,
        "Optional map of every selected property overrideId to its non-null reviewFingerprint from list_overrides. Rejects the whole write if the reviewed source or instance value changed.",
        used_by_actions("apply_overrides", "revert_overrides"),
    ] = None,
) -> dict[str, Any]:
    if type(refresh_if_dirty) is not bool:
        return {"success": False, "message": "refresh_if_dirty must be a boolean."}
    if action not in get_args(PrefabAction):
        return {"success": False, "message": f"Unknown prefab action: '{action}'."}
    if isinstance(target, dict) and (
        action != "modify_contents"
        or target.keys() != {"hierarchyKey", "revision"}
        or any(type(value) is not str or not value for value in target.values())
    ):
        return {
            "success": False,
            "message": "A hierarchy target requires modify_contents and the hierarchyKey and revision strings from get_hierarchy.",
        }
    if preview_only is not None and (action != "modify_contents" or type(preview_only) is not bool):
        return {"success": False, "message": "preview_only is a boolean for modify_contents only."}
    if preview_scope is not None and (
        action != "modify_contents"
        or preview_only is not True
        or preview_scope not in ("prefab", "components")
    ):
        return {
            "success": False,
            "message": "preview_scope requires modify_contents, preview_only=true, and prefab or components.",
        }
    if preview_scope == "components" and (
        not isinstance(component_properties, dict)
        or not component_properties
        or any(
            value is not None
            for value in (
                position,
                rotation,
                scale,
                name,
                tag,
                layer,
                set_active,
                parent,
                components_to_add,
                components_to_remove,
                create_child,
                delete_child,
            )
        )
    ):
        return {
            "success": False,
            "message": "preview_scope=components accepts only nonempty component_properties edits on the selected target.",
        }
    if preview_id is not None and (
        action != "apply_preview"
        or type(preview_id) is not str
        or not preview_id.strip()
        or len(preview_id) > 64
    ):
        return {
            "success": False,
            "message": "preview_id requires apply_preview and 1-64 characters.",
        }
    if action == "apply_preview" and any(
        value is not None
        for value in (
            prefab_path,
            target,
            position,
            rotation,
            scale,
            name,
            tag,
            layer,
            set_active,
            parent,
            components_to_add,
            components_to_remove,
            create_child,
            delete_child,
            component_properties,
            allow_overwrite,
            search_inactive,
            unlink_if_instance,
        )
    ):
        return {"success": False, "message": "apply_preview accepts only the preview token."}
    if action == "preview_modify_contents" and name is not None:
        return {
            "success": False,
            "message": "Safe prefab plans cannot edit the root name: Unity normalizes it to the asset filename.",
        }
    if action == "preview_modify_contents" and any(
        value is not None
        for value in (
            target,
            tag,
            layer,
            parent,
            components_to_add,
            components_to_remove,
            create_child,
            delete_child,
            component_properties,
            allow_overwrite,
            search_inactive,
            unlink_if_instance,
        )
    ):
        return {
            "success": False,
            "message": "Safe prefab preview supports root position, rotation, scale and set_active only.",
        }
    page_size = (50 if action == "get_hierarchy" else 100) if page_size is None else page_size
    if action == "get_hierarchy":
        if type(page_size) is not int or not 1 <= page_size <= 500:
            return {"success": False, "message": "page_size must be an integer between 1 and 500."}
        if type(max_depth) is not int or not 0 <= max_depth <= 128:
            return {"success": False, "message": "max_depth must be an integer between 0 and 128."}
        if cursor is not None and (
            type(cursor) is not str
            or len(cursor) != 32
            or any(c not in "0123456789abcdef" for c in cursor)
        ):
            return {
                "success": False,
                "error": "stale_cursor",
                "message": "Use an opaque hierarchy cursor or restart the read.",
            }
    # Back-compat: map 'name' → 'target' for create_from_gameobject (Unity accepts both)
    if action == "create_from_gameobject" and target is None and name is not None:
        target = name

    if action == "modify_contents" and isinstance(target, str) and not target.strip():
        return {
            "success": False,
            "message": "Omit target for the prefab root. A blank target is ambiguous.",
        }

    # Validate required parameters
    required = REQUIRED_PARAMS.get(action, [])
    for param_name in required:
        # Use updated local value for target after back-compat mapping
        param_value = target if param_name == "target" else locals().get(param_name)
        # Check for None and empty/whitespace strings
        if param_value is None or (isinstance(param_value, str) and not param_value.strip()):
            return {
                "success": False,
                "message": f"Action '{action}' requires parameter '{param_name}'.",
            }

    if property_path is not None and (
        action != "trace_property" or type(property_path) is not str or len(property_path) > 512
    ):
        return {
            "success": False,
            "message": "property_path requires trace_property and 1-512 characters.",
        }
    if expected_fingerprints is not None and action not in {"revert_overrides", "apply_overrides"}:
        return {"success": False, "message": "expected_fingerprints requires an override write."}
    if action in {"list_overrides", "revert_overrides", "apply_overrides", "trace_property"}:
        if type(target) not in (int, str) or (
            type(target) is int and not -(2**31) <= target < 2**31
        ):
            return {
                "success": False,
                "message": "target must be a scene instance ID, unique name, or full hierarchy path.",
            }
        if (
            type(offset) is not int
            or offset < 0
            or type(page_size) is not int
            or not 1 <= page_size <= 500
        ):
            return {
                "success": False,
                "message": "offset must be nonnegative and page_size between 1 and 500.",
            }
        if object_id is not None and (
            type(object_id) is not int or not -(2**31) <= object_id < 2**31
        ):
            return {"success": False, "message": "object_id must be a 32-bit integer."}
        if property_filter is not None and (
            type(property_filter) is not str or len(property_filter) > 512
        ):
            return {
                "success": False,
                "message": "property_filter must be a string of at most 512 characters.",
            }
        if action in {"revert_overrides", "apply_overrides"}:
            if type(override_ids) is not list or not 1 <= len(override_ids) <= 100:
                return {
                    "success": False,
                    "message": "override_ids must contain 1-100 explicit IDs from list_overrides.",
                }
            if any(
                type(item) is not str or not item.strip() or len(item) > 2048
                for item in override_ids
            ):
                return {
                    "success": False,
                    "message": "override_ids entries must be nonempty strings of at most 2048 characters.",
                }
            if len(set(override_ids)) != len(override_ids):
                return {"success": False, "message": "override_ids must be unique."}
            if expected_fingerprints is not None and (
                not isinstance(expected_fingerprints, dict)
                or expected_fingerprints.keys() != set(override_ids)
                or any(
                    type(token) is not str or len(token) != 32
                    for token in expected_fingerprints.values()
                )
            ):
                return {
                    "success": False,
                    "message": "expected_fingerprints must map every selected override ID to its listed reviewFingerprint.",
                }
            if (
                object_id is not None
                or property_filter is not None
                or offset != 0
                or page_size != 100
            ):
                return {
                    "success": False,
                    "message": "Paging and filtering are only supported for list_overrides; writes use explicit override_ids.",
                }

    try:
        # Build parameters dictionary
        params: dict[str, Any] = {"action": action}
        if preview_id is not None:
            params["preview_id"] = preview_id
        if action == "get_hierarchy":
            params.update(page_size=page_size, max_depth=max_depth)
            if cursor is not None:
                params["cursor"] = cursor

        # Handle prefab path parameter
        if prefab_path is not None:
            params["prefabPath"] = prefab_path

        if target is not None:
            params["target"] = target

        if action == "trace_property":
            params["propertyPath"] = property_path
            if object_id is not None:
                params["objectId"] = object_id

        if action in {"list_overrides", "revert_overrides", "apply_overrides"}:
            params["offset"] = offset
            params["pageSize"] = page_size
            if override_ids is not None:
                params["overrideIds"] = override_ids
            if expected_fingerprints is not None:
                params["expectedFingerprints"] = expected_fingerprints
            if object_id is not None:
                params["objectId"] = object_id
            if property_filter is not None:
                params["propertyFilter"] = property_filter

        allow_overwrite_val = coerce_bool(allow_overwrite)
        if allow_overwrite_val is not None:
            params["allowOverwrite"] = allow_overwrite_val

        search_inactive_val = coerce_bool(search_inactive)
        if search_inactive_val is not None:
            params["searchInactive"] = search_inactive_val

        unlink_if_instance_val = coerce_bool(unlink_if_instance)
        if unlink_if_instance_val is not None:
            params["unlinkIfInstance"] = unlink_if_instance_val

        # modify_contents parameters
        if preview_only is not None:
            params["previewOnly"] = preview_only
        if preview_scope is not None:
            params["previewScope"] = preview_scope
        if position is not None:
            position_value, position_error = normalize_vector3(position, "position")
            if position_error:
                return {"success": False, "message": position_error}
            params["position"] = position_value
        if rotation is not None:
            rotation_value, rotation_error = normalize_vector3(rotation, "rotation")
            if rotation_error:
                return {"success": False, "message": rotation_error}
            params["rotation"] = rotation_value
        if scale is not None:
            scale_value, scale_error = normalize_vector3(scale, "scale")
            if scale_error:
                return {"success": False, "message": scale_error}
            params["scale"] = scale_value
        if name is not None:
            params["name"] = name
        if tag is not None:
            params["tag"] = tag
        if layer is not None:
            params["layer"] = layer
        set_active_val = coerce_bool(set_active)
        if set_active_val is not None:
            params["setActive"] = set_active_val
        if parent is not None:
            params["parent"] = parent
        if components_to_add is not None:
            params["componentsToAdd"] = components_to_add
        if components_to_remove is not None:
            params["componentsToRemove"] = components_to_remove
        if component_properties is not None:
            params["componentProperties"] = component_properties
        if create_child is not None:
            # Normalize vector fields within create_child (handles single object or array)
            def normalize_child_params(
                child: Any, index: int | None = None
            ) -> tuple[dict | None, str | None]:
                prefix = f"create_child[{index}]" if index is not None else "create_child"
                if not isinstance(child, dict):
                    return (
                        None,
                        f"{prefix} must be a dict with child properties (name, primitive_type, position, etc.), got {type(child).__name__}",
                    )
                child_params = dict(child)
                if not isinstance(child_params.get("name"), str) or not child_params["name"]:
                    return None, f"{prefix}.name is required."
                for field in (
                    "sourcePrefabPath",
                    "source_prefab_path",
                    "primitiveType",
                    "primitive_type",
                ):
                    if (
                        field in child_params
                        and child_params[field] is not None
                        and not isinstance(child_params[field], str)
                    ):
                        return None, f"{prefix}.{field} must be a string."
                source = child_params.get(
                    "sourcePrefabPath", child_params.get("source_prefab_path")
                )
                primitive = child_params.get("primitiveType", child_params.get("primitive_type"))
                if source and primitive:
                    return (
                        None,
                        f"{prefix}.source_prefab_path and primitive_type are mutually exclusive.",
                    )
                primitive_error = primitive_type_error(primitive, f"{prefix}.primitive_type")
                if primitive_error:
                    return None, primitive_error
                for flag in ("setActive", "set_active"):
                    if flag in child_params:
                        try:
                            coerce_bool(child_params[flag])
                        except ValueError as exc:
                            return None, f"Invalid {prefix}.{flag}: {exc}"
                components = child_params.get(
                    "componentsToAdd", child_params.get("components_to_add")
                )
                if components is not None:
                    if not isinstance(components, list):
                        return None, f"{prefix}.components_to_add must be an array."
                    for item in components:
                        if isinstance(item, str) and item:
                            continue
                        if (
                            isinstance(item, dict)
                            and isinstance(item.get("typeName"), str)
                            and item["typeName"]
                        ):
                            continue
                        return (
                            None,
                            f"{prefix}.components_to_add entries must be strings or objects with typeName.",
                        )
                for vec_field in ("position", "rotation", "scale"):
                    if vec_field in child_params and child_params[vec_field] is not None:
                        vec_val, vec_err = normalize_vector3(
                            child_params[vec_field], f"{prefix}.{vec_field}"
                        )
                        if vec_err:
                            return None, vec_err
                        child_params[vec_field] = vec_val
                return child_params, None

            if isinstance(create_child, list):
                # Array of children
                normalized_children = []
                for i, child in enumerate(create_child):
                    child_params, err = normalize_child_params(child, i)
                    if err:
                        return {"success": False, "message": err}
                    normalized_children.append(child_params)
                params["createChild"] = normalized_children
            else:
                # Single child object
                child_params, err = normalize_child_params(create_child)
                if err:
                    return {"success": False, "message": err}
                params["createChild"] = child_params

        if delete_child is not None:
            params["deleteChild"] = delete_child

        # Send command to Unity
        unity_instance = await get_unity_instance_from_context(ctx)
        try:
            gate = await preflight(
                ctx,
                wait_for_no_compile=True,
                refresh_if_dirty=refresh_if_dirty
                if not preview_only and action in _REFRESH_ACTIONS
                else False,
            )
            if gate is not None:
                return gate.model_dump()
        except Exception as exc:
            return {"success": False, "message": f"Unity preflight check failed: {exc}"}
        response = await send_with_unity_instance(
            async_send_command_with_retry,
            unity_instance,
            capability_command("manage_prefabs"),
            params,
        )

        # Return Unity response directly; ensure success field exists
        # Handle MCPResponse objects (returned on error) by converting to dict
        if hasattr(response, "model_dump"):
            response = response.model_dump()
        if isinstance(response, dict):
            if "success" not in response:
                response["success"] = False
            if response.get("code") == "prefab_preview_limit_exceeded" and unity_instance:
                data = response.get("data")
                follow_up = data.get("follow_up") if isinstance(data, dict) else None
                next_call = follow_up.get("next_call") if isinstance(follow_up, dict) else None
                if isinstance(next_call, dict) and next_call.get("tool") == "prefab_contents":
                    arguments = next_call.get("arguments")
                    if isinstance(arguments, dict):
                        arguments["unity_instance"] = unity_instance
            return response
        return {"success": False, "message": f"Unexpected response type: {type(response).__name__}"}

    except TimeoutError:
        return {
            "success": False,
            "message": "Unity connection timeout. Please check if Unity is running and responsive.",
        }
    except Exception as exc:
        return {"success": False, "message": f"Error managing prefabs: {exc}"}

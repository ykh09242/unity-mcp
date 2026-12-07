---
title: manage_gameobject
sidebar_label: manage_gameobject
description: "Performs CRUD operations on GameObjects."
---

# `manage_gameobject`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `legacy` &nbsp;·&nbsp; **Module:** `services.tools.manage_gameobject`

**Maturity:** `stable` (support status; independent of enabled state, readiness and permissions).

## Description

Performs CRUD operations on GameObjects. Actions: create, modify, delete, duplicate, move_relative, look_at, placement. Placement previews ordered align/distribute positions; apply requires the unchanged preview token. NOT for searching — use the find_gameobjects tool to search by name/tag/layer/component/path. NOT for component management — use the manage_components tool (add/remove/set_property) or mcpforunity://scene/gameobject/{id}/components resource (read).

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `action` | `Literal['create', 'modify', 'delete', 'duplicate', 'move_relative', 'look_at', 'placement'] \| None` | — | Action to perform on GameObject. |
| `target` | `str \| None` | — | GameObject identifier for modify, delete, duplicate, move_relative and look_at. Single-target actions require one match. ambiguous_target returns candidate instanceIDs and hierarchy paths; retry with the intended ID and search_method='by_id'. |
| `search_method` | `Literal['by_id', 'by_name', 'by_path', 'by_tag', 'by_layer', 'by_component'] \| None` | — | How to resolve 'target'. If omitted, Unity infers: instance ID -> by_id, path (contains '/') -> by_path, otherwise by_name. Delete removes all matches, including inactive objects; use by_id with a current instance ID to delete one object. |
| `name` | `str \| None` | — | GameObject name for 'create' (initial name) and 'modify' (rename) actions. |
| `tag` | `str \| None` | — | Tag name - used for both 'create' (initial tag) and 'modify' (change tag) |
| `parent` | `str \| int \| None` | — | Parent name, path or exact integer instance ID for create, modify and duplicate. |
| `position` | `list[float] \| dict[str, float] \| str \| None` | — | Position as [x, y, z] array, {x, y, z} object, or JSON string |
| `rotation` | `list[float] \| dict[str, float] \| str \| None` | — | Rotation as [x, y, z] euler angles array, {x, y, z} object, or JSON string |
| `scale` | `list[float] \| dict[str, float] \| str \| None` | — | Scale as [x, y, z] array, {x, y, z} object, or JSON string |
| `space` | `Literal['local', 'world'] \| None` | — | Position/rotation space; local default. Scale is local only. |
| `world_position_stays` | `bool \| str \| None` | — | Preserve world TRS when parenting; true default. |
| `detach` | `bool \| str \| None` | — | Modify: explicitly remove parent; conflicts with a nonempty parent. |
| `sibling_index` | `int \| None` | — | Zero-based final sibling index, validated before mutation. |
| `targets` | `list[str] \| None` | — | Placement: 2–128 unique selectors in explicit anchor/endpoint order. |
| `placement_mode` | `Literal['align', 'distribute'] \| None` | — | Placement along one axis; align uses first target. |
| `axis` | `Literal['x', 'y', 'z'] \| None` | — | Placement axis; x default. |
| `preview` | `bool \| str \| None` | — | Placement preview defaults true; false applies a validated preview token. |
| `preview_token` | `str \| None` | — | Placement apply: single-use native preview token, expires after five minutes. |
| `components_to_add` | `list[str \| dict[str, Any]] \| dict[str, Any] \| str \| None` | — | List of components to add during 'create' or 'modify'. Each entry is either                                  a plain type name string (e.g. "BoxCollider") or an object                                  {"typeName": "BoxCollider", "properties": {"size": [2, 2, 2]}} that adds the                                  component with initial properties applied in the same call. Mixing both forms                                  in one list is fine. |
| `primitive_type` | `str \| None` | — | Primitive type for 'create' action |
| `save_as_prefab` | `bool \| str \| None` | — | If True, saves the created GameObject as a prefab (accepts true/false or 'true'/'false') |
| `prefab_path` | `str \| None` | — | Path for prefab creation |
| `prefab_folder` | `str \| None` | — | Folder for prefab creation |
| `set_active` | `bool \| str \| None` | — | If True, sets the GameObject active (accepts true/false or 'true'/'false') |
| `layer` | `str \| None` | — | Layer name |
| `is_static` | `bool \| str \| None` | — | Set the GameObject's static flag. true = all StaticEditorFlags, false = none (accepts true/false or 'true'/'false') |
| `components_to_remove` | `list[str] \| str \| None` | — | List of component names to remove |
| `component_properties` | `dict[str, dict[str, Any]] \| str \| None` | — | Dictionary of component names to their properties to set. Works for both                                     'create' (applied to components already present on the new GameObject - add                                     them via components_to_add first) and 'modify'. For example:                                     `{"MyScript": {"otherObject": {"find": "Player", "method": "by_name"}}}` assigns GameObject                                     `{"MyScript": {"playerHealth": {"find": "Player", "component": "HealthComponent"}}}` assigns Component                                     Example set nested property:                                     - Access shared material: `{"MeshRenderer": {"sharedMaterial.color": [1, 0, 0, 1]}}` |
| `new_name` | `str \| None` | — | New name for 'duplicate' (default: SourceName_Copy) or the rename for 'modify'. With an explicit target, modify refuses a name and new_name that differ; when name is the target alias, new_name is the rename. |
| `offset` | `list[float] \| str \| None` | — | Offset from original/reference position as [x, y, z] array (list or JSON string) |
| `reference_object` | `str \| int \| None` | — | Reference name, path or exact integer instance ID for move_relative. |
| `direction` | `Literal['left', 'right', 'up', 'down', 'forward', 'back', 'front', 'backward', 'behind'] \| None` | — | Direction for relative movement (e.g., 'right', 'up', 'forward') |
| `distance` | `float \| None` | — | Distance to move in the specified direction (default: 1.0) |
| `world_space` | `bool \| str \| None` | — | If True (default), use world space directions; if False, use reference object's local directions |
| `look_at_target` | `list[float] \| str \| int \| None` | — | World position [x,y,z] or GameObject name/path/ID to look at (for look_at action). |
| `look_at_up` | `list[float] \| str \| None` | — | Optional up vector [x,y,z] for look_at. Defaults to [0,1,0]. |
| `refresh_if_dirty` | `bool` | — | Set false to skip optional asset refreshes before this command. True preserves the operation's existing refresh policy and permissions. |
| `unity_instance` | `str \| int \| None` | — | Target Unity instance for this call: Name@hash or hash prefix; an integer selects only that exact port over stdio and is rejected over HTTP. Read mcpforunity://instances for available targets. Omit to use the legacy active selection or the sole available instance. |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
### Create a red cube at the world origin

> Create a cube called `RedCube` at (0, 0, 0).

```json
{
  "action": "create",
  "name": "RedCube",
  "primitive_type": "Cube",
  "position": [0, 0, 0]
}
```

Pair with [`manage_material`](../core/manage_material.md) to make it actually red.

### Find a GameObject by name and move it

> Move the `Player` 5 units up.

```json
{
  "action": "modify",
  "target": "Player",
  "search_method": "by_name",
  "position": [0, 5, 0]
}
```

`search_method: by_name` matches the first GameObject whose name equals `Player`. Use `by_path` for `Parent/Child/Leaf` lookups or `by_id` for instance IDs.

### Parent one GameObject under another

> Make `Sword` a child of `Player/RightHand`.

```json
{
  "action": "modify",
  "target": "Sword",
  "search_method": "by_name",
  "parent": "Player/RightHand"
}
```

### Delete every GameObject tagged `Cleanup`

> Delete all objects tagged `Cleanup` in the current scene.

```json
{
  "action": "delete",
  "target": "Cleanup",
  "search_method": "by_tag"
}
```

### Multi-instance routing

> In the `Editor2` instance, duplicate `MainCamera`.

```json
{
  "action": "duplicate",
  "target": "MainCamera",
  "search_method": "by_name",
  "unity_instance": "Editor2"
}
```

See [Multi-Instance Routing](/guides/multi-instance) for the full routing model.
<!-- examples:end -->


---
title: manage_input_actions
sidebar_label: manage_input_actions
description: "Author optional Input System .inputactions assets in idle Edit Mode. capabilities/read are bounded reads; read returns stored GUIDs and a raw source revision."
---

# `manage_input_actions`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `core` &nbsp;·&nbsp; **Module:** `services.tools.manage_input_actions`

**Maturity:** `stable` (support status; independent of enabled state, readiness and permissions).

## Description

Author optional Input System .inputactions assets in idle Edit Mode. capabilities/read are bounded reads; read returns stored GUIDs and a raw source revision. Legacy binding rows can lack IDs. Reads include action options, control schemes and device requirements linked by scheme_index. Follow next_cursor with the same expected_revision. create_asset requires an unoccupied Assets path and existing parent. add_map/add_action/add_binding/set_binding/remove_binding require expected_revision; exact GUID selectors avoid name ambiguity. edit accepts 1..64 ordered commands, validates the final candidate and imports once. Use ref on creation commands and $ref selectors for subsequent commands. Start with create_asset for a new file; existing edits require expected_revision. Commands share the 8 KiB request limit. Simple bindings only; existing composite/control-scheme data and PlayerInput asset linkage are preserved. Edits save/import immediately; configured importer wrapper generation may compile scripts. File-backed Undo/Redo keeps up to 32 edits and 64 MiB of source bytes, retiring oldest groups after publication. It refuses external drift and does not survive domain reload. Asset creation is not Undoable. Does not simulate input, pair devices, enable actions or install packages.

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `action` | `Literal['capabilities', 'read', 'create_asset', 'edit', 'add_map', 'add_action', 'add_binding', 'set_binding', 'remove_binding']` | yes |  |
| `path` | `str \| None` | — |  |
| `expected_revision` | `str \| None` | — |  |
| `map_id` | `str \| None` | — |  |
| `action_id` | `str \| None` | — |  |
| `binding_id` | `str \| None` | — |  |
| `name` | `str \| None` | — |  |
| `action_type` | `Literal['Button', 'Value', 'PassThrough'] \| None` | — |  |
| `expected_control_type` | `str \| None` | — |  |
| `binding_path` | `str \| None` | — |  |
| `groups` | `str \| None` | — |  |
| `interactions` | `str \| None` | — |  |
| `processors` | `str \| None` | — |  |
| `page_size` | `int \| None` | — |  |
| `cursor` | `int \| None` | — |  |
| `commands` | `list[InputActionCommand] \| None` | — |  |
| `unity_instance` | `str \| int \| None` | — | Target Unity instance for this call: Name@hash or hash prefix; an integer selects only that exact port over stdio and is rejected over HTTP. Read mcpforunity://instances for available targets. Omit to use the legacy active selection or the sole available instance. |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
Check Input System support before reading a `.inputactions` asset. Continue with `read` and an asset path when the capability is available.

```json title="MCP arguments"
{
  "action": "capabilities"
}
```
<!-- examples:end -->


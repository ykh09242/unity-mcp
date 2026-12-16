---
title: manage_cinemachine
sidebar_label: manage_cinemachine
description: "Configure Cinemachine brains, tracking, extensions and camera blends."
---

# `manage_cinemachine`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `camera` &nbsp;·&nbsp; **Module:** `services.registry.capability_adapter`

**Maturity:** `stable` (support status; independent of enabled state, readiness and permissions).

## Description

Configure Cinemachine brains, tracking, extensions and camera blends. For force_camera, set_blend and get_brain_status, use properties.brain (camera name, path or ID) when several Brains are active.

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `action` | `Literal['ping', 'ensure_brain', 'get_brain_status', 'set_body', 'set_aim', 'set_noise', 'add_extension', 'remove_extension', 'set_blend', 'force_camera', 'release_override']` | yes | Feature action to perform. |
| `target` | `str \| None` | — | Target camera (name, path, or instance ID). |
| `search_method` | `Literal['by_id', 'by_name', 'by_path'] \| None` | — | How to find target. |
| `properties` | `dict[str, Any] \| str \| None` | — | Action-specific parameters (dict or JSON string). |
| `unity_instance` | `str \| int \| None` | — | Target Unity instance for this call: Name@hash or hash prefix; an integer selects only that exact port over stdio and is rejected over HTTP. Read mcpforunity://instances for available targets. Omit to use the legacy active selection or the sole available instance. |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
Inspect the Cinemachine brain Unity finds in the active scene. The response identifies its GameObject, the active virtual camera, and the current blend state. The scene needs a CinemachineBrain component.

```json title="MCP arguments"
{
  "action": "get_brain_status"
}
```
<!-- examples:end -->


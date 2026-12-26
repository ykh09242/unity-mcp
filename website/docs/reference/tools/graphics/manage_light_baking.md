---
title: manage_light_baking
sidebar_label: manage_light_baking
description: "Control light baking and configure light or reflection probes."
---

# `manage_light_baking`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `graphics` &nbsp;·&nbsp; **Module:** `services.registry.capability_adapter`

**Maturity:** `stable` (support status; independent of enabled state, readiness and permissions).

## Description

Control light baking and configure light or reflection probes.

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `action` | `Literal['bake_start', 'bake_cancel', 'bake_status', 'bake_clear', 'bake_reflection_probe', 'bake_get_settings', 'bake_set_settings', 'bake_create_light_probe_group', 'bake_create_reflection_probe', 'bake_set_probe_positions']` | yes | Feature action to perform. |
| `target` | `str \| None` | — | Target object name or instance ID. |
| `settings` | `dict[str, Any] \| None` | — | Dict of settings (bake/pipeline). |
| `name` | `str \| None` | — | Object name. For volume_create_profile use path only. |
| `position` | `list[float] \| None` | — | Light or reflection probe position [x,y,z]. |
| `grid_size` | `list[int] \| None` | — | Probe grid size [x,y,z]. |
| `spacing` | `float \| None` | — | Probe grid spacing. |
| `size` | `list[float] \| None` | — | Reflection probe size [x,y,z]. |
| `resolution` | `int \| None` | — | Probe resolution. |
| `mode` | `str \| None` | — | Probe mode or debug mode. |
| `hdr` | `bool \| None` | — | HDR for reflection probes. |
| `box_projection` | `bool \| None` | — | Box projection for reflection probes. |
| `positions` | `list[list[float]] \| None` | — | Probe positions array. |
| `async_bake` | `bool \| None` | — | Async bake (default true). |
| `unity_instance` | `str \| int \| None` | — | Target Unity instance for this call: Name@hash or hash prefix; an integer selects only that exact port over stdio and is rejected over HTTP. Read mcpforunity://instances for available targets. Omit to use the legacy active selection or the sole available instance. |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
Read lighting bake settings before deciding whether a probe or lighting change is needed.

```json title="MCP arguments"
{
  "action": "bake_get_settings"
}
```
<!-- examples:end -->


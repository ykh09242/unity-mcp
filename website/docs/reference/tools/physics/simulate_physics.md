---
title: simulate_physics
sidebar_label: simulate_physics
description: "Advance physics by a bounded number of explicit simulation steps."
---

# `simulate_physics`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `physics` &nbsp;·&nbsp; **Module:** `services.registry.capability_adapter`

**Maturity:** `stable` (support status; independent of enabled state, readiness and permissions).

## Description

Advance physics by a bounded number of explicit simulation steps.

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `action` | `Literal['simulate_step']` | yes | Feature action to perform. |
| `dimension` | `str \| None` | — | Physics dimension '3d' or '2d'. validate also supports 'both' (default). |
| `target` | `str \| None` | — | Target GameObject name or instance ID. |
| `search_method` | `str \| None` | — | Search method for target resolution. |
| `steps` | `int \| None` | — | Number of simulation steps (max 100). |
| `step_size` | `float \| None` | — | Step size in seconds. |
| `unity_instance` | `str \| int \| None` | — | Target Unity instance for this call: Name@hash or hash prefix; an integer selects only that exact port over stdio and is rejected over HTTP. Read mcpforunity://instances for available targets. Omit to use the legacy active selection or the sole available instance. |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
Advance 3D physics by one 20-millisecond step in a disposable test scene and read back the test crate's Rigidbody state. `target` limits the reported bodies. The simulation itself advances the physics scene.

```json title="MCP arguments"
{
  "action": "simulate_step",
  "dimension": "3d",
  "target": "Test Crate",
  "search_method": "by_name",
  "steps": 1,
  "step_size": 0.02
}
```
<!-- examples:end -->


---
title: manage_physics_joints
sidebar_label: manage_physics_joints
description: "Add, configure or remove 2D/3D joints."
---

# `manage_physics_joints`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `physics` &nbsp;·&nbsp; **Module:** `services.registry.capability_adapter`

**Maturity:** `stable` (support status; independent of enabled state, readiness and permissions).

## Description

Add, configure or remove 2D/3D joints. Use motor, limits, spring and drive only with configure_joint.

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `action` | `Literal['add_joint', 'configure_joint', 'remove_joint']` | yes | Feature action to perform. |
| `dimension` | `str \| None` | — | Physics dimension '3d' or '2d'. validate also supports 'both' (default). |
| `target` | `str \| None` | — | Target GameObject name or instance ID. |
| `search_method` | `str \| None` | — | Search method for target resolution. |
| `joint_type` | `str \| None` | — | Joint type: fixed, hinge, spring, character, configurable (3D); distance, fixed, friction, hinge, relative, slider, spring, target, wheel (2D). |
| `connected_body` | `str \| None` | — | Connected body target for joints. |
| `motor` | `dict[str, Any] \| None` | — | Motor config: {targetVelocity, force, freeSpin}. |
| `limits` | `dict[str, Any] \| None` | — | Limits config: {min, max, bounciness}. |
| `spring` | `dict[str, Any] \| None` | — | Spring config: {spring, damper, targetPosition}. |
| `drive` | `dict[str, Any] \| None` | — | Drive config for ConfigurableJoint. |
| `properties` | `dict[str, Any] \| None` | — | Direct property dict for joints or materials. |
| `component_index` | `int \| None` | — | Zero-based index to select which component when multiple of the same type exist (e.g., multiple HingeJoints or BoxColliders). If omitted, targets the first instance. |
| `unity_instance` | `str \| int \| None` | — | Target Unity instance for this call: Name@hash or hash prefix; an integer selects only that exact port over stdio and is rejected over HTTP. Read mcpforunity://instances for available targets. Omit to use the legacy active selection or the sole available instance. |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
Add a 3D hinge to `Door` in a test scene and connect it to the Rigidbody on `Door Frame`. Use unique names for existing bodies and inspect the resulting joint before saving.

```json title="MCP arguments"
{
  "action": "add_joint",
  "dimension": "3d",
  "target": "Door",
  "joint_type": "hinge",
  "connected_body": "Door Frame",
  "search_method": "by_name"
}
```
<!-- examples:end -->


---
title: delete_script
sidebar_label: delete_script
description: "Delete a C# script by URI or Assets-relative path."
---

# `delete_script`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `core` &nbsp;·&nbsp; **Module:** `services.tools.manage_script`

**Maturity:** `stable` (support status; independent of enabled state, readiness and permissions).

## Description

Delete a C# script by URI or Assets-relative path.

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `uri` | `str` | yes | Use a literal Assets/... path, file:// URI or the returned mcpforunity://path-v2/... or mcpforunity://path/... URI unchanged. For legacy path/ URIs containing %, use the literal Assets path. |
| `verification` | `Literal['auto', 'off']` | — | Bounded post-delete compile/source observations. |
| `unity_instance` | `str \| int \| None` | — | Target Unity instance for this call: Name@hash or hash prefix; an integer selects only that exact port over stdio and is rejected over HTTP. Read mcpforunity://instances for available targets. Omit to use the legacy active selection or the sole available instance. |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
Remove the disposable `PrototypeProbe.cs` file from the [create_script example](./create_script.md) in the same scratch project. Confirm the exact path and that the script is disposable before calling. Unity may import the change and compile afterward.

```json title="MCP arguments"
{
  "uri": "Assets/Scripts/PrototypeProbe.cs",
  "verification": "off"
}
```
<!-- examples:end -->


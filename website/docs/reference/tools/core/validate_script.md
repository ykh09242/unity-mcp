---
title: validate_script
sidebar_label: validate_script
description: "Validate a C# script and report diagnostics, the effective validation engine, and context limitations."
---

# `validate_script`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `core` &nbsp;·&nbsp; **Module:** `services.tools.manage_script`

**Maturity:** `stable` (support status; independent of enabled state, readiness and permissions).

## Description

Validate a C# script and report diagnostics, the effective validation engine, and context limitations. This does not trigger Unity project compilation.

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `uri` | `str` | yes | Use a literal Assets/... path, file:// URI or the returned mcpforunity://path-v2/... or mcpforunity://path/... URI unchanged. For legacy path/ URIs containing %, use the literal Assets path. |
| `level` | `Literal['basic', 'standard']` | — | basic checks structure; standard adds available compiler syntax and heuristic Unity rules. See returned validation capabilities. |
| `include_diagnostics` | `bool` | — | Include full diagnostics and summary |
| `unity_instance` | `str \| int \| None` | — | Target Unity instance for this call: Name@hash or hash prefix; an integer selects only that exact port over stdio and is rejected over HTTP. Read mcpforunity://instances for available targets. Omit to use the legacy active selection or the sole available instance. |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
Ask the Editor to validate the Harbor fixture's `Assets/BerthProbe.cs` and include diagnostics. For another project, use its script path.

```json title="MCP arguments"
{
  "uri": "Assets/BerthProbe.cs",
  "include_diagnostics": true
}
```
<!-- examples:end -->


---
title: get_sha
sidebar_label: get_sha
description: "Get SHA256 and basic metadata for a Unity C# script without returning file contents."
---

# `get_sha`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `core` &nbsp;·&nbsp; **Module:** `services.tools.manage_script`

**Maturity:** `stable` (support status; independent of enabled state, readiness and permissions).

## Description

Get SHA256 and basic metadata for a Unity C# script without returning file contents. Requires a script path under Assets/ or a script URI.

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `uri` | `str` | yes | Use a literal Assets/... path, file:// URI or the returned mcpforunity://path-v2/... or mcpforunity://path/... URI unchanged. For legacy path/ URIs containing %, use the literal Assets path. |
| `unity_instance` | `str \| int \| None` | — | Target Unity instance for this call: Name@hash or hash prefix; an integer selects only that exact port over stdio and is rejected over HTTP. Read mcpforunity://instances for available targets. Omit to use the legacy active selection or the sole available instance. |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
Read the current SHA-256 and metadata for `Assets/BerthProbe.cs` in the Harbor fixture before preparing a source change.

```json title="MCP arguments"
{
  "uri": "Assets/BerthProbe.cs"
}
```
<!-- examples:end -->


---
title: manage_packages
sidebar_label: manage_packages
description: "Manage Unity packages: query, install, remove, embed, and configure registries."
---

# `manage_packages`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `core` &nbsp;·&nbsp; **Module:** `services.tools.manage_packages`

**Maturity:** `stable` (support status; independent of enabled state, readiness and permissions).

## Description

Manage Unity packages: query, install, remove, embed, and configure registries. Requires Editor consent for manage_packages. The read-only mcpforunity://project/packages resource lists registered versions, with details at /{package_name}.

Mutations require edit+run. Sources must use external Git/UPM authentication; embedded credentials and URL queries other than Git ?path= are rejected.

QUERY (read-only):
- list_packages: Start a Package Manager dependency list request
- search_packages: Search Unity registry by keyword
- get_package_info: Get details about a specific installed package
- ping: Check package manager availability
- status: Poll async job status (job_id required for list/search; optional for add/remove/embed/resolve)

INSTALL/REMOVE:
- add_package: Install a package (name, name@version, git URL, or file: path)
- remove_package: Remove a package (checks dependents; use force=true to override)

REGISTRIES:
- list_registries: List all scoped registries
- add_registry: Add a scoped registry (e.g., OpenUPM)
- remove_registry: Remove a scoped registry

UTILITY:
- embed_package: Copy package to local Packages/ for editing
- resolve_packages: Trigger re-resolution; completion stays unknown (void Unity API).
  Session-only job observations do not prove idleness or safe retry; status never repeats Resolve.

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `action` | `str` | yes | The package action to perform. |
| `package` | `str \| None` | — | Package identifier (name, name@version, git URL, or file: path). |
| `force` | `bool \| None` | — | Force removal even if other packages depend on it. |
| `query` | `str \| None` | — | Search query for search_packages. |
| `job_id` | `str \| None` | — | Job ID for status. Mutations retain identity for 24 hours in the accepting Editor session. After result eviction, status reports job_result_evicted. |
| `name` | `str \| None` | — | Registry name for add_registry/remove_registry. |
| `url` | `str \| None` | — | Registry URL for add_registry. |
| `scopes` | `list[str] \| None` | — | Registry scopes for add_registry. |
| `wait_timeout` | `int` | — | Optional initial job observation, 0..60 seconds. |
| `unity_instance` | `str \| int \| None` | — | Target Unity instance for this call: Name@hash or hash prefix; an integer selects only that exact port over stdio and is rejected over HTTP. Read mcpforunity://instances for available targets. Omit to use the legacy active selection or the sole available instance. |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
Look up the installed Input System package by its package name. This reads package information from the selected project.

```json title="MCP arguments"
{
  "action": "get_package_info",
  "package": "com.unity.inputsystem"
}
```
<!-- examples:end -->


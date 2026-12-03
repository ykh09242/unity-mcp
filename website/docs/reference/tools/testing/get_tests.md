---
title: get_tests
sidebar_label: get_tests
description: "Lists Unity tests without running them."
---

# `get_tests`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `testing` &nbsp;·&nbsp; **Module:** `services.tools.get_tests`

**Maturity:** `stable` (support status; independent of enabled state, readiness and permissions).

## Description

Lists Unity tests without running them. Returns one page with totalCount, nextCursor, hasMore and partial; pass nextCursor as cursor to read further pages. Omit mode to discover both EditMode and PlayMode tests.

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `mode` | `Literal['EditMode', 'PlayMode'] \| None` | — | Filter by test mode; omit to include both modes. |
| `name_pattern` | `str \| None` | — | Case-insensitive substring of the test name or full name (not regex). |
| `page_size` | `int` | — | Maximum tests per page (1..200). |
| `cursor` | `int` | — | Zero-based offset; use the previous nextCursor. |
| `timeout_seconds` | `int` | — | Total discovery observation budget in seconds, including both modes (default 300). |
| `unity_instance` | `str \| int \| None` | — | Target Unity instance for this call: Name@hash or hash prefix; an integer selects only that exact port over stdio and is rejected over HTTP. Read mcpforunity://instances for available targets. Omit to use the legacy active selection or the sole available instance. |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
List the first 25 Edit Mode tests whose name contains `Inventory`.

```json title="MCP arguments"
{
  "mode": "EditMode",
  "name_pattern": "Inventory",
  "page_size": 25
}
```

For the next page, copy `data.nextCursor` and `data.snapshot` from the response. Keep the same Editor, mode and name filter. For example, a first page might return the following values for the next call.

```json title="MCP arguments for the next page"
{
  "mode": "EditMode",
  "name_pattern": "Inventory",
  "page_size": 25,
  "cursor": 25,
  "snapshot": "7c19d58aa41346319bc9646dd7fbcaf5"
}
```

If the response omits `snapshot`, pass just the returned `nextCursor` as `cursor` with the same filters. This requests a fresh discovery at that offset. If a pinned request returns `test_discovery_snapshot_invalid`, restart with the first-page arguments. Stop when `hasMore` is false.
<!-- examples:end -->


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

Lists Unity tests without running them. Returns one page with totalCount, nextCursor, hasMore and partial; pass nextCursor as cursor and any returned snapshot with the same mode and name_pattern. Restart at cursor 0 if the snapshot expires. Omit mode to discover both EditMode and PlayMode tests.

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `mode` | `Literal['EditMode', 'PlayMode'] \| None` | — | Filter by test mode; omit to include both modes. |
| `name_pattern` | `str \| None` | — | Case-insensitive substring of the test name or full name (not regex). |
| `page_size` | `int` | — | Maximum tests per page (1..200). |
| `cursor` | `int` | — | Zero-based offset; use the previous nextCursor. |
| `timeout_seconds` | `int` | — | Total discovery observation budget in seconds, including both modes (default 300). |
| `snapshot` | `str \| None` | — | Snapshot from a previous page for this mode and name_pattern. |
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

A snapshot preserves the first page's total and native discovery order across all pages. With both modes selected, Edit Mode tests come first, followed by Play Mode tests. The Editor can keep four snapshots at once and evicts the oldest when it needs another slot. Each snapshot expires five minutes after creation. Project changes, compilation, play-mode transitions and Editor reloads also invalidate snapshots.

The Editor issues a snapshot for a first page with more matches when the full filtered listing fits within **8,192 rows** and **1,048,576 UTF-16 code units** summed across row values. Older Editors and larger listings can return `nextCursor` without a snapshot. In that case, send the integer cursor with the same filters. This discovers the current list again, so changes between calls can move a case across the page boundary.

If a pinned request returns `test_discovery_snapshot_invalid`, restart at cursor zero to enumerate a new sequence. To inspect the current list from the previous offset, resend that integer cursor and omit `snapshot`. Stop when `hasMore` is false. Resource readers can follow each returned `next_uri` directly.
<!-- examples:end -->


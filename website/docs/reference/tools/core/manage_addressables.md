---
title: manage_addressables
sidebar_label: manage_addressables
description: "Use capabilities without a settings asset for per-action provider availability."
---

# `manage_addressables`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `core` &nbsp;·&nbsp; **Module:** `services.tools.manage_addressables`

**Maturity:** `stable` (support status; independent of enabled state, readiness and permissions).

## Description

Use capabilities without a settings asset for per-action provider availability. Inspect existing optional Addressables settings (groups, explicit entries and raw profiles), run bounded preflight for duplicate addresses/missing references/profile issues, or analyze an existing native build-layout report for duplicated content. Settings actions require compatible installed APIs and stored profile schema 1. Layout reports must declare their Addressables producer and match the installed serialized schema. Content Directory coverage is unsupported: reports whose native schema declares ContentDirectories require an empty array, and nonempty or malformed group ContentDirectoryName values are refused, including managed-reference data. Reads never create settings, evaluate arbitrary static profile properties or start content builds. Guarded set_address/move_entry/set_profile_value preserve existing GUIDs/labels. preview_registration and register_existing add an existing asset by exact asset_path, entry_guid and group_guid. The address defaults to asset_path. Apply against the preview revision. Supply explicit settings_path and exact expected_revision for edits/continuation pages. A receipt-protected prefab workflow previews copying a source prefab and registering its new GUID. Use the same operation_id for create_prefab, register_prefab, prefab_status or cancel_prefab. Inspect entries by group_guid to page membership when a large group omits entry_guids. For bulk reads, open_snapshot freezes one section for 30 minutes on the selected project. Use read_snapshot with the returned next_offset as snapshot_offset, then close_snapshot. Both need the same settings_path, snapshot_id and captured expected_revision. Use live inspect for current state. Frozen pages cannot authorize writes. Up to 1,024 groups, 65,536 explicit entries, 16 Mi characters, 64 MiB snapshot, 32 profiles, 64 variables. Full preflight scans up to 256 entries. Pages hold up to 100 rows or 256 KiB. Native layout files are bounded to16MiB. Action inputs: preview_prefab: accepts only operation_id, settings_path, group_guid, source_prefab, prefab_path. create_prefab: accepts only operation_id. register_prefab: accepts only operation_id. prefab_status: accepts only operation_id. cancel_prefab: accepts only operation_id. reconcile_prefab: accepts only operation_id. replan_prefab: accepts only operation_id, previous_operation_id, expected_observation.

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `action` | `str` | yes | Addressables action. |
| `settings_path` | `str \| None` | — |  |
| `section` | `str \| None` | — |  |
| `page_number` | `int` | — |  |
| `page_size` | `int` | — | Maximum requested rows (1–100). Snapshot responses can be shorter to fit the byte limit. |
| `expected_revision` | `str \| None` | — |  |
| `entry_guid` | `str \| None` | — |  |
| `group_guid` | `str \| None` | — |  |
| `address` | `str \| None` | — |  |
| `profile_id` | `str \| None` | — |  |
| `variable_name` | `str \| None` | — |  |
| `value` | `str \| None` | — |  |
| `layout_path` | `str \| None` | — |  |
| `include_preflight` | `bool \| None` | — |  |
| `operation_id` | `str \| None` | — |  |
| `source_prefab` | `str \| None` | — |  |
| `prefab_path` | `str \| None` | — |  |
| `previous_operation_id` | `str \| None` | — |  |
| `expected_observation` | `str \| None` | — |  |
| `asset_path` | `str \| None` | — |  |
| `snapshot_id` | `str \| None` | — | Opaque ID returned by open_snapshot. |
| `snapshot_offset` | `int \| None` | — | Zero-based position. Follow next_offset, including after a short page. |
| `unity_instance` | `str \| int \| None` | — | Target Unity instance for this call: Name@hash or hash prefix; an integer selects only that exact port over stdio and is rejected over HTTP. Read mcpforunity://instances for available targets. Omit to use the legacy active selection or the sole available instance. |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
Check the installed Addressables provider's per-action availability before looking up a settings asset or planning edits.

```json title="MCP arguments"
{
  "action": "capabilities"
}
```
<!-- examples:end -->


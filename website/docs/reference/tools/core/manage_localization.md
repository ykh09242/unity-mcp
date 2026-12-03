---
title: manage_localization
sidebar_label: manage_localization
description: "Inspect optional Unity Localization locale/table identities, shared keys, missing translations, static Smart String selectors and asset GUID references."
---

# `manage_localization`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `core` &nbsp;·&nbsp; **Module:** `services.tools.manage_localization`

**Maturity:** `stable` (support status; independent of enabled state, readiness and permissions).

## Description

Inspect optional Unity Localization locale/table identities, shared keys, missing translations, static Smart String selectors and asset GUID references. No runtime formatting, loading or locale activation. inspect requires 1..256 explicit table_paths. For one large table, supply limit (1..4096) or offset. Each page covers shared keys in serialized order and then orphan entries by ID, with findings for those positions. Pages fit 1 MiB. Continue with data.next_offset and expected_revision=data.revision until next_offset is null. argument_names is the caller's available root-selector inventory, not proof of custom formatter or runtime variable behavior. list_locales/list_tables use optional exact paths or bounded Assets discovery. set_string_entry uses key_id for shared keys or key_name for early name-only tables. capabilities reports the native identity, Smart String support and fallback limit. Omit is_smart to preserve it. set_fallbacks replaces explicit fallbacks, refusing cycles. String/fallback writes require the inspected asset revision. For modern asset tables, preview_asset_entry binds a key, main/subasset, Addressables settings and existing group. Pass its data.revision to set_asset_entry. This adds the locale label and any needed registration/type metadata, preserves prior registrations and labels, and saves affected assets. External process races are not excluded.

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `action` | `Literal['capabilities', 'list_locales', 'list_tables', 'inspect', 'set_string_entry', 'preview_asset_entry', 'set_asset_entry', 'set_fallbacks']` | yes | Explicit read or correction action. |
| `paths` | `list[str] \| None` | — | Optional exact asset paths for discovery. |
| `table_paths` | `list[str] \| None` | — | Explicit tables to inspect, at most 256. |
| `table_path` | `str \| None` | — | Exact table asset for correction. |
| `locale_path` | `str \| None` | — | Exact Locale asset for fallback correction. |
| `key_id` | `str \| None` | — | Existing positive Int64 shared key ID as a decimal string. |
| `value` | `str \| None` | — | New string value, including an explicit empty value. |
| `is_smart` | `bool \| None` | — | Explicit Smart String flag; omit to preserve. |
| `asset_path` | `str \| None` | — | Exact persistent localized asset path. |
| `argument_names` | `list[str] \| None` | — | Available root selectors for static smart diagnostics. |
| `fallback_locale_paths` | `list[str] \| None` | — | Ordered fallbacks; explicit empty list clears fallback metadata only. |
| `expected_revision` | `str \| None` | — | Asset revision for correction, or data.revision for an inspection page. |
| `offset` | `int \| None` | — | Page offset. |
| `limit` | `int \| None` | — | Page size, 1..100 for discovery or 1..4096 for one-table inspection. Default 50 in paged mode. |
| `key_name` | `str \| None` | — | Exact existing key in a name-only string table. |
| `settings_path` | `str \| None` | — | Active Addressables settings asset. |
| `group_guid` | `str \| None` | — | Existing destination group GUID. |
| `subasset_local_id` | `str \| None` | — | Exact signed local file ID for a uniquely named subasset; omit for the main asset. |
| `unity_instance` | `str \| int \| None` | — | Target Unity instance for this call: Name@hash or hash prefix; an integer selects only that exact port over stdio and is rejected over HTTP. Read mcpforunity://instances for available targets. Omit to use the legacy active selection or the sole available instance. |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
List localization locales in a bounded page before choosing a table or editing a locale-specific entry.

```json title="MCP arguments"
{
  "action": "list_locales",
  "limit": 20
}
```
<!-- examples:end -->


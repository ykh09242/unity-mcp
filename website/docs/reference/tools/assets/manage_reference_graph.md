---
title: manage_reference_graph
sidebar_label: manage_reference_graph
description: "Maintain an automatic asset/code/external-config reference graph for the selected Unity instance and authenticated user."
---

# `manage_reference_graph`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `assets` &nbsp;·&nbsp; **Module:** `services.tools.manage_reference_graph`

**Maturity:** `stable` (support status; independent of enabled state, readiness and permissions).

## Description

Maintain an automatic asset/code/external-config reference graph for the selected Unity instance and authenticated user. No extra database installation. sync starts/resumes background work; poll status for progress. query uses node='asset:<guid>', direction='incoming' or 'outgoing', limit and returned cursor. query cursors are bounded to 1024 characters; physical cleanup of retired edges can require restarting the query even when its graph revision is unchanged. diagnostics uses node, limit and returned cursor; legacy offset continuation also requires revision. explain {id} returns evidence for an edge. impact {node,direction?,limit?,cursor?,max_depth?} traverses reachable evidence with disk-backed cycle detection. path {node,target,direction?,limit?,cursor?} finds a shortest evidence path, returning its edges in target-to-start order; path_found=null means searching, false means unreachable. snapshot {name?,limit?,cursor?,include_local_references?} captures a graph revision; continue until its state is ready. Set include_local_references=true on both captures to compare same-asset Unity YAML fileID references. snapshots {after?,limit?} lists saved IDs, names and revisions; pass next_after as after until null. diff {before,after,limit?,cursor?,comparison?} compares snapshot IDs. The default comparison='evidence' compares recorded evidence. On new full snapshots, comparison='logical' compares anchored Unity YAML fields by source object, field path and target, retaining evidence comparison for other rows. Each page reauthorizes historical evidence. An empty page is not completion when next_cursor is present. Follow cursors to null for a complete result; stop earlier when the requested scope is answered. release_query {id} releases a query_id; delete_snapshot {id} removes only a captured snapshot. Keep first-page options on continuation. For a verified first page, query/diagnostics/explain/impact/path/snapshot accept consistency='checked' to synchronize and rehash external inputs; ordinary cached pages expose provider verification timestamps. A cached query with graph_status.admission_pending or catalog_pending is incomplete; partial_static means only verified Unity dependencies are shown. Retry after progress. Outgoing impact and diagnostics accept commit (full Git object ID) to capture before/after native asset, metadata and import evidence for up to 32 asset nodes per page. For imports_required, use manage_asset import on the named assets to capture a witnessed import, synchronize, then restart the traversal. Supply commit on every retained page. Checked requests can ask for a retry while collection is busy. Code, Addressables and wrapper analysis is conservative: possible/unresolved evidence never proves an asset safe to delete. Sources require explicit read-only root and include patterns; remote paths belong to the server and require its operator's grant. Authored changes use id and expected_version from the corresponding list action. declarations {limit,after?} pages active and deleted items; pass next_after as after until null. declare also needs owner and edge {target,kind}; set_rule and enabled sources require config. Omitting set_policy config applies the default policy. watch needs enabled. Source config: {root,include,exclude?,mappings?,git_revision?,adapter?}; adapter defaults to {name:'json-csv',version:1}; mapping {field,scheme,prefix?,suffix?,values?}. Rule config: {call,argument,scheme,mode?,prefix?,suffix?}; {enabled:false} disables a rule. Policy config: {exclude:[relative patterns],respect_gitignore?:true}; root and nested .gitignore rules apply by default, independently of Git tracked state. sync {force:true} rehashes external inputs. rebuild retains authored declarations and grants. Normal domain reload retains scope; a new Editor process has a separate graph. Mutation batches: begin_mutation {paths} captures incident evidence before writes; add_mutation_targets {id,paths} appends target pages before dispatch. These actions also accept guids instead of paths for assets in the synchronized inventory. finish_mutation {id,outcome:'accepted'|'failed'|'unknown'} seals caller-reported outcomes. await_mutation {id,wait_seconds?} waits for imported evidence without a total job deadline, returning pending early if collection needs the Editor operation; mutation_diff {id,limit?,cursor?} pages direct incident changes after synchronization. release_mutation {id} releases private receipt state. A synchronized receipt is not proof that an uncertain mutation succeeded; concurrent changes can contribute to its delta. Runtime evidence is opt-in: runtime_start {} (or {id} to recover a start) returns a capture ID; runtime_poll {id,limit?} ingests one native page, runtime_stop {id} ends observation. If capture.state is finishing, continue runtime_poll until it settles; has_more only describes persisted pages. runtime_events {id,after?,limit?} and runtime_handles {id,after?,limit?} page historical loads and acquired/released tokens. runtime_status {id} is cached; runtime_sessions {after?,limit?} lists this scope's captures. runtime_release {id} stops and removes only that capture. Wrappers must explicitly call the bundled ReferenceGraphRuntime hooks. Runtime events do not prove a resource unused or a retained handle leaked. overview reports scoped storage, cache presence, jobs and retention. retry resumes failed collection. export_config {kind:'rule'|'source'|'policy',after?,limit?} returns portable authored items in pages; pages are not an atomic snapshot. import_config {kind,id?,config,expected_version,enabled?,reauthorize?} imports one item with destination CAS; sources require reauthorize=true and current operator access. cleanup {before:<Unix timestamp>,limit?} removes completed query scratch older than before and abandoned staging in batches; repeat while more. It preserves active jobs, snapshots, captures, receipts and authored state, and clears memory caches only when idle. SQLite pages remain reusable.

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `action` | `Literal['overview', 'retry', 'export_config', 'import_config', 'cleanup', 'status', 'sync', 'query', 'diagnostics', 'explain', 'impact', 'path', 'snapshot', 'snapshots', 'diff', 'release_query', 'delete_snapshot', 'begin_mutation', 'add_mutation_targets', 'finish_mutation', 'await_mutation', 'mutation_diff', 'release_mutation', 'runtime_sessions', 'runtime_start', 'runtime_poll', 'runtime_status', 'runtime_stop', 'runtime_events', 'runtime_handles', 'runtime_release', 'declarations', 'declare', 'remove_declaration', 'sources', 'set_source', 'rules', 'set_rule', 'policy', 'set_policy', 'rebuild', 'watch']` | yes |  |
| `options` | `dict[str, Any] \| None` | — | Only the selected action's documented fields; identity and database paths cannot be supplied. |
| `unity_instance` | `str \| int \| None` | — | Target Unity instance for this call: Name@hash or hash prefix; an integer selects only that exact port over stdio and is rejected over HTTP. Read mcpforunity://instances for available targets. Omit to use the legacy active selection or the sole available instance. |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
Inspect the graph overview before querying references. Use it to see whether the selected project has graph data to query.

```json title="MCP arguments"
{
  "action": "overview"
}
```
<!-- examples:end -->


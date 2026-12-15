# Reference graph exploration

The `manage_reference_graph` tool exposes explainable graph exploration within the
authenticated user's selected Editor/project scope. SQLite stores traversal queues
and snapshots in that same private graph database. No additional package is needed.

| Action | Options | Result |
| --- | --- | --- |
| `explain` | `id`, `consistency?` | One recorded edge with provider, source path/line, reason, confidence, target identity and available generation-matched provenance. |
| `impact` | `node`, `direction?`, `limit?`, `cursor?`, `max_depth?`, `consistency?` | Reachable incoming or outgoing evidence. Each node expands once; distinct edges and multiple routes remain visible. `via` identifies the first discovery parent edge. |
| `path` | `node`, `target`, `node_file_id?`, `target_file_id?`, `direction?`, `limit?`, `cursor?`, `consistency?` | A shortest path in edge count using breadth-first search. `path_found` is null while searching, true when found, or false when exhausted. |
| `snapshot` | `name?`, `limit?`, `cursor?`, `consistency?`, `include_local_references?` | Copy one graph revision into a named snapshot. Continue until `snapshot.state` is `ready` and use its `id` for comparison. |
| `snapshots` | `after?`, `limit?` | List saved user snapshots by ID, including name, revision and creation time. Pass `next_after` as `after` until null. Duplicate names have distinct IDs. Reconnect to the same scope to recover an ID for diff or deletion. |
| `diff` | `before`, `after`, `limit?`, `cursor?`, `comparison?` | Added, removed and modified evidence between two ready snapshot IDs, including old and new provenance. |
| `release_query` | `id` | Invalidate a `query_id` and its cursors immediately and queue its scratch rows for cleanup. Discard an incomplete snapshot. Ready snapshots are preserved. |
| `delete_snapshot` | `id` | Delete that scope's captured snapshot and associated query data. Authored declarations and automatic graph inputs are preserved. |

These operations require read permission. They modify only private derived query
state, not Unity assets, authored declarations or external files. An ID or cursor
from another user, Editor or project cannot select that scope.

## Continuation and large workloads

Live queries and status responses include `data.graph_status.hint` while collection is
pending, in progress, waiting for the Editor, or reporting an error. A page can already
contain references, or be empty, before indexing finishes. Run a fresh query after
collection completes. Completed collection omits the hint even when the result has
another page or an external source uses cached verification.

During collection, the first page of a cached outgoing query can bring an
admitted, pending asset forward. The response contains the available evidence
while the worker processes the request. Query the node again to see newly
collected direct dependencies. Repeated requests for one GUID share a place in the bounded
queue, and the collector continues its ordinary scan between requested assets.
Incoming queries can gain references as other owners are collected. An older
Editor continues its ordinary inventory scan. If several MCP servers use the
same graph database, upgrade them together so each server coordinates policy
changes with a requested asset read on the others.

Page size defaults to 100 and accepts 1 through 1,000. This is a response/work page,
not a total graph, result, memory or elapsed-time limit. Omit `max_depth` for all
reachable nodes. Follow `next_cursor` until null even when a page has no edges or
changes: a traversal can be processing leaves, a path can still be searching, and
a diff can be comparing unchanged rows. `diff.compared` counts candidates inspected
on the current page; unchanged large snapshots do not require a whole-graph scan
for the first page.

Direct queries, traversal adjacency pages and snapshot captures budget raw edge
candidates before source/admission/exclusion filtering. An excluded manual edge
therefore consumes work without appearing in the response. Such a page can be empty
and still have `next_cursor`; continue until it is null. Rejected candidates advance
the same revision-bound anchor as admitted evidence. Oversized admitted evidence
still fails explicitly, while excluded evidence payloads are not materialized into
Python. See the [bounded-work measurements](reference-graph-bounded-work.md).

Direct `query` cursors are at most 1024 characters, including when authored edge
IDs are long. They retain a compact physical-row anchor and a persisted reclamation
generation instead of copying an arbitrarily long ordering key. When cleanup
physically removes retired edges, it atomically advances that generation. A later
page can therefore return `reference_graph_changed` and require restarting from
the first page even though the semantic graph revision is unchanged. Reopening
the server preserves this check. Restarting returns the complete currently visible
result; callers must discard the earlier partial accumulation rather than append
the restarted result. This is explicit invalidation, not transparent continuation.
Legacy stable-key cursors remain accepted, and legacy physical-row cursors retain
their row/digest checks. Snapshot/traversal ordering keys and immutable snapshot
comparison cursors retain their existing behavior.

Hidden retired rows consume candidate work but no visible response-byte allowance.
SQL still suppresses genuinely oversized projections before they enter Python,
and those rows fail explicitly rather than being mistaken for hidden evidence.

Cancellation signals the producer's SQLite progress callback and drains its physical
thread before releasing ownership. The callback composes with storage accounting;
rollback and commit recovery retain their existing transaction guarantees. SQLite
lock acquisition can still wait for its configured busy timeout.

Repeat the original options on continuation, except use `consistency='checked'`
only on the first page and then omit it. Traversal and snapshot cursors require the
same graph revision; changes cause an explicit restart error rather than a mixed
snapshot. They survive server restart. Each job retains its latest page to replay
a lost-response retry; an older cursor cannot rewind an advanced job. Continue one
cursor sequentially. When `next_cursor` is null and the terminal page has been
received, call `release_query` with its `query_id`. Release makes the receipt and
continuation unavailable immediately and queues traversal scratch for reclamation.
Call `cleanup` with a Unix timestamp in `before` and an optional `limit`. Repeat
with the same options until `more` is false. Cleanup deletes scratch rows from
released jobs in batches and also removes eligible completed, abandoned or stale
jobs last used before the cutoff. Freed pages stay in the database file for SQLite
to reuse. Active traversals on the current graph revision remain continuable.

Path query schema version 6 maintains proof count and last sequence in the same
transaction as proof insertion and page progress. Its one-time migration backfills
existing jobs from retained proof rows; rollback preserves the previous schema and
job state. Duplicate evidence does not increment the counters. These counters only
avoid repeated SQL aggregation: every proof batch still rechecks current scope,
revision, source and permission boundaries, including during replay.

Shortest path edges are returned in **target-to-start** order to avoid materializing
an arbitrarily deep path in memory. Reverse the accumulated path, or order its
edges by ascending `depth`, for a start-to-target display. A tie chooses the first
edge in deterministic ID order. This is an asset/evidence path through the recorded
graph; wrapper call labels are retained as evidence, not invented call-stack nodes.

The default `path_scope` is `asset`. To request an object path, use
`asset:<GUID>` for each endpoint and supply both `node_file_id` and
`target_file_id` as nonzero signed 64-bit decimal strings. In the Editor's
Path view, enable **Match object file IDs**. The selected assets supply their
file IDs, and either ID can be edited to select an object inside a saved asset.
Object paths follow anchored serialized object references and same-asset local
references. Every intermediate hop must match both GUID and file ID.
`path_scope: "object"` identifies these results. `asset_only_evidence_seen`
records whether the search encountered evidence without a usable pair of
object identities through the current page. Such records do not connect objects.

## Freshness and authorization

`consistency='checked'` synchronizes native evidence and rehashes approved external
inputs before starting. Cached exploration exposes the normal provider freshness
status and may contain stale or incomplete static evidence. A ready snapshot means
its database revision was copied completely; it does not establish whole-program
coverage or independently prove filesystem freshness. An unreachable target means
no path in that captured graph, never proof that an asset can safely be deleted.

External source version and operator root authorization are checked for every
participating provider, including zero-result pages. Every historical comparison
candidate, including unchanged rows, requires current read access to its original file path. A
revoked or changed grant, inaccessible/deleted original file, or replaced scope
fails closed. File content may legitimately differ from the captured version;
historical comparisons do not reread it or pretend the historical hash is current.
The response explicitly reports `historical=true` and `graph_status.current=false`.

For manual declarations both external endpoints must still be known, enabled,
permitted by collection policy and readable. This applies to owners and targets
in both logical and evidence comparisons, even if there are no generated edges.
An unavailable endpoint blocks the comparison and leaves the declaration intact.
Providers added after both snapshots do not expand the historical version list.

Snapshots preserve stable authored edge IDs so edits appear as `modified`.
Generated identity includes its evidence payload, so an altered generated relation
can appear as a removal and addition. Provenance or node-state changes with the
same identity appear as modifications. Code analysis now publishes a compact build
context and analysis fingerprint atomically with its edge generation. Older
evidence without that metadata remains explicitly absent until its next analysis;
the tool does not attach today's build context to an older edge. Published source
paths remain attached to their evidence generation. For stale legacy evidence
without a captured path, `source_path` is empty and `source_path_origin` reports
`unavailable`; `current_source_path` separately reports the owner's current location.

For a scene or prefab reserialization, pass `comparison: "logical"` on each
diff page. For anchored Unity YAML the comparison uses the source asset and
object local file ID, the field's JSON Pointer (including sequence indices),
the target GUID/fileID and any Addressable subobject identity. Moving a field
to another line preserves the logical reference. Changing its target produces
a removal and an addition. Each logical change includes its occurrence count
and a representative original evidence row. Other providers and YAML references
without a known source object or field path use evidence comparison and are
marked `comparison: "evidence"`. Old snapshots remain available with the
default evidence comparison. Logical comparison requires two full snapshots
captured with logical indexing support.

To capture references between objects in the same scene or asset, set
`include_local_references` to `true` on both snapshots and their continuation
pages. Each `serialized_local_reference` records the owning asset, source and
target file IDs, field path and evidence line from saved Unity YAML. Clearing a
field removes that reference. A zero file ID represents a null reference.
The default capture and asset dependency traversal omit these rows.

## Reproducible scale check

`tools/experiments/reference_graph_queries.py --scratch <owned-directory> --count 50000`
creates synthetic scope-owned data, captures two snapshots, measures the first
unchanged comparison page, and traverses every fanout edge through continuation.
It checks complete counts, releases the finished traversal and runs cleanup to
verify scratch row reclamation. The reported Python traced peak excludes SQLite
native memory. SQLite VM instruction counts measure bounded query work separately
from disk latency.

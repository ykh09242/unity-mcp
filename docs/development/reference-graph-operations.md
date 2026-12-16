# Reference graph operations

Open the **Unity MCP** window, then **References**. The panel uses the configured
HTTP connection and its existing local launch token or remote API key. It never
selects a user or database directly. A remote account sees only its authenticated
scope; the server also verifies the actual Editor process and project identity
before creating or opening a graph. Stdio users can use the same operations through
`manage_reference_graph`; the Editor panel requires an HTTP connection.

**Refresh status** shows the opaque account fingerprint, Editor/project identity, native
progress, individual provider freshness/errors, retained job counts and SQLite
allocated/reusable bytes. The storage figure excludes WAL sidecars. Memory reports
whether rebuildable caches are present; it is not a heap-byte measurement. Cached
external evidence is never presented as a freshly verified scan.

**Retry collection** clears collection backoff and wakes the existing worker.
Large graph jobs have no new total deadline. Refresh is explicit: the panel does
not repeatedly count the database or start a second indexing loop. Hiding or
closing the panel stops its visible wait. Server work or a configuration change
may already have completed. Refresh before retrying a write.
Connection/account changes invalidate displayed state and transfer fields.

**Next page** keeps the current results and cursor after a temporary connection
or service failure. Retry it to request the same page. A changed graph revision
or scope requires a new exploration.

Switching tabs keeps an open impact or path traversal. Closing the window
releases its own query handle. If the release fails, **Refresh status** in the
same Editor session retries one pending release for the verified connection and
graph scope. A stopped first-page request can still receive its handle for up
to 15 seconds and release it without displaying the discarded page. If the
first response is lost before the Editor receives the handle, the Editor has
no query ID to release.

## Configuration transfer

**Collection policy** applies `.gitignore` by default and accepts additional
graph-only exclusions. See [Reference graph exclusions](reference-graph-exclusions.md)
for matching rules, external-source boundaries and existing-data behavior.

Select a kind (`rule`, `source` or `policy`), read the first page and continue with
**Next page**. **Copy page** copies only documented configuration fields,
item IDs and versions, without credentials or operator grants. Pages are per-item
observations, not an atomic configuration snapshot. Configuration values and
approved folder paths are still private project information.

Select an item to populate its config and destination version, or paste a config
and supply an explicit ID. Import updates one item using compare-and-swap: read
the destination version first; version 0 means create. An exported source version
does not authorize overwriting a destination. A stale version returns a conflict.
Saving an enabled source checks the current operator grant each time. Saving
the same settings and enabled state returns its existing version and preserves
collected evidence and its watcher. A changed grant retires the previous evidence.

Sources require the **Approve this source's read access for this account** checkbox. Enable
the source only when its root/include/exclude/mappings are appropriate for the
destination. Remote paths belong to the server, and enabling them additionally
requires its operator's current per-user external-root grant. Import never copies
another account's authorization. Existing authored declarations remain managed
through the declaration actions; transfer does not replace or delete them.

The equivalent MCP actions are:

```json
{"action":"export_config","options":{"kind":"rule","limit":100}}
{"action":"import_config","options":{"kind":"rule","id":"loader","expected_version":0,"config":{"call":"Loader.Load","argument":0,"scheme":"resources"}}}
```

Continue exports with `next_after`. There is no total item count limit. The same
version checks and source authorization apply after a server restart.

## Maintenance and retention

**Clear eligible history** cleans completed query scratch and unclaimed automatic
mutation receipts with a known tool response older than one day, plus abandoned
staging. The response includes `automatic_receipts_removed`. Each click has a bounded row budget. A large
completed traversal is removed over multiple calls. Repeat while the response's
`more` value is true. MCP callers may choose `before` (Unix time) and a `limit` of
1–1000 per batch. These are work-per-call bounds, not total workload limits.

Cleanup also drains durable reclamation queued by explicit query, snapshot and
runtime-capture release, and by snapshot deduplication. Retirement and shared
snapshot alias changes happen before physical deletion; the queue resumes after
reopening. Its evidence deletions share the per-call row budget and are included
in `query_scratch_rows_removed` for response compatibility.

Deleting retired live-edge backing advances a separate persisted reclamation
generation. Direct `query` cursors can require an explicit restart even at the
same semantic revision; see the [1024-character cursor contract](reference-graph-queries.md).

Use `list_mutations` with optional `limit` (1–100) and `after` (the previous
`next_after`) to inspect receipts. The list is ordered by ID and can change
between calls. Waiting or requesting a diff claims an automatic receipt until
explicit release, including across a restart. Open receipts, uncertain outcomes,
claimed and explicit receipts, unfinished queries, active worker staging, retained snapshots,
unreleased runtime captures, live graph evidence, rules, grants, policies and
declarations are preserved.
Memory caches are cleared only while their reconciler is idle. SQLite pages become
reusable; cleanup does not run a blocking VACUUM or promise an immediate smaller
file. Historical snapshots/captures/receipts retain their explicit release actions.

The authenticated `/api/reference-graph` facade exposes only these panel actions.
It uses the existing local/remote authentication middleware, operation permissions
and credential lifetime, rejects browser-origin local requests, and rejects extra
identity fields. The Editor client refuses redirects and unsafe configured URLs;
credentials are never included in graph configuration or displayed errors.

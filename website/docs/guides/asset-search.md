# Asset search metadata and reusable pages

Existing `manage_asset(action="search")` calls retain their current behavior. They return live
instance IDs by loading objects on the requested page, even when `generate_preview=false`.
Previews remain optional. Existing page limits, ordering, date filtering and CLI defaults are unchanged.

Opt into metadata and reusable pages with `metadata_only=true`:

```python
manage_asset(action="search", path="Assets/Characters", filter_type="Prefab",
             metadata_only=True, page_size=25, page_number=1)
```

The first response includes `data.searchSnapshot`, `snapshotContractVersion=1`, `expiresAtUtc`
and `hasMore`. To request another page, repeat the same effective query, folder scope, type filter,
UTC date cutoff and page size, then pass that token as `search_snapshot` with a new `page_number`.
Repeating a page returns the same captured rows. A continuation does not repeat `FindAssets` or
the file-date scan. It is a captured view, rather than a live asset listing.

Metadata rows include the normal path, GUID, main asset type, names, folder flag and UTC write time.
They explicitly report `metadataOnly=true`, `instanceIDAvailable=false` and `instanceID=0`, with empty
preview fields. This path makes no explicit object-load or AssetPreview calls. Unity's type-query
API does not promise that the engine performs no internal loading or object instantiation. Preview
generation cannot be combined with metadata search.

The CLI provides the same opt-in:

```sh
unity-mcp asset search "t:Prefab" --path Assets/Characters --metadata-only --limit 25
unity-mcp asset search "t:Prefab" --path Assets/Characters --metadata-only --limit 25 --page 2 --search-snapshot TOKEN
```

The native action is versioned as `search_metadata_v1` on `manage_asset`. An older Editor plugin
refuses this action; the server and CLI return that refusal without falling back to loading search.

Snapshots belong to the current Editor domain.

| Limit | Value |
| --- | ---: |
| Snapshots per Editor domain | 4 |
| Matching rows per snapshot | 250,000 |
| Aggregate UTF-8 payload | 64 MiB |
| Characters per string | 4,096 |
| Serialized bytes per row | 64 KiB |
| Lifetime from search start | 1,800 seconds |

The payload budget includes the rows and keys currently being collected. Unity also allocates
the initial `FindAssets` GUID array and transient serialization buffers. Narrow the search to a
folder or asset type to reduce that work. Reads keep their original monotonic expiry deadline.
The least recently used snapshot can be evicted earlier to make room.

An observed import, reimport, move, deletion or domain reload discards snapshots. An asset edit
also invalidates them when it reaches a write that can change the captured data, including a
setter that throws after starting the write. An existing-folder no-op and a missing-target
rejection before a write preserve the token. External filesystem changes are observed when
Unity refreshes and imports them.

Expired, evicted, invalidated or other-session tokens return `stale_search_snapshot`; start an
explicit new metadata search. Changed query semantics return `search_snapshot_query_mismatch`.
Malformed tokens return `invalid_search_snapshot`. `search_snapshot_limit_exceeded` asks you to
narrow the query; results are never silently truncated. Invalid continuations do not rebuild a
snapshot or fall back to legacy search. No performance improvement or initial-query heap bound
is advertised without measurement.

The API qualification follows Unity's [2021.3 type query](https://docs.unity3d.com/2021.3/Documentation/ScriptReference/AssetDatabase.GetMainAssetTypeAtPath.html),
[6000.0 type query](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/AssetDatabase.GetMainAssetTypeAtPath.html),
[post-import callback](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/AssetPostprocessor.OnPostprocessAllAssets.html)
and [FindAssets array result](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/AssetDatabase.FindAssets.html) documentation.

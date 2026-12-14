# Large Addressables catalogs and source reads

Measured on December 14, 2026 in isolated Windows EditMode projects with Unity 6000.0.69f1 and Addressables 1.21.17. The tool's earlier 4,096-entry ceiling was a local inspection budget. It applied to every settings capture, including the first page of a read. It said nothing about how many assets Unity can build.

## Choosing an operation

1. Inspect `section=groups` on the desired settings asset. Keep the returned revision. A group with more than 4,096 explicit members returns `entry_count` and `entry_guids_omitted=true`. Smaller groups keep inline membership. If a page of several groups is too large, decrease `page_size`.
2. For a large group, inspect `section=entries` with its exact `group_guid`, `expected_revision` and a page size up to 100. Follow `has_more`. Check the revision on every page and restart if it changes. An empty group and an unknown group have different outcomes. A missing group is an error.
3. For an edit, use the selected entry's GUID and the inspected revision. Request `include_preflight=true` to inspect the affected entry. Check `verification.complete`, `findings` and `observed_values.reference_gaps` before drawing conclusions. A scoped result only describes the edited entry. A full preflight remains limited to 256 non-built-in explicit entries because it loads assets and walks their serialized properties.

The budgets apply independently.

| Resource | Guard and consequence |
| --- | --- |
| Explicit settings | 65,536 entries across 1,024 groups. An existing entry may still be edited at capacity. A new entry requires a free slot. |
| Metadata | 16,777,216 counted UTF-16 code units and 64 MiB of canonical UTF-8 snapshot data. Long paths, labels and addresses can exhaust a budget first. Label limits remain 64 per entry and 256 in settings. |
| Group evidence | The prefab workflow guards up to 64 MiB including group metadata. It reserves 16 KiB before adding an entry. The localization path also reserves growth for changes to a group. Other assets retain their separate budgets. A provider or callback can still change a file unexpectedly. Inspect uncertain saves before retrying. |
| Folder expansion | 1,024 folder entries and 131,072 filesystem observations, including metadata. Admission fails on an incomplete key set. A project with mostly implicit entries can hit this limit independently. |
| Response | 100 rows and 256 KiB. Paged membership limits the response size. Every independent live request still captures the settings. |

## Bulk traversal with a frozen snapshot

For a few rows use live `inspect`. For a complete list, select an explicit Unity project and check `capabilities` for all three snapshot actions. A server and Editor with this feature are both required. If the Editor lacks it, use the existing live pages and restart on a revision mismatch. A snapshot captures one section from a single settings observation. It cannot run preflight, build content or change assets.

1. Call `manage_addressables` with `action=open_snapshot`, `settings_path` and optionally `section` (`entries` by default, `groups`, or `profiles`). A `group_guid` selects a single group's entries. An optional `expected_revision` checks the live capture before retention. The response already contains the first page.
2. Keep `data.snapshot_id` and `data.revision`. While `data.has_more`, use `read_snapshot` with the same `settings_path`, `snapshot_id`, captured `expected_revision` and `snapshot_offset` set to the returned `next_offset`. Supply neither the section nor the group again. The zero-based offset can also replay a page. Both reads accept a `page_size` from 1 to 100 (default 50). A byte-limited page can be shorter, so never add the requested size yourself. The last `next_offset` is null. Snapshot paging leaves `page_number` at 1.
3. In a cleanup block call `close_snapshot` with the same `settings_path`, `snapshot_id` and `expected_revision`. It releases the retained buffers. Call all three operations individually. The server refuses a mixed batch before contacting the Editor, including for a peer without native batch admission.

For example, a tool client returning the structured response can consume a group incrementally.

```python
path = "Assets/AddressableAssetsData/AddressableAssetSettings.asset"
page = call("manage_addressables", action="open_snapshot", settings_path=path,
            section="entries", group_guid=group_guid, page_size=100)
data = require_success(page)["data"]
handle = dict(settings_path=path, snapshot_id=data["snapshot_id"],
              expected_revision=data["revision"])
try:
    while True:
        consume(data["items"])
        if not data["has_more"]:
            break
        page = call("manage_addressables", action="read_snapshot", **handle,
                    snapshot_offset=data["next_offset"], page_size=100)
        data = require_success(page)["data"]
finally:
    call("manage_addressables", action="close_snapshot", **handle)
```

### Ownership, freshness and limits

- The buffer lives in one Editor domain. MCP uses the server's response ownership scope (principal, resolved project and legacy session when present). Sessionless calls share the principal and project scope on that server. REST needs a separate project-bound execution receipt for each operation, with a distinct request key on the same store. Keep the same interface and owner throughout. The private owner value is derived by the server. Never submit it as a public field.
- Every page has `frozen=true`, UTC `captured_at` and `expires_at`, a revision, settings identity, build target and selection. Ordinary edits and Undo do not refresh the captured rows. Use a new live inspection before editing. Mutations reject snapshot arguments and independently recapture settings. A retained revision cannot override a stale live revision.
- Handles expire 30 minutes after capture. Expiry uses elapsed time and is checked on requests and by an Editor update while the store is occupied. Release, domain reload, Editor replacement, a different owner or path, or loss of the settings GUID at that path makes the handle unavailable. On `addressables_snapshot_unavailable`, open a new snapshot and restart the traversal. A wrong revision returns `stale_addressables_revision`. Avoid combining pages across handles.
- Each owner can retain two snapshots. The Editor allows four total. A selection has a 64 MiB encoded limit. The store charges at most 80 MiB across all selections including fixed metadata allowances, the offset index and full 64 KiB blocks. `retained_bytes` is that snapshot's charge. Existing handles survive a capacity refusal. On `addressables_snapshot_capacity`, release unused snapshots, wait for expiry or request a smaller group. A single row must fit the 252 KiB item budget and the full response must fit 256 KiB.
- The retained state contains UTF-8 data and offsets. Opening still validates and hashes the full settings graph once. The temporary observations, hash input and Unity allocations are outside the store limit. Subsequent pages copy only the requested interval and decode it with date parsing disabled, preserving date-like string values. The live and frozen paths share row selection, order and large-group summaries.

### Opening a large snapshot

The Editor collects the native values in one pass so that an unsaved edit or Undo between frames cannot mix two versions. Each entry stores string values, ordered labels and flags. Reflection metadata is reused within a capture. For at least 256 explicit entries the registered handler hands detached values to a worker for sorting, full revision hashing and encoding. The threshold uses the whole catalog size even for a single-group query. The worker applies the group filter after computing the revision and never holds the provider objects. The Editor rechecks the settings GUID, lifetime, cancellation and first page before publishing a handle.

This leaves the Editor free to update during encoding. The initial native read is still synchronous. Other MCP commands continue to follow the existing operation admission policy. A direct C# call to `ManageAddressables.HandleCommand(JObject)` remains synchronous. Extensions using the registry should await `CommandRegistry.InvokeCommandAsync`. The synchronous-only `GetHandler` lookup cannot return a cooperative command.

### Measured through the command registry

Both runs used the same instrumented opening through `CommandRegistry.InvokeCommandAsync`, the same public page checks and the same workload definitions. The baseline is the implementation at `7339e4383` with the measurement changes only. The Editor ran in Windows batch mode without graphics. Import and warmup were outside the timed interval. The first two columns measure how long the initial call occupied the Editor before returning a task. The full open includes background work and the first verified response. A walk includes opening and excludes closing.

| Workload | Initial call before | Initial call after | Full open before / after | All frozen pages before / after | Retained charge |
| --- | ---: | ---: | ---: | ---: | ---: |
| 10,000 entries, 9,998 imported files | 886 ms | 76 ms | 888 / 448 ms | 1.853 / 1.340 s | 3.99 MiB |
| 65,536 entries, synthetic bulk GUIDs | 4,954 ms | 305 ms | 4,956 / 2,451 ms | 10.437 / 8.074 s | 21.47 MiB |

All 100 imported page digests matched live inspection. That live walk took 78.037 s before and 60.740 s after. In the synthetic test, the two live boundary pages took 10.408 s before and 6.376 s after. All 656 frozen pages were checked against the provider order. No full live walk was attempted at this size. A separate three-group test checked interleaved GUIDs, escaped text, multibyte addresses, group filtering and terminal pages. The same revision covered all groups. Cancellation, deletion during encoding and editing the provider between capture and publication were exercised.

| Workload | Largest sampled managed heap increase during open, before / after | Largest sampled process working set during frozen walk, before / after | Largest interval between test updates while awaiting the optimized open |
| --- | ---: | ---: | ---: |
| 10,000 | 32.13 / 9.91 MiB | 2,237 / 1,388 MiB | 8 ms |
| 65,536 | 242.57 / 36.18 MiB | 1,490 / 1,204 MiB | 7 ms |

The managed increase is the largest sampled `GC.GetTotalMemory(false)` during opening minus the collected pre-open baseline in each process. The old synchronous call permitted just one post-call sample. The new test also sampled at each yield. The interval column excludes the initial synchronous call. It measures test-runner progress, not rendered frame rate. The process was sampled about every 125 ms across the whole walk including page validation. These samples include the rest of the Editor and previously retained heap space. They cannot isolate the effect on native allocations or establish a peak-memory ceiling. The figures are single-run observations with separate Editor processes. Cold startup, larger real-world multi-group projects, remote round trips and other Editor versions still need measurements.

Run the two explicit tests linked below and compare `SNAPSHOT_OPEN`, `SNAPSHOT_WINDOWS`, `SNAPSHOT_BENCH` and `SNAPSHOT_RELEASE` with the same workload, test order and Editor version. The prior direct-call measurements below use a different boundary.

### Earlier synchronous implementation at 7339e4383

These are elapsed times inside the Editor with handler calls, conversion, verification and compact row digests. Both workloads first warmed settings with a group read. The tests saved the settings, walked live pages first and then used the public open, read and close operations. Opening includes the first page. The traversal time includes opening and excludes release. Initial asset import, MCP transport and client work are outside the interval.

| Workload | Live pages and time | Frozen pages and time | Open | Retained charge |
| --- | ---: | ---: | ---: | ---: |
| 10,000 entries, 9,998 imported files, first run | 100 in 74.972 s | 100 in 1.771 s | 858 ms | 3.99 MiB |
| Same inputs, final run | 100 in 77.949 s | 100 in 1.854 s | 895 ms | 3.99 MiB |
| 65,536 entries, synthetic bulk GUIDs, final run | First and last in 14.335 s | 656 in 13.271 s | 7.370 s | 21.47 MiB |

For the imported group all 100 item digests, revision, count, page boundaries and every sorted GUID matched. The final run took about 42 times as long on the live path. For 65,536 entries all 656 pages were compared to the provider's ordered GUID list, and the first and last page digests were compared with live inspection. No full live traversal speedup was measured at that size. The final synthetic run uses 96 padding characters in the addresses to exercise byte exhaustion. Three large handles fit, the fourth hit the byte budget, the first remained readable, and closing one made room for a new snapshot.

| Final run | Managed heap before opening | Largest managed sample after a snapshot page | After collection, held | After release and collection |
| --- | ---: | ---: | ---: | ---: |
| 10,000 | 120.17 MiB | 182.34 MiB | 125.51 MiB | 121.28 MiB |
| 65,536 | 385.23 MiB | 705.11 MiB | 408.63 MiB | 157.55 MiB |

`GC.GetTotalMemory` samples include other managed objects and previously allocated live graphs. In the larger case, the release sample followed the additional capacity checks. Do not attribute the entire heap delta to one handle. External samples of the Editor process taken roughly every 125 ms observed maximum working sets of 2,242 MiB for both imported walks and 1,283 MiB live versus 1,411 MiB frozen for the synthetic case. The same process retained memory between runs. Sampling can miss short peaks. The figures do not isolate native allocations, prove a reduction in peak memory or establish a cold-start or production latency guarantee.

Run [MeasureImportedCatalogSnapshot and MeasureFullCatalogSnapshot](../../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/AddressablesSnapshotTests.cs) explicitly in a disposable batch-mode EditMode project. The tests log `SNAPSHOT_BENCH`, `SNAPSHOT_RELEASE` and UTC millisecond windows for external process sampling. The full test fills the snapshot store. Use the same Unity and Addressables versions, page size, workload and test order for a repeat.

## Native measurements

The fixture saved a group, inspected it, compared the last page against the provider's sorted GUIDs, changed a real entry, rejected the old continuation and replayed the edit with its new revision. Timings below are elapsed handler time within the Editor. They exclude initial asset import, an MCP round trip, a content build and the cost of a game loading assets. The edit is a metadata operation with Undo, distinct from saving and rebuilding a catalog.

| Fixture and revision | Group inspection | Address edit | No-op replay |
| --- | ---: | ---: | ---: |
| 10,000 entries including 9,998 imported text files, before the final optimization | 914 ms | 2,981 ms | Checked |
| 10,000 entries with synthetic bulk GUIDs, optimized | 615 ms | 1,905 ms | Checked |
| 50,000 entries, fixed synthetic bulk GUIDs, before | 6,338 ms | 12,887 ms | 4,624 ms |
| Same 50,000-entry workload, after, first run | 2,830 ms | 8,743 ms | 2,892 ms |
| Same workload, after, repeat | 2,961 ms | 9,235 ms | 2,946 ms |
| 65,536 entries, synthetic bulk GUIDs, after | 4,217 ms | 11,647 ms | 4,001 ms |
| 65,536 entries, explicit test before the Player Data guard | 3,877 ms | 11,789 ms | 3,963 ms |
| 65,536 entries, repeat with the Player Data guard | 3,829 ms | 12,954 ms | 4,079 ms |

The fixed workloads used one native group, real fixture assets and stable generated GUIDs with long distinct addresses for the remaining rows. The limit test also refused another prefab at preview, retained group bytes and a clean dirty flag and verified the 36-member final page. Run [LargeAddressableGroupCanBeInspectedAndEditedWithoutLosingMembers](../../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/AddressablesAuthoringTests.cs) for the regular control and explicitly select `FullCatalogRejectsGrowthAndPreservesExistingEntryEdits` in a disposable Editor for the expensive case. The 50,000-row comparison and text-file population were local variations of that fixture.

Treat these measurements as samples. Concurrent Editor activity, disk cache and garbage collection varied. The fixed comparison used the same input shape and addresses, with newly allocated settings and fixture identities. Earlier randomized 50,000-row measurements were 3,346 ms for inspection and 11,758 ms for editing. Managed memory readings after the optimized runs varied widely with collection timing. They do not establish a peak allocation improvement. A production project with many prefabs, materials, labels or nested folders needs its own measurements.

## Where time goes

- [Capture and paging](../../MCPForUnity/Editor/Tools/Addressables/AddressablesState.cs) still resolve live GUIDs and paths, inspect dependencies, order entries and hash the full canonical document. The new writer feeds UTF-8 directly into SHA-256. Tests compare its digest and byte count to the previous compact JSON representation including Unicode. Reordering detaches rows first. A single ordinal ordering now supplies the catalog and each group's membership. For a group page, only the requested member GUIDs need binary searches against the sorted entries.
- [Metadata edits](../../MCPForUnity/Editor/Tools/Addressables/AddressablesEdit.cs) preserve the original snapshot and an independent pre-Undo capture. The fresh document becomes the expected state. Only the two affected membership lists change on a move. No-op requests still validate identity, collisions and revision. [Registration](../../MCPForUnity/Editor/Tools/Addressables/AddressablesRegistration.cs) inserts into sorted rows and verifies both the initial address and a requested rename. Full structural readback stays in place. The provider and expected row can have different property orders.
- A complete 50,000-entry walk at 100 rows takes 500 requests. Repeating a 50,000-entry capture 500 times visits 25 million entries before any additional work. Group filtering reduces the amount sent and the number of pages required for a subset. It does not eliminate the live capture.

## Earlier full traversal experiment on `991073a8f`

In an isolated, instrumented copy of `991073a8f` with the 10,000-entry imported-file fixture, a warm traversal requested 100 rows at a time with the same group GUID and expected revision. Each live request called the public Unity handler. The comparison took one fresh `Capture`, selected `Rows` once and called `Page` on that same in-memory document. The prototype was read-only. It did not create an export endpoint or keep state in the server. Both timed loops included request construction, response conversion, compact JSON serialization and checks. The second loop also compared the output and checked uniqueness. They ran sequentially in one Editor, live first, with phase timing enabled. Transport, import, provider startup and domain reload were excluded.

| Cumulative rows | Live inspection | Single capture experiment |
| ---: | ---: | ---: |
| 100 | 787 ms | 961 ms |
| 1,000 | 8,126 ms | 1,127 ms |
| 5,000 | 43,984 ms | 1,451 ms |
| 10,000 | 87,441 ms | 1,993 ms |

All 100 compact JSON responses matched, totaling 4,203,698 UTF-8 bytes and 10,000 distinct GUIDs. The last page matched the provider. Across the live loop, 44,068 ms went to collecting settings, 4,111 ms to ordering and assembling membership, and 38,208 ms to canonical serialization and hashing. The remaining 1,054 ms included page selection, test checks and logging. The median page took 857.5 ms and the nearest-rank 95th percentile took 989 ms. The single capture and row selection took 953 ms. Repeated collection and hashing accounted for 94% of live time, so optimizing sorting alone would have limited impact on bulk reads. For one page the live path was faster in this sample.

After a real address change, the retained document still returned the prior address. Both a live continuation and an edit using the old revision were refused. A replay with the new revision reported no change. This is why the experiment cannot replace current live reads or authorize edits.

## Shader traversal

[Shader reads](../../MCPForUnity/Editor/Helpers/ShaderSourceReader.cs) compute the SHA-256 of the complete raw file, including the initial BOM, for each independently opened page. A 16 MiB ASCII traversal with 64 KiB pages hashes 4 GiB in total. With 1 MiB pages it hashes 256 MiB. The [allocation fixture](../../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/ShaderReadAllocationTests.cs) gave these results on the final source.

| Input | 64 KiB pages | 1 MiB pages |
| --- | ---: | ---: |
| 16,777,216 ASCII bytes | 256 calls, 275.18 s | 16 calls, 15.17 s |
| 16,834,560 Unicode bytes | 257 calls, 281.91 s | 17 calls, 28.94 s |

For bulk reading when the client transport can accept the response, set `read_limit=1048576` and `read_encoding=text`. Follow `nextOffset` to respect character boundaries. Compare every `bytesSha256` with the first page and restart on a mismatch. Keep the smaller default for a short excerpt. Use the returned digest for a guarded update. The larger response was exercised inside Unity. End-to-end delivery through each client still needs measurement.

The benchmark alone allows 600 seconds per case. The original 180-second timeout expired after both traversals produced measurements. The production deadlines and read limits are unchanged. The runtime allocation counter did not calibrate. Benchmark allocation values of -1 are unavailable. A cache keyed by path, length and modification time could mix versions after a same-size replacement. Evaluate a separately requested immutable read session only if bulk pages still miss the required latency.

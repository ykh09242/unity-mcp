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

## Full traversal experiment

In an isolated, instrumented copy of `991073a8f` with the 10,000-entry imported-file fixture, a warm traversal requested 100 rows at a time with the same group GUID and expected revision. Each live request called the public Unity handler. The comparison took one fresh `Capture`, selected `Rows` once and called `Page` on that same in-memory document. The prototype was read-only. It did not create an export endpoint or keep state in the server. Both timed loops included request construction, response conversion, compact JSON serialization and checks. The second loop also compared the output and checked uniqueness. They ran sequentially in one Editor, live first, with phase timing enabled. Transport, import, provider startup and domain reload were excluded.

| Cumulative rows | Live inspection | Single capture experiment |
| ---: | ---: | ---: |
| 100 | 787 ms | 961 ms |
| 1,000 | 8,126 ms | 1,127 ms |
| 5,000 | 43,984 ms | 1,451 ms |
| 10,000 | 87,441 ms | 1,993 ms |

All 100 compact JSON responses matched, totaling 4,203,698 UTF-8 bytes and 10,000 distinct GUIDs. The last page matched the provider. Across the live loop, 44,068 ms went to collecting settings, 4,111 ms to ordering and assembling membership, and 38,208 ms to canonical serialization and hashing. The remaining 1,054 ms included page selection, test checks and logging. The median page took 857.5 ms and the nearest-rank 95th percentile took 989 ms. The single capture and row selection took 953 ms. Repeated collection and hashing accounted for 94% of live time, so optimizing sorting alone would have limited impact on bulk reads. For one page the live path was faster in this sample.

After a real address change, the retained document still returned the prior address. Both a live continuation and an edit using the old revision were refused. A replay with the new revision reported no change. This is why the experiment cannot replace current live reads or authorize edits.

### Recommended next step

Prioritize an explicit read-only export for bulk traversal. Keep the live path for targeted pages and write preconditions. Bind a retained snapshot to its project, settings, caller and revision. Return its identity and capture time on every page. Limit concurrent exports, retained bytes and lifetime, and refuse expired, foreign or unknown identities. Avoid caching on path or timestamp alone. Test unsaved labels, external edits, folder imports, Undo, domain reload, owner changes and expiry between pages. Measure cold and warm latency, time spent blocking the main thread and peak managed and native memory before enabling it. The serialized size alone cannot bound the retained object graph.

## Shader traversal

[Shader reads](../../MCPForUnity/Editor/Helpers/ShaderSourceReader.cs) compute the SHA-256 of the complete raw file, including the initial BOM, for each independently opened page. A 16 MiB ASCII traversal with 64 KiB pages hashes 4 GiB in total. With 1 MiB pages it hashes 256 MiB. The [allocation fixture](../../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/ShaderReadAllocationTests.cs) gave these results on the final source.

| Input | 64 KiB pages | 1 MiB pages |
| --- | ---: | ---: |
| 16,777,216 ASCII bytes | 256 calls, 275.18 s | 16 calls, 15.17 s |
| 16,834,560 Unicode bytes | 257 calls, 281.91 s | 17 calls, 28.94 s |

For bulk reading when the client transport can accept the response, set `read_limit=1048576` and `read_encoding=text`. Follow `nextOffset` to respect character boundaries. Compare every `bytesSha256` with the first page and restart on a mismatch. Keep the smaller default for a short excerpt. Use the returned digest for a guarded update. The larger response was exercised inside Unity. End-to-end delivery through each client still needs measurement.

The benchmark alone allows 600 seconds per case. The original 180-second timeout expired after both traversals produced measurements. The production deadlines and read limits are unchanged. The runtime allocation counter did not calibrate. Benchmark allocation values of -1 are unavailable. A cache keyed by path, length and modification time could mix versions after a same-size replacement. Evaluate a separately requested immutable read session only if bulk pages still miss the required latency.

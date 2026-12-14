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
| 65,536 entries, final explicit test | 3,877 ms | 11,789 ms | 3,963 ms |

The fixed workloads used one native group, real fixture assets and stable generated GUIDs with long distinct addresses for the remaining rows. The limit test also refused another prefab at preview, retained group bytes and a clean dirty flag and verified the 36-member final page. Run [LargeAddressableGroupCanBeInspectedAndEditedWithoutLosingMembers](../../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/AddressablesAuthoringTests.cs) for the regular control and explicitly select `FullCatalogRejectsGrowthAndPreservesExistingEntryEdits` in a disposable Editor for the expensive case. The 50,000-row comparison and text-file population were local variations of that fixture.

Treat these measurements as samples. Concurrent Editor activity, disk cache and garbage collection varied. The fixed comparison used the same input shape and addresses, with newly allocated settings and fixture identities. Earlier randomized 50,000-row measurements were 3,346 ms for inspection and 11,758 ms for editing. Managed memory readings after the optimized runs varied widely with collection timing. They do not establish a peak allocation improvement. A production project with many prefabs, materials, labels or nested folders needs its own measurements.

## Where time goes

- [Capture and paging](../../MCPForUnity/Editor/Tools/Addressables/AddressablesState.cs) still resolve live GUIDs and paths, inspect dependencies, order entries and hash the full canonical document. The new writer feeds UTF-8 directly into SHA-256. Tests compare its digest and byte count to the previous compact JSON representation including Unicode. Reordering detaches rows first. A single ordinal ordering now supplies the catalog and each group's membership. For a group page, only the requested member GUIDs need binary searches against the sorted entries.
- [Metadata edits](../../MCPForUnity/Editor/Tools/Addressables/AddressablesEdit.cs) preserve the original snapshot and an independent pre-Undo capture. The fresh document becomes the expected state. Only the two affected membership lists change on a move. No-op requests still validate identity, collisions and revision. [Registration](../../MCPForUnity/Editor/Tools/Addressables/AddressablesRegistration.cs) inserts into sorted rows and verifies both the initial address and a requested rename. Full structural readback stays in place. The provider and expected row can have different property orders.
- A complete 50,000-entry walk at 100 rows takes 500 requests. Repeating a 50,000-entry capture 500 times visits 25 million entries before any additional work. Group filtering reduces the amount sent and the number of pages required for a subset. It does not eliminate the live capture.
- **Next experiment for exports.** Compare a bounded, read-only export from a single immutable snapshot with the current live pages. Give it an explicit identity bound to the project, settings, owner and revision. Bound retained bytes, lifetimes and concurrent snapshots. Refuse unknown or expired identities. Never use a retained page as the sole precondition for a mutation. Test page two after an external edit, an unsaved label change, a folder import, Undo, domain reload and expiration. Measure cold and warm latency distributions, main-thread stalls and peak managed/native memory. Keep the current live behavior until those checks pass.

## Shader traversal

[Shader reads](../../MCPForUnity/Editor/Helpers/ShaderSourceReader.cs) compute the SHA-256 of the complete raw file, including the initial BOM, for each independently opened page. A 16 MiB ASCII traversal with 64 KiB pages hashes 4 GiB in total. With 1 MiB pages it hashes 256 MiB. The [allocation fixture](../../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/ShaderReadAllocationTests.cs) gave these results on the final source.

| Input | 64 KiB pages | 1 MiB pages |
| --- | ---: | ---: |
| 16,777,216 ASCII bytes | 256 calls, 275.18 s | 16 calls, 15.17 s |
| 16,834,560 Unicode bytes | 257 calls, 281.91 s | 17 calls, 28.94 s |

For bulk reading when the client transport can accept the response, set `read_limit=1048576` and `read_encoding=text`. Follow `nextOffset` to respect character boundaries. Compare every `bytesSha256` with the first page and restart on a mismatch. Keep the smaller default for a short excerpt. Use the returned digest for a guarded update. The larger response was exercised inside Unity. End-to-end delivery through each client still needs measurement.

The benchmark alone allows 600 seconds per case. The original 180-second timeout expired after both traversals produced measurements. The production deadlines and read limits are unchanged. The runtime allocation counter did not calibrate. Benchmark allocation values of -1 are unavailable. A cache keyed by path, length and modification time could mix versions after a same-size replacement. Evaluate a separately requested immutable read session only if bulk pages still miss the required latency.

# Incremental reference analysis and large wrapper graphs

The analyzer keeps local call plans shared between callers. It binds arguments
while walking those plans with an explicit stack, rather than copying every
transitive expression into every wrapper summary. Unknown bindings collapse to
one symbolic state per method. Concrete state memoization is evictable; eviction
recomputes work and never truncates references, depth or valid input size.
Small unknown-input outcomes are shared as well, so visiting many call sites in
a deep chain does not repeat the entire chain for every symbolic input. Larger,
concrete or recursive outcomes stay on the lazy traversal path.

The index tracks reverse dependencies and candidate symbol lookups, including
missing and ambiguous names. Adding, deleting or changing a declaration updates
its symbols and affected callers. A newly added symbol can therefore invalidate
a formerly unresolved caller. Unchanged immutable facts remain in the scoped
index. Reconciliation reads a compact document manifest, then hydrates changed
facts and selected publications in pages; it does not JSON-decode every document
after a one-file edit. Changing an enabled wrapper rebuilds the C# index and
requeues C# documents. Serialized documents retain their published generations.
Saving a disabled rule or an equivalent enabled configuration preserves the graph
revision and active snapshot cursors. Catalog changes replace catalog data at its
revision boundary.

On writable open, databases from older servers disable wrapper rules whose
explicit `enabled` value was a string, number, null, array or object. The
migration preserves the other fields and increments each affected rule's
version. It marks previous C# publications stale in the same transaction, then
the next analysis applies the remaining enabled rules. To reactivate a migrated
rule, read its current version with `rules` and save a boolean `enabled: true`.

Small analyses keep the existing grouped publication path. Large owners stream
events into private SQLite staging in 256-row batches. Generation and worker
fences protect every batch; an atomic final promotion replaces visible evidence.
Failure or cancellation preserves the previous visible evidence as stale and
removes private staging. Restart/acquisition removes abandoned workers' staging.
The batch and memo sizes are working buffers, not maximum job or result sizes.
Query pagination continues to expose all committed results.

Index construction, binding, traversal and publication check cancellation. An
interrupted in-place index update is discarded. The cache belongs to one scoped
reconciler, can be explicitly cleared while idle, and expires after five minutes
without analysis use. Expiry is checked at reconciliation boundaries; active work
has no cache-expiry deadline. Durable facts allow reconstruction after eviction.

## Component measurements

Measured on Windows, Python 3.14.6, using owned synthetic facts and the same helper
against beta `c08b8c11` and the incremental candidate. `tracemalloc` is enabled
during each measured operation. No Unity process, importer, database manifest
read, or transport latency is included in these component timings.

| Workload | Before | After | Peak additional Python allocation before / after |
| --- | --- | --- | --- |
| Build a depth-13 branching wrapper index | 1.113 s | 0.00154 s | 25,982,614 / 41,953 bytes |
| Analyze that wrapper with unknown inputs | 0.401 s | 0.000819 s | 4,938,024 / 9,760 bytes |
| Edit one constant among 10,000 documents plus its caller, median of three | 0.199 s | 0.000290 s | about 7.9 MB / 9.4 KB |
| Edit one constant among 50,000 documents plus its caller, median of three | 1.066 s | 0.000313 s | about 42.2 MB / 9.4 KB |

For each changing constant, the affected set includes both the declaration and
its caller; full analysis output digests match the control. The wrapper output
digests also match. These figures compare a full rebuild with an incremental
index update, not complete edit-to-query latency. The manifest still performs
an O(document count) metadata scan, and a warm index retains immutable facts until
eviction. Large concrete fanout still requires work proportional to its output;
streaming avoids retaining the whole publication in Python memory.

The existing 50,000-caller/250,000-asset workload also verified all 50,000 edges
and 50,001 affected owners. A separate single cold run measured index creation at
1.061 / 1.117 s and resolution at 0.693 / 0.814 s (control / candidate), while
reverse-dependency fanout fell from 0.040 / 0.018 s. This is an incremental-update
and peak-allocation improvement, not a claim that every cold path is faster.

Regression coverage includes 1,100-level call chains, 512 distinct concrete keys,
dynamic inputs with constant side loads, missing/duplicate/new symbols, type
shadowing, cancellation, atomic promotion, and cache eviction/reconstruction.

Reproduce with the installed development Python environment:

```sh
python tools/experiments/reference_graph_incremental.py /absolute/path/to/unity-mcp /owned/output/control.json --analysis-ref c08b8c11
python tools/experiments/reference_graph_incremental.py /absolute/path/to/unity-mcp /owned/output/candidate.json
```

The control option loads the analyzer from the selected local Git revision; use
only a trusted revision. No extra package, service, compiler or download is needed.

## Retained one-leaf publication

The storage cohort publishes 100 edges per source through `GraphStore.observe_batch` and
`publish_batch`. For each of three edits it changes the last edge of one source, reopens
the database and hashes every ordered semantic edge field. A separate empty database
receives all sources with the same edit. Both digests must agree, the edge count must
stay constant and the digest must differ from the previous version. The last operation
cancels a production worker after its replacement transaction has inserted an edge.
Reopening must find the previous published digest and exactly one pending leaf.

```sh
python tools/experiments/reference_graph_leaf.py --output .work/leaf-cohort
```

Windows 10 19045, Ryzen family 25/model 33, Python 3.14.10 and SQLite 3.50.4,
using storage from `dae3cf82`. Cold means a new empty graph with initialized
schema. The leaf path uses its retained database. Times include observation and
publication of supplied rows. Source discovery and post-publication hash verification
are outside the clock. The host was shared with other local verification work.

| Semantic edges | Cold publication | One-leaf median (3) | Fresh rebuild median (3) | Published sources, leaf / full | Logical SQLite row changes, leaf / full | Write transactions, leaf / full | Database bytes, cold / after last edit |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1,000 | 92.61 ms | 17.64 ms | 42.13 ms | 1 / 10 | 205 / 1,050 | 2 / 2 | 684,032 / 696,320 |
| 100,000 | 9,038.41 ms | 29.77 ms | 8,985.88 ms | 1 / 1,000 | 205 / 105,000 | 2 / 32 | 60,026,880 / 60,039,168 |

All six digest pairs agreed. Both cancelled transactions preserved their last complete
edge sets and left leaf generation 5 pending. Logical changed-row counts include
metadata. Physical device I/O and OS cache state were unmeasured. Each run retains
its databases and `results.json` in the requested fresh directory.

## Retained graph across an A→B→A checkout sequence

The **Reference graph checkout reuse** workflow creates two real Git commits and
checks them out in the order A, B, A. A material retargets its serialized texture
GUID and a C# constant switches the Resources key used by an unchanged caller.
Both changed files retain their paths and metadata GUIDs. The retained run reuses
one production `Reconciler` and its SQLite graph. At each step a new database and
reconciler build an independent control from the same checked-out bytes.

The test compares the complete semantic rows for nodes, edges, provider coverage,
issues and observations. It verifies the material and caller targets independently
and requires the returning A graph digest to match the first A. It records wall
time for production reconciliation and its analysis phase, collector call counts
and hydrated document rows. Timings exclude Git checkout, loading fixture inputs,
schema creation and graph comparison. The fixture supplies collector responses
from the checked-out C# and serialized material files. The measurements cover
server graph processing with those inputs. Unity import and transport are outside
the measured interval.

On relevant `beta` pushes and manual dispatch the hosted Linux job retains
`reference-graph-checkout-reuse-<sha>-<attempt>` with the tested revision and the
`checkout_reuse_observation` JUnit property. Wall times are observational. Graph
equality and work-count checks gate the run.

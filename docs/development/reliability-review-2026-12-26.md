# Reliability and discovery review on December 26, 2026

Review target `beta` at `f42f78351788d7edbf4aef043ce804c8066b9888`, tree `586d487c3ca2e61221d0b94dd5d06be0a62edec3`. The checkout was clean. The [dependency review](../improvements.md#december-26-dependency-refresh-and-hosted-failure-review) covered `40d4f921c`, tree `ee7ec62ec7f7a474ac85f3c9d03163e58f01172f`. The log between those revisions contains only the two documents in `f42f78351`. The new results come from additional inputs and the receiving branch's checks. No implementation changed during this review.

Four read-only reviewers examined test admission, execution recovery, persisted graph state and the Editor window. The coordinator checked the cited paths, repeated the Python cases and measured discovery. Windows x64, CPython 3.14.11, locked dependencies. The test peers and saved files below are fixtures. No live project, Unity process, credentials, hosted job or service was changed.

## Recommended order

1. Preserve what has already executed. Check the CLI deadline before sending, distinguish an omitted result from a failed invocation and keep both recovery addresses when delivery fails.
2. Bind each job and receipt to its request. Reject contradictory evidence before polling or printing a retained result. Keep an acknowledged refusal distinct from an uncertain write.
3. Preserve exclusions after graph storage loss. Exercise older stores alongside restored stores before adopting a new on-disk representation.
4. Reduce catalog work, then address navigation, diagnostic context and the incorrect initialization example. Time the actual client paths and compare the delivered bytes and selected operations.

## Execution and recovery

### OPS-175 · P2 · Start can leave the CLI after admission expires

**Executed with a delayed sender.** The previous check rejected freshness evidence arriving at expiry. This time a current observation arrived in time. [Source preparation](../../Server/src/cli/utils/source_freshness.py#L87) returned a duration. [The CLI](../../Server/src/cli/utils/connection.py#L435) saved it before verbose output, client creation and header resolution. [The POST](../../Server/src/cli/utils/connection.py#L502) reused the old duration without the original deadline.

Use the `current()` fixture, an exact instance and an HTTP mock returning a valid start. Delay only the second `_auth_headers` by 120 ms with an 80 ms allowance. Both ordinary and project-guarded routes sent one start at 121–122 ms with about 79 ms still advertised to the HTTP client. Without the delay a warm start took about 1 ms. The independent Click run with `--timeout 1`, `editor tests --wait 1` and a 1.10 s delay sent at 1.103 s, polled and exited zero. The delay represents work before submission. Its frequency in real authentication was not measured.

**Acceptance.** Carry an absolute monotonic deadline. Recompute after blocking preparation, before transport ownership, including the long REST timeout value. On equality or expiry, emit a definitive unsent result and send zero starts. Just before expiry, send once with the remainder. Check explicit source tokens, legacy capability probes, both REST paths, verbose output and client setup. Recheck the shared send boundary for refresh writes. Preserve uncertain recovery after handoff and the separate native initialization, execution and cleanup clocks. The existing REST contract for 300 seconds or less is a separate decision under CLIENT-67.

### OPS-180 · P2 · A result omitted for size changes a completed action to failure

**Executed with a native-shaped reply.** [BatchExecute](../../MCPForUnity/Editor/Tools/BatchExecute.cs#L385) counts the invocation, then tries to retain the frozen result. When it no longer fits, the row has `callSucceeded=true`, `resultOmitted=true` and `reason=result_limit`. Its indexed outcome is `succeeded` and later members are `not_run`. [The server](../../Server/src/services/batch_member_checks.py#L434) checks the absent result as a job receipt and [decrements the success count](../../Server/src/services/batch_member_checks.py#L529). An action such as [pause](../../MCPForUnity/Editor/Tools/ManageEditor.cs#L97) toggles state before returning. Retrying it could undo the change. Adding a tag also writes before responding.

With a large first success, a settled omitted second row and a third unattempted member, both `batch_execute` and the raw envelope check changed 2/0 to 1/1 for pause and add_tag. The third state stayed untouched. Normal success and omitted execute_code preserved their counts. Injecting the same marker reached the failing validator for all eight names in `JOB_COMMANDS` plus get/cancel test job. This branch probe does not establish that all ten handlers can produce a frozen success. A missing result on refresh or UI capture takes a different branch. OPT-89 checked the native stop behavior. OPS-157 checked outer reply limits. Neither followed an omitted inner row through the receiving validator.

**Acceptance.** Verify the limit envelope, command index, name, state, reason and omissions together. Preserve invocation counts with an explicit indication that the body is unavailable. Never infer a job ID or successful postcondition. Keep malformed or misaligned rows untrusted. Lower the native byte budget around a single toggle and compare normal, preview application, MCP, raw REST, CLI and retained replay results. Require one toggle, no later execution and no synthetic failure. Native execution and replay remain open.

### CLIENT-70 · P2 · Protected delivery failure loses its receipt address

**Executed through Click and a mock HTTP transport.** [The CLI contract](../../website/docs/guides/cli.md#L108) promises a nonzero exit and a store, project and key on lost delivery. [Specialized start errors](../../Server/src/cli/utils/connection.py#L463) become `UnityCommandError`. [The protection wrapper](../../Server/src/cli/utils/execution_receipts.py#L122) restores the address on connection errors and timeouts but misses these mapped failures.

Use the controlled peer and `execute_args` from `test_cli_execution_receipts.py`. Allow describe, then raise a read timeout, return 504 or return malformed JSON with 200. For all three, protected `refresh_unity` with `compile=request` lost the address. A bound `run_tests` start preserved its job lookup but lost the receipt address. A start without an assigned ID preserved the address inside `next_read.params`. Ordinary scene commands and `compile=none` retained it under `data.lookup`. Each case sent one describe and one command, exited nonzero and never retried. Earlier OPS-04 and OPS-174 recovery paths still serve their original purpose.

**Acceptance.** Merge the original receipt address into uncertain protected failures without overwriting the job lookup, observed compile data or target. Keep confirmed pre-dispatch refusals distinct. Check all three delivery cuts, with and without job/compile IDs, plus a connect refusal. Compare JSON and text output. No fallback, automatic repeat or disclosure of untrusted response bodies.

## Identity and result interpretation

### OPS-12 · P2 · Refusal flags can bypass the requested job identity

**Executed against contradictory peers.** The existing A/B rejection still works when no refusal marker is present. [The early return](../../Server/src/services/test_selectors.py#L216) also admits a successful response before comparing IDs if it contains `test_job_created=false`, `dispatch=not_dispatched` or `reason=command_not_dispatched`. With requested A and running B, each marker made the projector accept B. The MCP tool waited for B and reported success. Click also followed B with the first marker. A plain foreign B produced no poll. A valid A produced one. Native [RunTests](../../MCPForUnity/Editor/Tools/RunTests.cs#L20) separates refusals and successes. No such malformed native reply was observed.

**Acceptance.** Validate the success flag against refusal evidence and the requested ID first. Keep a genuine failure refusal intact. On a contradiction or foreign success, return `test_start_not_confirmed` with only A available for recovery. Check the MCP start, CLI and both HTTP routes with each marker, matching, missing and foreign IDs. Require zero automatic polls or cancellations of B. Retest legacy starts without caller-owned IDs.

### OPS-181 · P2 · Batched starts skip the identity check entirely

**Executed with a substituted sender.** [The batch validator](../../Server/src/services/batch_member_checks.py#L434) checks job commands and test read/cancel replies. [The command set](../../Server/src/models/unity_response.py#L146) excludes test starts. A batch member requesting `mode.job_id=A` accepted B without any refusal flag. The outer batch and member both reported success. The same foreign ID failed for get and cancel. All three matching cases passed. The reader repeated the aligned row checks and the reviewer exercised the MCP batch and CLI sender. This is distinct from the direct early return above.

**Acceptance.** Bind the requested ID at the aligned original index before projecting an observed start. Check an ordinary batch, preview application, raw and wrapped replies, repeated tool names, a missing outcome, cleanup, legacy input and a mixture with OPS-180. Reject B without polling it, keep A recoverable and reconcile counts once. A legitimate omitted body supplies no job evidence. Recheck the more restrictive verification runner and local harness.

### CLIENT-71 · P2 · A lookup can print an explicitly different retained result

**Executed against malformed replies.** [Lookup preparation](../../Server/src/cli/utils/execution_receipts.py#L41) validates the request, but [the renderer](../../Server/src/cli/commands/receipt.py#L19) accepts any dictionary in `structuredContent`. In `receipt get --include-result`, change the returned receipt ID, store ID or project hash individually. Each one-request run printed the fixture and exited zero, as did the matching control. A boolean version also passed. The server checks authority, scope and grants before returning stored data. No server authorization failure was observed.

**Acceptance.** Pass request identity to the response validator before rendering any content. Reject explicit mismatches, including a wrong supplied version type, with a bounded nonzero error and no retained payload. A key lookup must not require the server to echo the key. Preserve a matching `unknown` as a successful read. Decide the treatment of legacy omitted fields separately from explicit conflicts.

### CLIENT-72 · Contract question · Success flags and protected execution state

**Executed, interpretation open.** [The protected command](../../Server/src/cli/utils/execution_receipts.py#L112) accepts `true` as version 1 on describe and on the receipt. It exits zero for a synthetic success marked pending, unknown or not_dispatched, or missing the status. A normal completed response also exits zero. [The evidence contract](../execution-receipts-ledger.md#native-response-loss-verification) distinguishes reading a record from confirming the public result. A protected execution and a lookup have different meanings. Old abbreviated lookup fixtures omit version and project.

Prefer a strict integer version and a consistent confirmed status before indicating execution success. Specify what an older peer may omit, then test every status against success, failure and transport uncertainty. Preserve the lookup on an inconclusive result. This is a proposed CLI contract decision. There is no evidence of a native action being repeated by the current CLI.

## Graph policy recovery

### GRAPH-54 · P2 · A restored scope can reuse an acknowledged policy number

**Executed with a synthetic whole-database restore.** [Restart history](../../Server/src/services/reference_graph/restart.py#L215) matches an ancestor by scope and version. [The writer](../../Server/src/services/reference_graph/workspace.py#L1074) advances past the local policy marker. GRAPH-45 and GRAPH-48 covered a missing or stale row while the newer marker survived. A full restore rewinds the marker too.

1. In a temporary root, create scope A v1 excluding Other. Take an SQLite backup. Change A to v2 excluding Earlier.
2. Open B under the same user and project. B inherits the restriction and explicitly clears it. Close A, restore its v1 backup, then reopen it.
3. Use the public policy setter to exclude `Assets/Private/**` at expected revision 1. A issues v2 again and rejects `Assets/Private/x.asset`.
4. Open C. The old acknowledgement covers the new v2. C has no exclusions, is not pending and admits the asset. With no restore A reached v3 and C rejected the asset. The independent policy-row-only control also reached v3.

**Acceptance.** Bind each acknowledgement to the policy content or a non-reused generation along with the scope and revision. Do not silently consider legacy numeric history equivalent after an ambiguous restore. Exercise two independent donors in both creation orders, restored and intact rows, legitimate clearing, history size limits, maintenance reference counts and reopening a fourth scope. Require exclusion or explicit recovery until the actual decision is acknowledged. Test older databases before changing the representation.

### GRAPH-55 · P2 · Losing the active database can erase a known exclusion

**Executed with external file loss.** Save a restrictive policy in A, close it, move only the main database aside with no sidecars, and reopen A. [The open path](../../Server/src/services/reference_graph/store.py#L345) creates a store, [the ledger](../../Server/src/services/reference_graph/storage_budget.py#L579) excludes itself from donors and [the restart path](../../Server/src/services/reference_graph/restart.py#L304) finds no other policy. The excluded asset was admitted without a pending decision. The independent repeat showed version 0, no pending decision and admission after either a missing or zero-length file, exactly as on first open. The intact scope retained version 1 and refused the asset. Opening another Editor identity after loss instead yielded pending and `RevisionConflict`. Orphaned sidecars and an officially archived scope already have separate guards.

**Acceptance.** Persist enough independent evidence to distinguish an initialized scope from a new reservation whose first open was interrupted. If the initialized store is lost, keep collection blocked pending recovery or an explicit policy choice. Exercise missing and empty files, orphaned WAL, a fresh root, an interrupted first open, two concurrent openers, authorized archive and an explicit repair. Preserve the old bytes and assert the final policy after a fresh process reads it.

Neither graph case used a real project. The tested consequence is permission to admit an asset into graph collection. Actual extraction, transfer or loss during an ordinary supported API call was not demonstrated.

## Guidance and Editor interactions

### DOC-06 · P3 · Conflicting PlayMode startup guidance

**Confirmed by static comparison.** The [example text](../../website/docs/reference/tools/testing/run_tests.md#L100) says the default is 15 seconds. The same page's parameter table and example use 120,000 ms. [The Editor](../../MCPForUnity/Editor/Services/TestJobManager.cs#L104) starts from 120,000 ms and caps explicit initialization at 3,600,000 ms. Earlier corrections checked other limits, including the two script references. A green reference-generation job still permits this hand-written mismatch. Update the example explanation and test the preserved example against the generated parameter description and the native fallback. Keep start admission, initialization, execution and client waiting distinct.

### EDIT-138 · P3 · Return to a filtered or expired job

**Likely defect, static trace.** In Activity, filter to Active, inspect a job and let it finish. [The selection](../../MCPForUnity/Editor/Windows/Components/Activity/McpActivitySection.cs#L249) still reads all retained rows. [Back to job](../../MCPForUnity/Editor/Windows/Components/Activity/McpActivitySection.cs#L268) silently returns if the selected row is absent from the filtered list. Expiration leaves the summary and the same enabled button. [The current test](../../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Windows/OperationActivityTests.cs#L597) assigns focus itself after clicking. OPT-116's existing navigation check did not verify this transition. REPORT-69 asks which jobs belong under Failed and remains separate.

When a retained row falls outside the filter, offer an explicit reveal action that explains the filter change. Disable return after eviction and retain the summary. At 380×340 and 950 px wide, use only the keyboard to inspect a matching row, a different page, a completed row and an expired row. Assert actual focus, visibility, scroll and no new work without a test-side focus assignment. Earlier screenshots of the unchanged source at `8e340e0a1` show empty Activity and an unchecked Advanced panel. They do not verify this interaction.

## Measured opportunities and optional changes

### OPT-118 · Avoid building tool schemas when the requested output cannot use them

**Executed in memory.** [The CLI](../../Server/src/cli/commands/tool.py#L203) loads the full offline inventory for search and families. [Its builder](../../Server/src/services/tools/__init__.py#L74) already supports a metadata path for a scoped catalog. [The MCP handler](../../Server/src/services/tools/manage_tools.py#L472) also constructs all descriptors before a resources-only directory request. No patch was saved.

Windows, same warm Python process. One uncounted pair, then four alternating-order pairs per comparison. Medians cover the full Click invocation or both MCP pages. No network, Editor or cold interpreter startup is included.

| Request | Current median | In-memory comparison | Result check |
| --- | ---: | ---: | --- |
| CLI `tool families`, both surfaces | 389.4 ms | 10.65 ms | Same stdout, 131 families |
| CLI `tool families --route-surfaces resources` | 369.25 ms | 5.95 ms | Same stdout, 40 families |
| CLI `tool search --selection agent --route-surfaces resources --limit 20` | 367.1 ms | 6.3 ms | Same stdout and continuation |
| MCP resources, legacy | 172.3 ms | 131.9 ms | Same two structured pages, 39 families |
| MCP resources, 2026-07-28 | 167.95 ms | 123.9 ms | Same two structured pages, 39 families |

In Click, count `_build_tool_definition` calls. For comparison, give `declared_tool_catalog_entries` its metadata-only branch. The count fell from 134 to zero. The compact family list also matched for tools alone. **Rejected generalization.** Tool and mixed agent search changed `catalog_fingerprint` and `next_command` when schemas were omitted. Preserve full contracts for those paths and for ranked search.

In MCP, register the tools and resources on a local FastMCP object with client caching off. For resource-only agent browsing, supply only the same registered and visible names to the entry-building stage. Keep the original permission checks, hidden parent set, resource discovery and reader resolution. Do not return an empty name set. In both modes compare two directory pages, one concrete resource and one template under four host inventories (absent, empty, reader only, explicit missing manager). All 32 structured comparisons matched. The offline and MCP inventories have different scopes.

**Acceptance.** Enforce zero unused schema builds on proven paths. Compare every full page, exact follow-up commands, a hidden parent, a revoked reader, changing visibility between pages and dynamic schema overrides. Benchmark cold CLI separately. Retain the original path wherever a differential test changes a binding or fingerprint.

### OPT-119 · Reduce the number of discovery requests

**Executed.** With 91 exposed tools and 95 combined families, both SDK modes reached 95 distinct IDs under one stable fingerprint. At the default five rows, reading through the last page took 19 calls and 38,338 bytes of compact UTF-8 structured JSON. At 20 rows it took five calls and 25,582 bytes. Elapsed observations were 1.427/1.515 s and 0.514/0.401 s respectively. These are single local traversals. The deterministic differences are 14 fewer round trips and 12,756 fewer bytes. Structured size excludes any duplicate text channel.

[The task guide](../task-tool-discovery.md) and both skill copies already recommend 20. First put the same limit into the agent-browse example in the host-facing search description. Consider a mode-specific default only after reviewing schema compatibility, explicit smaller requests and constrained clients. Keep ranked search unchanged. Require the same directory, project, restrictions and terminal page across both entry points and SDK modes.

### OPT-120 · Bind the last connection check to its session

**Static trace.** The [Advanced caption](../../MCPForUnity/Editor/Windows/Components/Advanced/McpAdvancedSection.uxml#L11) explicitly says Last check. Preserving Healthy after disconnect is not by itself a false live status. [Verification](../../MCPForUnity/Editor/Windows/Components/Connection/McpConnectionSection.cs#L1683) and the [diagnostic bundle](../../MCPForUnity/Editor/Windows/MCPForUnityEditorWindow.Diagnostics.cs#L69) lack a shared visible indication of which session was checked and how recently. Bind a check to the connection generation. Show its age and whether it applies now, without exporting an endpoint or a key. Test local to remote, disconnect, reconnect to the same address and a late old callback. A diagnostic export must not start a probe.

### OPT-121 · Account for time at each test-start handoff

**Proposed instrumentation.** An elapsed client timeout alone cannot locate a slow scan, import, post-scan setup or delayed job start. The OPS-175 experiment spent its allowance after a successful observation. Record a bounded local summary of elapsed and remaining time at selection, scan, import, last pre-send check, handoff and job acknowledgement. Distinguish skipped phases, in-flight uncertainty and subsequent wait time. Use monotonic durations local to each process. Avoid comparing absolute clocks across machines, collecting paths or emitting every poll.

Start with the 21, 31.65, 35 and 38.49 second progression cases from [the previous execution record](dependency-refresh-2026-12-26.md#installed-artifacts-and-rollback). Add slow authorization and a lost reply. Require one attributable limiting phase, no added probes or resends, no raw payloads and no change to an existing deadline. Verify a real slow project separately before claiming lower latency.

## Reproduction inventory and exclusions

The project CodeGraph index supplied initial call paths. It did not find the `resultOmitted` and `restart_policy_inputs` literals. Tracked-file searches and source checks filled those gaps. Counts are matching lines and distinct files in `git grep -nE` at the review target. The clauses below use extended regular expressions. Search hits were read at the owning source or call site.

| Scope and expression | Lines / files | Classification |
| --- | ---: | --- |
| `Server/src`, Editor and `tools/local_harness.py` · `project_test_start\(\|prepare_test_start\(\|test_job_created\|bind_test_start\(\|check_batch_members\(\|check_raw_batch\(` | 34 / 13 | Start projection has three consumers, CLI preparation one. The harness and verification have independent ID checks. Server preflight and deadlines produce refusals. |
| `Server/src` and Editor · `resultOmitted\|check_raw_batch\(\|check_batch_members\(\|_fail_member\(` | 12 / 5 | Native writer, MCP handler, CLI and REST plus the shared validators. Raw nested and unwrapped replies reach the same check. |
| `Server/src/cli` · `get_execution_receipt\|execution_receipt"\|_render_control\(` | 12 / 3 | Control rendering, protection and connection recovery. Describe does not select a particular record. |
| CLI `utils/{connection,execution_receipts}.py` · `compile_transport_failure\(\|uncertain_test_start\(\|_unknown\(options\)\|except \(UnityConnectionError, TimeoutError\)` | 17 / 2 | Compile, test and generic errors take different recovery paths. |
| Graph sources · `policy_expected\|restart_policy_inputs` and `open_workspace\|GraphStore\.open\(\|\.previous_files\(` | 12 / 3 and 5 / 2 | Local markers and donor history are distinct. Maintenance counts dependencies. Service opening uses restart. The read-only store does not initialize the policy. |
| Editor, Windows tests and user docs excluding the ledger · `ReturnToRow\|activity-return\|Back to job` | 3 / 2 | Button, handler and the existing focus control. |
| Editor and Windows tests · `RequestHealthVerification\|ScheduleHealthCheck\|UpdateHealthStatus\(\|HealthStatus\.Unknown\|SetHealthStatusUpdateCallback\(` and `existing_client_only\|existing_client_connected` | 17 / 7 and 5 / 3 | Startup and reload triggers, callback, presentation, diagnostic producer, projection and tests. |
| `Server/src` · `_catalog_inventory\(\|_catalog_entries\(\|browse_families\(\|search_catalog\(` | 13 / 5 | Search, catalog and describe share inventory. The existing scoped catalog can skip unrelated schemas. Describe and registration need real contracts. |
| Native manager, MCP start and tool page · `init_timeout\|DefaultInitializationTimeoutMs` | 16 / 3 | Cross-check the default and maximum. A broader search for 15 s, 15 seconds or 15000 adjacent to initialization in the server, Editor, guides, reference and two skill trees found only the stale example. |

### Reading coverage

The columns count whole, partial and unopened files. The final column counts basenames absent as literal substrings from the preceding ledger, in the same order. Overlapping sets must not be added. A test run alone supplies no reading credit.

| Inventory | Whole | Partial | Unopened | Earlier record absent |
| --- | ---: | ---: | ---: | --- |
| Admission expression above | 3 | 10 | 0 | 0 / 0 / 0 |
| Execution and receipt manifest below | 7 | 22 | 10 | 2 / 4 / 6 |
| All 39 Python graph files | 2 | 10 | 27 | 0 / 1 / 8 |
| Editor Windows C#, UXML and USS | 0 | 16 | 38 | 32 across all 54 |
| EditMode Windows C#, UXML and USS | 0 | 5 | 34 | 35 across all 39 |
| Discovery manifest below | 0 | 11 | 0 | 0 / 7 / 0 |
| Initialization comparison | 0 | 3 | 0 | 0 / 1 / 0 |

- Admission whole files are `RunTests.cs`, CLI `source_freshness.py` and `services/test_selectors.py`. The remaining ten matches are partial.
- Execution whole files are CLI `commands/receipt`, `utils/execution_receipts`, `models/tool_outcome`, `services/{batch_member_checks,execution_receipt_identity,tools/batch_execute}` and `tests/test_cli_execution_receipts` in Python. Partial files are CLI `commands/batch`, `utils/connection`, `models/unity_response`, `services/{execution_receipts,test_selectors,tools/run_tests,verification/batch}`, `transport/{execution_receipts,http_routes,response_limit_middleware,unity_transport}`, `tests/test_execution_receipt{_integration,s}`, Editor `Helpers/Response`, `Services/Transport/BoundedResponseJson`, `Tools/{BatchExecute,CommandRegistry,ExecuteCode,ManageEditor,RunTests}` and EditMode Tools `BatchResponseContractTests`, `ExecuteCodeTests`. The unopened set is `services/{batch_preview_receipt,execution_receipt_context,execution_receipt_storage}`, `tests/{execution_receipt_stdio_fixture,test_batch_execute_limits,test_batch_execute_shared_limits,test_execution_receipt_io,test_execution_receipt_stdio}` and `BatchExecuteCancellationTests`, `BatchExecuteKeyPreservationTests`.
- Graph whole files are `restart.py` and `snapshot_storage.py`. Partial files are `workspace, store, service, maintenance, storage_budget, queries, configuration, action_options, operations, http` under `Server/src/services/reference_graph`. The rest of that directory is excluded.
- Window evidence comes from the Activity, Advanced, connection and diagnostic paths and the cited tests. Source counts use `MCPForUnity/Editor/Windows` and `TestProjects/UnityMCPTests/Assets/Tests/EditMode/Windows`. Additional documentation included the full Activity guide and the troubleshooting section on connection state.
- Discovery includes the five paths in the catalog scan, `registry/action_catalog.py`, `models/host_tool_inventory.py` and `test_{agent_family_catalog,agent_call_preparation,task_search,cli_catalog_pagination}.py`. All eleven are conservatively counted as partial. The performance test used actual tools registered in a synthetic local server. No remote permission change or real network timing is claimed.

### Executed controls

From `Server`, the qualified Python interpreter ran `-B -m pytest -W error -p no:cacheprovider --tb=short -q` with a unique temporary base and the following paths. All 360 passed in 50.17 seconds.

```text
tests/test_agent_family_catalog.py
tests/test_cli_execution_receipts.py
tests/test_cli_source_freshness.py
tests/test_job_completion.py
tests/test_native_response_normalization.py
tests/test_reference_graph_restart.py
tests/test_reference_graph_restart_metadata.py
tests/test_source_freshness_contracts.py
tests/http/test_cli_test_start_budget.py
```

The new counterexamples above were separate in-memory probes. They are absent from this count and from committed regression coverage. The Python workflow selects the server test tree and the isolated HTTP suite. A later fix should add the counterexamples there and native cases in the named Editor fixtures. No full local rerun, live Editor, other local OS, hardware, destructive interruption, real remote peer malfunction or native state mutation was attempted in this review.

## Receiving branch evidence

The earlier entry ended before a push. A subsequent inspection found the remote push runs for the exact review target `f42f78351`. The checks in this section were read through GitHub, without initiating any run. Compare the [previous failing tool selection](https://github.com/ykh09242/unity-mcp/actions/runs/51921454733) and [distribution canary](https://github.com/ykh09242/unity-mcp/actions/runs/51921454665) at `ccb697ed4`.

- **CI-56, CI-74–75.** Both the [pinned launcher](https://github.com/ykh09242/unity-mcp/actions/runs/51926028462/job/160544099187) and [installed candidate](https://github.com/ykh09242/unity-mcp/actions/runs/51926028568/job/160544340783) passed on macos-26-intel with Python 3.11. Linux archive jobs also passed. This confirms the former missing-waitid scenario on those paths. It gives no branch evidence for an EPERM with a lone zombie or a denied signal with live descendants.
- **CI-76–77.** The [Windows process step](https://github.com/ykh09242/unity-mcp/actions/runs/51926028568/job/160544340624) and [Linux Python 3.15 tool job](https://github.com/ykh09242/unity-mcp/actions/runs/51926028568/job/160544341076), including Pylint, passed. The [candidate container](https://github.com/ykh09242/unity-mcp/actions/runs/51926028568/job/160544340649), [immutable source](https://github.com/ykh09242/unity-mcp/actions/runs/51926028457), [installed SDKs](https://github.com/ykh09242/unity-mcp/actions/runs/51926028449) and [distribution canary](https://github.com/ykh09242/unity-mcp/actions/runs/51926028462) also passed.
- **CI-78–80.** At 18:26 KST the [tool workflow](https://github.com/ykh09242/unity-mcp/actions/runs/51926028568) had passing Python 3.11, 3.13 and 3.14 server jobs and all five tools jobs. The [3.12](https://github.com/ykh09242/unity-mcp/actions/runs/51926028568/job/160544341032) and [3.15](https://github.com/ykh09242/unity-mcp/actions/runs/51926028568/job/160544341027) server jobs, including the reconnect regression on 3.15, were still running. The [compile matrix](https://github.com/ykh09242/unity-mcp/actions/runs/51926028509) still had two running Editor versions. Recheck the remaining jobs on that SHA before closing the earlier hosted findings.
- **RELEASE-1 and CI-31.** [Exact qualification](https://github.com/ykh09242/unity-mcp/actions/runs/51926028547) reported that native qualification was unavailable. Its complete-qualification job was skipped despite the overall green workflow. The beta pre-release was skipped. Previous ARM64 approval remains specific to its own SHA. No new release eligibility, real seat release or deployment is inferred.

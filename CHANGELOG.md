# Unity MCP release notes

Changes in the ykh09242 fork of Unity MCP. Open a version heading for installation instructions and downloads. [GitHub Releases](https://github.com/ykh09242/unity-mcp/releases)

## [2.12.0 — Repeat Play sessions in Unity 7](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.12.0)

Changes since [2.11.0](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.11.0). Unity package 2.12.0 keeps [Python server 2.10.0](https://github.com/ykh09242/unity-mcp/commit/4b2133531886f5a70bda2e86a369fab7ed3c5c97).

### Enter Play mode again with code reload disabled

Unity MCP keeps the input backend factory and Editor services available between Play sessions. Each session starts with fresh registrations. Releasing a resource token from an earlier session can no longer remove a new registration.

### Use Unity 7 Editor APIs

- Script analysis and reference graphs read compilation projects on newer Unity 7 builds. Earlier Editors keep their existing assembly lookup.
- Updated camera and serialization inspection for Unity 7 and isolated legacy Sprite Atlas calls that still need older APIs.
- Asset downloads stream on CoreCLR and retain the configured download limits.

## [2.11.0 — Reconnect a project to a running local server](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.11.0)

Changes since [2.10.0](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.10.0). Unity package 2.11.0 keeps [Python server 2.10.0](https://github.com/ykh09242/unity-mcp/commit/4b2133531886f5a70bda2e86a369fab7ed3c5c97).

### Reconnect only the projects you choose

If you share a local server across several Editors, you can now reopen a project without clicking **Connect** each time. Leave **Start HTTP on Editor Startup** off, select **HTTP Local** with a loopback address, then enable **Advanced → Connection behavior → Reconnect this project on startup**.

The Editor remembers the destination for this project on this machine. It waits for a compatible server and never launches one through this option. Changing the project path, endpoint or transport prevents automatic reconnection. Clear the option to forget the saved destination. Global startup takes precedence when enabled.

### Close a connection during recovery

Fixed a WebSocket cleanup issue when normal and forced shutdown overlap, including during reconnection. Each cancellation source is now released once.

## [2.10.0 — Share one local server across clients](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.10.0)

Changes since [2.9.0](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.9.0). Unity package 2.10.0 selects [Python server 2.10.0](https://github.com/ykh09242/unity-mcp/commit/4b2133531886f5a70bda2e86a369fab7ed3c5c97).

### Connect Claude and Codex to the same Editor

Keep **Local HTTP** selected in the Editor. Codex can connect directly while Claude launches the optional **Use stdio → HTTP proxy**. For the local Code tab in the Claude desktop app, select **Claude Code**, set **Client Project Dir** to the folder you opened, then click **Configure**. Reconnect Claude after changing the registration or restarting the server. Use one registration per server in the Code tab. Direct HTTP remains available.

### Choose the right project and recover a connection

- Call `manage_tools` with `{"action":"list_instances"}`, then pass the full `Name@hash` as `unity_instance` to `read_unity_resource` with `uri="mcpforunity://project/info"`. Parse the JSON in `contents[0].text` and check `success`. Compare `data.projectRoot` and `data.unityVersion` with your working project. Use that ID on subsequent Editor calls. This also works when your client cannot attach native resource metadata.
- A conflicting local registration cannot replace an active Editor with a known project root. Requests keep their selected project through dispatch. Recheck the project after reconnection and before retrying a write whose outcome is uncertain.
- **Start HTTP on Editor Startup** remains opt-in. The Editor can wait for a local server that is still starting, recover after a server restart, and honor **Stop Reconnecting** across windows. Startup and WebSocket recovery each allow new attempts for up to five minutes per loop.
- Enable `UNITY_MCP_PHASE_DIAGNOSTICS=1` on the server to separate initialization, discovery and tool listing times when diagnosing a client startup warning.

### Unity 7 and upgrade notes

- The Roslyn installer recognizes compatible assemblies provided by Unity and checks the complete compiler set. Unity 7 compiler lookups use the active assembly context. Strict script validation still requires `USE_ROSLYN`.
- Object references preserve full entity IDs, and Claude registration uses the actual Editor thread. Scalar lighting settings reject compound names.
- Update separately installed servers to 2.10.0. Run **Configure** again for a proxy registration after a package path, port or uv executable change. Keep Unity 2021.3 or later and Python 3.11 or later.

## [2.9.0 — Editor workspace and job recovery](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.9.0)

Changes since [2.8.0](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.8.0). Unity package 2.9.0 selects [Python server 2.9.0](https://github.com/ykh09242/unity-mcp/commit/3b41fe8b30b4ae29c943819b47f14ce08b0048fe).

### Editor workspace and project tools

- **Connection and setup.** Follow the active Editor session on Connect. Setup keeps client choices and restores keyboard focus. Tools and Resources distinguish changes to filtered results from changes to the whole list.
- **Job recovery.** Test, compile, build and package follow-ups keep the accepting Editor. A batch only counts a command as successful when the returned member matches the request. If delivery is uncertain, inspect the job or receipt before repeating a write.
- **Script edits.** Mixed edits check the saved text before sending a structural change. Batch verification checks the final confirmed bytes for each path, including prepared writes. With `verification="scripts"`, send ID-only change sets through `script_change_set` directly.
- **Standalone Player reports.** An interrupted soak preserves attributable journal entries. Reports reconcile the launch request, process and progress before counting a run as complete.
- **Connection shutdown.** Closing a connection as a heartbeat write finishes no longer leaves the server waiting for another heartbeat interval on Python 3.11.
- **Tool catalogs.** Older settings cannot overwrite a newer registration for the same session. Failed refreshes keep the previous callable catalog. The server uses FastMCP 4.2.11 and MCP 2.4.1.

### Upgrading to 2.9.0

Update and restart separately installed servers and regenerate stdio client configuration. Use `--instance Name@hash` when an older server cannot confirm the active Editor. Supply only options supported by the chosen action and remove conflicting aliases. The declared minimums remain Unity 2021.3 and Python 3.11.

### Test execution, communication and diagnostics

- **Faster test selection.** `run_tests` sends groups of escaped whole-name literals to Unity's exact matcher when the selection is equivalent. Wildcards, exclusions and independent group conditions keep their meaning. On one Windows Editor with 1,500 generated cases, four such expressions reached the first case in a median 14.24 seconds, down from 128.00 seconds across two runs per version.
- **Large test jobs.** A queued selection can now survive a domain reload even when the names exceed the 4 KiB job record. The active job can store up to 16,384 selectors and 1 MiB of filter data. Missing or damaged selections block replay. An isolated EditMode project ran all 1,024 requested names and returned the same set through paged results.
- **Source verification.** Directory scans reuse entry types while preserving both source reads and exclusion checks. Median scan time fell from 3.45 to 2.72 seconds over 6,898 files in one Windows Editor.
- **Verification and CI.** Owned MCP samples identify the current Editor listener after reload. Simulated focus tests run without a local PowerShell dependency. SDK tests preserve the original outcome when an oversized JSON mirror cannot be retained and reject oversized independent text.
- **Bulk EditMode verification.** The isolated QA launcher resolves selected methods once, checks the exact NUnit case inventory and waits for test cleanup before exiting. In one warm Windows project the first of 225 cases started in about 38 seconds, down from 386 seconds with the same inputs. This comparison covers the QA launcher only.
- **Test selection and recovery.** Mapped checks reject names that expand into exclusions or lists. A filtered discovery snapshot can no longer hide a conflicting case ID. Repeated callbacks and final results count once across reloads, preserve failure details and apply the storage quota to distinct results. Separate tests with identical display names stay distinct.
- **Large responses and retries.** When a generated JSON text copy would exceed the response budget, the complete data remains available in the retained result's `structuredContent`. Read the initial `delivery` handle before it expires. The execution receipt has a separate replay limit. A broken stdio resume handshake preserves the original command's dispatch evidence.
- **Editor focus and execution.** Optional Windows focus assistance respects intervening desktop input, even when Unity is foreground again. Queued screenshots wait for capture ownership before requesting a Game view. Canceled pre-execution diagnostics no longer add history entries.
- **Background work and focus.** Test status reads keep track of the user's latest window choice across shared waits and repeated completion updates. Invalid or canceled screenshot requests are checked before opening or focusing an Editor window.
- **Editor communication.** A retired stdio connection cannot start a new command after writing only its header. Progress and result delivery recheck cancellation and elapsed deadlines. A WebSocket disconnect during cleanup preserves the original cancellation or uncertain outcome.
- **Code execution and batch results.** Registered `execute_code` calls check previously missing DLLs on a worker. Compilation and replay recheck cancellation before running code. The batch response budget now includes frozen errors and history rows. Check `resultOmitted` and `not_run` before retrying individual commands.
- **Test results.** Runner monitoring allocates fewer temporary objects. Reloaded jobs preserve earlier failures and inconclusive evidence when a test ID changes. JUnit paging reuses verified counts, reports missing outcomes even when another test was skipped and releases older exports with their receipts.
- **Test execution and focus.** Status reads, waits and ordered batch results retire stale focus requests. Compiling or importing suppresses optional window activation. A user switching away and back during a focus hold keeps control of the desktop. Reloaded runs and JUnit exports retain missing or inconclusive test evidence.
- **Code execution.** Cached snippets recheck incomplete compiler references. Batches preserve `history_id` and `safety_checks` and refuse a conflicting replay index. If accumulated script results reach the response budget, `batch_result_limit` identifies the completed row with `resultOmitted` and the remaining `not_run` commands. Inspect the recorded outcomes before retrying.
- **Communication and responses.** The Editor rechecks elapsed deadlines at handler dispatch and final writes. The server retains in-flight socket writers through cleanup. Large page reads now share capacity from the first page through decoding. Replayed receipts and explicit result lookups preserve project-scoped page access. Malformed raw JSON and excessive nesting return readable errors.
- **Validation.** Isolated SDK registration, ordered polling fixtures and the parameter inventory cover the beta CI failures. Apple Silicon job summaries distinguish terminal outcomes when a runner was unavailable.
- **Background tests.** Returning to the Editor or making progress retires pending focus assistance. A refused MCP start leaves a manual Test Runner's background settings alone. Repeated reloads preserve the expected test count and missing-test evidence. Merges read each stored input once.
- **Test startup and communication.** A confirmed import can cover the next source check for the same Editor. A disconnect before starting a test preserves its compilation ID when available. Explicit console reads no longer fill the mutation journal. WebSocket queue refusals distinguish new commands from continuations, and expired results no longer count as timely success.
- **Code execution history.** Prefer the `history_id` from `get_history` for replay, or use `code replay --history-id` in the CLI. A removed ID cannot select different code after eviction. Positional indexes remain available. CodeDom prepares reference metadata on a worker and retries incomplete selections.
- **Response integrity.** Invalid JSON results return a readable error. Check the target before repeating a command that may have run. `execute_code` returns invariant strings for CLR decimals that change in a double round trip or have magnitude at least 10^15. Receipt delivery and large retained-result decoding use bounded workers. Page assembly now includes verification and decoding in its deadline.
- **Editor refresh and test startup.** Test requests can wait for a progressing source scan. A refresh must still cover the requested changes before a run starts. Source recovery and compilation status now explain when another observation is needed and which job to check.
- **Large projects.** Source checks compare two reads of the same files, sort the manifest once and compute its digest incrementally. Large command arguments and resource responses use bounded server workers so unrelated calls can make progress. A request bound to a retired stdio connection releases its slot without sending the command to a replacement.
- **Code execution.** Registered `execute_code` calls compile on a worker and reuse reference metadata and the snippet digest. Unity object access and invocation stay on the Editor thread. Compilation checks for cancellation between references and before starting CodeDom. Nested invocation errors include the underlying cause.
- **Response delivery.** Large automatic `execute_code` replies and execution batches containing that tool can return a project-bound `read_response` handle. Read all pages to recover the result without running the command again. Direct calls still accept `response_mode="inline"`. Prepared results avoid redundant JSON conversion, and retained decimal results preserve their precision across journal reload.
- **Test history.** Successful runs with matching test IDs can write one result set. Interrupted and replayed runs keep their checkpoints. Reload recovery distinguishes remaining tests from the full run, retains failure omission flags and prevents incomplete evidence from passing verification.
- **Diagnostics.** Editor transports report effective deadlines. WebSocket cancellation diagnostics no longer count as delivery of the original result. Targeted Editor and console reads use bounded recovery.

## [2.8.0 — Editor verification and large-project tooling](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.8.0)

Changes since [2.7.0](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.7.0). The tagged Unity package pairs with the server at [`0ab11eb82`](https://github.com/ykh09242/unity-mcp/commit/0ab11eb82f7d913f7f4614f18482b484faba383b). See [source pin updates](docs/source-pin-updates.md) for the delivery check.

### Before you update

- **Existing servers.** Update and restart a separately installed server to pick up the server changes below. Updating the Unity package does not replace an existing Python installation. An older server can still send texture sizes or a material property that the caller omitted.
- **Project-defined tools.** HTTP Local now leaves them off when the Editor preference is unset, matching stdio and the Tools panel. To register them, enable **Register project-defined tools** in the Tools panel and restart the connection. An explicit preference is preserved.
- **HTTP client configuration.** If a client uses custom authentication headers and the HTTP scheme, host or port changes, update its endpoint and authentication manually. Automatic configuration stops before moving those headers to another origin.
- **Interrupted writes.** Check the returned job ID, receipt or saved path before retrying a package operation, batch, import or build cleanup. A client disconnect can occur after the Editor has applied a change. A late cancellation can include the published asset, controller or prefab path.
- **Large projects.** Use the returned continuation and snapshot identity to page through a search, catalog or graph. Start a fresh query after expiry or a change of owner. Build cleanup scans up to 250,000 entries, 64 directory levels and 120 seconds. Preview retains counts and up to 100 sample paths. Deletion rechecks each path before removing it. Both yield between slices, but a slow filesystem operation can still block an update. Check the deletion count if cleanup stops on a changed file or folder.
- **Local models and archives.** Use a destination with stable file IDs so Unity can roll back local model copies and archive extraction. A missing high-resolution change time can cause an additional inspection. Archive inspection can reach its 512 MiB read ceiling before the 8 GiB extraction ceiling. The read budget includes decompressed image payloads crossed to reach further headers and repeated reads of shared buffers. A refusal during admission leaves extraction unstarted. Keep the saved ZIP intact until import finishes. If a file or its metadata changes during publication, inspect the reported paths before retrying.

### Find tools and connect to the right project

- Failed custom tool registrations now restore both lookup and validation state. A fresh tools list and a direct call agree on the previous parameters. Discovery reports the server description while preserving response limits. Modern clients should check JSON-RPC errors even on HTTP 200. Both client generations can identify a refused Editor handoff.
- Browse the tool directory without a search query, inspect the connected server's advertised tools and find bundled skills in the offline catalog. Discovery retains the selected Editor across ranked calls and links resources to supported reads.
- Project and instance checks now apply to more composed CLI calls, batch previews, inventories, resource lists and cursors. An unavailable selection gives a useful error on both protocol generations.
- Setup preserves unrelated client entries, manifest encoding and permissions. It distinguishes pending client support from changed settings, isolates an unavailable registration and updates the key indicator when the HTTP endpoint policy changes.
- Startup, reconnect, heartbeat and shutdown handling now distinguish live, retired and replaced Editor processes. Windows servers coordinate log rotation. Mac key reads and writes use the same process. Concurrent fallback key creation preserves the first successful file.

### Edit, refresh and test

- Editor tests that temporarily replace a transport preserve the previous connection and its listener. A pending bridge start or reload keeps its owner. Client status tests now distinguish URL field mismatches from transport and key mismatches.

- The CLI retains the original test job ID and recovery read when a start response is lost or unreadable. Empty terminal summaries no longer hide rows or cause repeated formatting.
- The optional Roslyn tools preserve earlier DLLs after a failed or repeated compile and keep distinct script and history exports under the correct project root.

- Test discovery keeps fewer temporary identity strings when a filter matches only a small part of the suite. Case IDs, duplicate detection and generated test names retain their existing meaning.
- A warm QA project refresh checks the installed package, resolver inputs, file changes and Editor lock before updating its verification record. Prepare a fresh project if a conflict or interruption leaves the previous record out of date.
- Repeated `execute_code` calls can reuse the last compiled snippet without rebuilding its source wrapper. A compiler change invalidates that match. Unique assemblies still count toward the domain limit.
- Script searches and edits share line and range rules, including lone carriage returns and Unicode separators. Closing-brace edits respect conditional compilation. Shader and structural writes check the reviewed source and reject ambiguous or stale input.
- Refresh tracks the requested compile cycle, saves stop and dirty state across a reload and checks nested source roots. Focus recovery records observed Editor switches. Forced test admission waits for fresh scan evidence when a scan needs multiple slices.
- Test jobs retain their identity through interrupted submission and reload. Replayed results count once and preserve suite failures and decorated NUnit outcomes. An impact handoff now names missing, skipped and inconclusive mapped tests. A failed test that ran still supplies execution evidence.
- Script impact checks read serialized assets away from the Editor thread. Search retains the requested results while counting matches. Console queries return the newest matching entries and distinguish partial page totals.

### Inspect, preview and save Unity content

- Empty and conflicting selectors can no longer widen joint edits, redirect physics writes or turn a prefab modification into an unintended root edit. ProBuilder checks mesh revisions in flat, nested and batched edits.
- Controller rebuilds preserve shared trees and behaviours referenced by saved prefabs, scenes, clip events, unsaved keyframes and exposed scene references. Removing a renderer feature checks other holders in the same file and in separate assets. Direct dependency scans resolve paths in batches and keep uncertain references when files cannot be inspected.
- Instance edits and prefab rollback preserve materials adopted by exposed fields, `PlayableDirector` tables, animation events and keyframes.
- Direct and batched material commands honor explicit byte and float ranges. Skybox updates now report failure with verification details when every requested property is refused.

- For `find_gameobjects` with `conditions`, omit the top-level search when it is unused. An empty term or a nondefault method without a term now produces a validation error instead of silently widening the search.
- Partial joint updates preserve omitted spring, motor and drive values. Nested curve and gradient key edits now reach line and trail renderers.
- Changing or deleting an animation state removes unused nested blend trees in the same Undo operation. Sprite rebuilds also protect saved references when another controller has unsaved edits.
- Model import and Blender staging release private files and disk reservations during Editor reload. A saved ZIP survives interrupted extraction. Provider shutdown also waits for cleanup scheduled by late ZIP validation.
- Console reads reuse per-scan arguments. VFX property pages enforce both character and byte limits without re-encoding the whole page for every omitted value.
- Independent scene searches can reuse an existing sort after checking every root ID. Replacing a root still invalidates the old cursor.
- UI and asset searches share folder checks within one discovery pass. If a parent disappears before publication, start a fresh search. Filling the folder cache does not truncate the results.
- Object selection checks the intended scene, stage and owning asset before a write. Prefab overrides can check reviewed field values. Preview tracks moved children across sibling reordering, and camera targeting checks cross-stage references.
- Partial property edits isolate native Unity values. Default reads expose more serialized values and avoid invalid Animator and navigation getters. Shared-material edits protect cached defaults. Prefab saves skip transient helper renderers and report missing particle materials.
- Animation and sprite updates keep dirty siblings and shared sub-assets intact. Undo covers controller rebuilds and blend-tree creation. Rotation edits refuse Euler curves that existing quaternion bindings would mask.
- Addressables catalogs support project-owned read snapshots and bounded group pages. Registration of existing assets and localized asset edits support preview and guarded application. Input Actions expose configuration and paged rows. Reaching the file undo budget retires older complete groups.
- UI snapshots release render targets, preserve shared panel settings and distinguish target errors. Device profiles use the effective enabled Canvas and reuse type lookups. A named-camera capture preserves the current window. VFX creation resolves a shipped default and reports the selected template.
- CLI controls cover capsule shape parameters, endpoints and 2D cast angles, relative skybox texture paths, image-based texture creation and shader-selected material color properties. File-based Blender scripts handle the UTF-8 byte order mark and report invalid input cleanly.

### Inspect references and verify changes at scale

- Worker checks read an indexed policy revision inside the current SQLite transaction. Older stores without the index still check the saved policy. Late ignore checks cannot retire a replacement worker. Runtime capture rejects a stale policy or closed admission gate before recording events or advancing the offset.
- Repairing an older policy with a missing exclusion list now persists the new list. Live status rechecks policy readiness before delivery.

- Script impact uses retained metadata without decoding unrelated diagnostics. Incoming dependency paths reach the report, and earlier coverage gaps remain visible on the last page.
- A restored graph policy older than the acknowledged version blocks collection. Read the visible policy version before restoring the intended exclusions. Reference windows release late first-page handles through their original connection when the response is available.

- A restarted Editor checks prior project identity and policy history before inheriting exclusions. If the graph reports `policy_choice_required`, inspect the policy and restore the intended rules. Use the returned version for subsequent edits.
- A second server can no longer reclaim a live write allowance from an outdated fallback inventory if the latest file goes missing after a scope was reopened.
- Servers sharing one graph directory can reclaim unused write allowances when every active owner confirms a scope is idle. Older peers without that evidence prevent reclamation. Database files and receipts remain available, and idle scopes still count toward the default limit of 128 per principal.
- List saved snapshots, compare logical and same-asset references, trace paths between exact Unity objects and page declaration versions and mutation receipts. Passive graph status can be read without starting collection.
- Graph reconciliation narrows scans and joins to relevant owners, reuses current SQLite schemas and allows a claimed receipt to be read beside an active writer. Storage diagnostics identify the linked SQLite runtime. Live graph allocations, open capture streams, archive recovery and retired receipts participate in the relevant budgets.
- Mutation tracking renews admission after reload within the caller's wait budget. Verification shares overlapping dependency work, caches immutable script facts across merge trees and expands serialized references one asset at a time.

### Run scenarios and recover results

- Player preparation, import and launch share one deadline. Live and offline replay checks agree on process identity, exit and finalization. Hang and damaged-payload fixtures require evidence of the expected outcome.

- The resume journal reuses unchanged rows and streams its checksum. It keeps the v1 format and each durable phase transition.
- Local and provider ZIP imports move inspection and extraction to a worker on the asynchronous path. Unity still imports assets on the Editor thread. Staging verifies the planned files and owner before publication. Cleanup skips replacements and avoids rescanning every deferred file on each download increment.
- OBJ and MTL inspection and UXML stylesheet edits hash the original file bytes while decoding. The OBJ reader scans geometry in a reusable buffer while preserving byte limits and source line diagnostics.
- The Editor can register a saved local ZIP during private extraction. Canceling a provider job can return while private files are still being removed. Disk reservations stay in effect until cleanup finishes.
- Scenario and suite histories support compact pages. Failure reports and retained screenshots use the same accepted codes as execution. Target-ID failures carry the ID in diagnostics. Reloading a conflicting suite stops the pending action.
- Player startup and progress have separate deadlines. Interrupted runners record terminal evidence. Soak checks reconcile final loader capture with retained iterations. Progress writes tolerate transient sharing conflicts, and invalid text from game code remains reportable.
- Batches can preview and apply reviewed targets using signed receipts. Transport preserves observed responses through cancellation, returns bounded errors for malformed stdio requests and avoids an unnecessary metadata scan on large numeric requests.
- Model and Blender imports move preparation off the Editor thread. The worker checks embedded images in buffered blocks. A verified inspection applies only to the same publication. Cancellation preserves a different file that has taken the published name. Job checkpoints preserve older readers and retain retry information for newer ones.

### Packaging and developer tools

- Kept Editors have separate recovery files even when multiple runs share the same reports directory. A dead or unconfirmed resident fails the handoff. Warmup cleanup covers launches that return after expiry.
- Reconnect scoring requires the previous proxies to have released their lifetime locks. The pipe probe includes data cancellation in the disconnect deadline. Published trial comparisons check the initial tools seen by each delivered actor against the catalog for that run.

- Unity source selection preserves concurrent manifest edits. Pin recovery checks which files the interrupted operation actually published. Package staging checks registry provenance on cold and warm paths.
- Background QA keeps track of the Editor it started through shutdown and restores files after exit. Local Windows checks distinguish server and tool test names. Timing reports separate independent Editor traffic from server samples.
- Workload capture rechecks source fingerprints at publication. Graph benchmarks reuse matching fixture and runtime evidence only. Trial reports require a completed, reviewed answer and preserve uncertain attempts. Generated tool examples retain direct links across group moves.

- The updated client schemas omit null defaults for UI selectors and scene edit checks. Omit unused selectors. For direct scene edits, preserve explicit `expected_old` values including null, false and zero.
- The script diagnostics host loads its own analyzer versions while the build keeps the SDK compiler's checks.
- Updated to FastMCP 4.2.10, MCP 2.4.0, Roslyn 5.13.0 and uv 0.14.0. Refreshed the website build and validated the package archives against Git, including Windows line endings. See the [dependency review](docs/development/dependency-refresh-2026-12-21.md).
- Improved Windows hook compatibility, limited reference regeneration to relevant changes, and added cleanup of owned test processes after interruption. See the [improvement record](docs/improvements.md) for measured results, controls and remaining platform checks.

### Local performance checks

These Windows results use controlled inputs and Unity 6000.0.69f1. Times vary with the filesystem and importer. See the [improvement record](docs/improvements.md) for the input sizes, methods, outliers and remaining verification.

| Measured operation | Earlier | Updated |
| --- | ---: | ---: |
| Capture 18 concurrent-reader variants, median | 1,227.89 ms | 141.63 ms |
| Read eight script impact pages against a baseline, median | 451.15 ms | 1.84 ms |
| Peak traced Python allocations during the same impact workload | 13,465,851 B | 62,488 B |
| Check graph worker ownership and policy with 2,000 exclusions, median | 54.47 µs | 5.11 µs |
| Check graph worker ownership and policy with 10,000 exclusions, median | 234.83 µs | 5.20 µs |
| Read the graph admission token with 10,000 exclusions, median | 609.55 µs | 6.17 µs |
| Replace a 10,000-rule policy via `set_policy`, median | 224.14 ms | 229.69 ms |
| Resolve all dependent paths in the managed benchmark, allocated bytes | 22,857,256 | 15,202,120 |
| Scan 7,000 console rows with no matching errors or warnings, median | 28.76 ms | 17.35 ms |
| Trim 200 synthetic VFX properties to 31,000 characters, median | 40.68 ms | 4.25 ms |
| Refresh a prepared QA project with one changed file in 240, median | 1.87 s | 1.44 s |
| Sampled managed heap growth during discovery of 30,000 tests, one late match | 2.17 MB | 0.73 MB |
| Elapsed discovery time in the same measurement, median | 3.00 s | 3.06 s |
| Repeated 500,000-character snippet, median cache hit | 27.37 ms | 0.014 ms |
| Admit, start and complete one request after restoring 127 journal rows | 247 ms | 16 ms |
| Preview 40,000 build outputs | 5.45 s | 0.54 s |
| Inspect one million OBJ vertex rows, latest comparison, median | 1.65 s | 0.63 s |
| Start a new search of 25,000 unchanged roots, median after warm-up | 13.51 ms | 5.95 ms |
| Retained root arrays across 32 searches, payload only | 9.6 MB | 0.3 MB |
| Discover 800 UI style sheets with a cold inventory, median | 165.38 ms | 84.67 ms |
| Return from canceling a provider ZIP after validation, 193 files | 355.47 ms | 6.54 ms |
| Longest observed Editor update gap during a 336 MiB ZIP import | 1.50 s | 0.95 s |
| New graph scopes admitted out of 50 with a second server and a 200 MiB budget | 2 | 48 |

The capture comparison used real input files with fixed Git metadata. The impact comparison used two retained analyses with 10,000 diagnostics each and simulated graph and Editor replies. The graph checks compare the policy-aware code at `d6d3cbb9a` with the indexed implementation on open, file-backed SQLite connections. The earlier 3.80 → 58.77 µs measurement covered the introduction of the extra policy check. Maintaining the index adds work when replacing the policy. The path benchmark used 100,004 synthetic GUID rows and simulated Unity calls. [The improvement record](docs/improvements.md) gives the measurement conditions and remaining limits.

The VFX measurement covers response trimming only. The discovery measurement includes forced collections at the first and last test. It showed lower live memory and slightly longer elapsed time.

The ZIP measurement covers the cancellation call. Cleanup finished after 332 ms in that run. In a separate SQLite test with 20 Editors' policies, extra validation increased the latest-first median from 67.65 to 77.28 ms. With a rebuilt ledger in oldest-first order, peak Python allocations fell from 20.22 to 1.89 MB.

## Detailed changes since 2.7.0

The groups below cover all 1,620 commits from the 2.7.0 tag through `807844207`, in chronological order within each group. The 2.8.0 tag ends at `660049c14`. Later entries cover the changes prepared for 2.9.0. The history includes intermediate changes to dependency and server pins, tests and documentation. The maintenance group also lists the 59 changes combined in `549fdbba3`. Use `git show <commit>` to inspect an entry locally. Run `python tools/check_changelog.py` in a complete checkout to verify this index.

<details>
<summary>Tool discovery, permissions and resources (66)</summary>

- `a2c151cf4` · Fix · discovery — preserve the selected editor in ranked tool calls
- `25a275a2c` · Fix · discovery — honor listing middleware in catalog inventory
- `b5fef7ba2` · Feature · resources — publish usable test inventory continuations
- `fab6cbcba` · Feature · discovery — open the agent tool directory without a search query
- `0ffcccc20` · Build · skills — bundle the revised tool discovery guidance
- `78c0ab5ca` · Fix · discovery — preserve project routing in search resource links
- `8ef281505` · Fix · discovery — respect disabled observation parents
- `f22c2cbfc` · Test · discovery — verify disabled resource routes are omitted
- `6edafebc4` · Fix · discovery — retain the selected editor on catalog navigation
- `56851bbf5` · Fix · discovery — detect catalog changes across search pages
- `91e000ef5` · Fix · discovery — align empty search results with follow-up guidance
- `c3775aef0` · Fix · discovery — restrict catalog fingerprints to managed searches
- `9dda2207d` · Test · capabilities — timestamp live Editor state when the mock replies
- `c296361f6` · Test · capabilities — compare cleanup deadlines on the monotonic clock
- `cd4d123d5` · Fix · catalog — retain the selected Editor on executable action cards
- `dd3dbe53a` · Fix · catalog — invalidate continuations when operation contracts change
- `d7a8b4da4` · Fix · catalog — preserve advertised observation contracts across discovery modes
- `d0db7a90f` · Fix · catalog — honor published observations on registered actions
- `d5e569aff` · Fix · catalog — apply declared evidence inputs to executable observations
- `f274c0f1a` · Performance · catalog — fingerprint effective descriptors once per visible tool
- `8cb036b12` · Test · catalog — expect bound console evidence inputs in agent cards
- `02f5fb107` · Fix · catalog — retain public contracts across visibility transforms
- `fe9088cbe` · Test · discovery — verify fixed evidence arguments in public catalog cards
- `a5db1a5cc` · Fix · discovery — expose conditional scene selector variants
- `093cb4216` · Fix · discovery — summarize visible actions in family directory
- `ecb4d9de8` · Test · discovery — make scene selector assertion lintable
- `63f0adf83` · Fix · catalog — isolate SDK signature changes during offline discovery
- `750514352` · Feature · registry — publish asset registration and localization permissions
- `549bf986c` · Fix · tools — preserve explicit inputs across direct and batch actions
- `23b0b9b27` · Docs · tools — describe script URI reuse and public preview inputs
- `123ccf20d` · Performance · catalog — build schemas only for selected tool and resource scopes
- `dd2cb037a` · Fix · custom-tools — bound detached pending job identities
- `7138dac22` · Fix · custom-tools — bound timeout identities and preserve caller fallback
- `afa23f278` · Fix · custom-tools — preserve caller polling contracts for nonstring reply IDs
- `76fd1c2c6` · Fix · discovery — treat application resource folders as ordinary project inputs
- `6a20e509d` · Fix · tools — stop the stripping process tree and preserve timeout evidence
- `a78222e44` · Fix · tools — isolate Unity version checks and probe Python candidates
- `a73c13ab3` · Fix · catalog — return selection errors for all instance-scoped lists
- `411e7f349` · Docs · tools — share joint and Cinemachine selection guidance across catalogs
- `b1192a001` · Performance · discovery — track serialized diagnostic size incrementally
- `05ef82faf` · Fix · tools — refresh native physics and camera capability descriptions
- `412b0b3e1` · Fix · catalog — restore provider indexes and wire schemas on failed publication
- `301505403` · Test · server — refresh optional SDK defaults and cover legacy scene edits
- `e87181522` · Fix · custom-tools — register rich tools whose parameters are Python keywords
- `351556f99` · Fix · tools — remove unpublished files when staging or publication fails
- `cd86ff8e4` · Fix · custom-tools — preserve registered argument keys and reject ambiguous command wrappers
- `64099a871` · Fix · custom-tools — isolate malformed declarations and preserve scalar parameter types
- `00b846723` · Fix · tools — update the fork beta branch explicitly
- `cb0ad7511` · Fix · custom-tools — keep valid defaults and explicit nulls across discovery and calls
- `8e340e0a1` · Feature · editor — separate filtered catalog actions from whole-list changes
- `70e25366a` · Fix · registry — keep budgeted tool wrappers eligible for prepared registration
- `40d4f921c` · Fix · tools — distinguish an exited Darwin group leader from a denied group kill
- `a07e5a3ec` · Performance · discovery — skip unused tool schemas and recommend larger agent pages
- `f5d5b905a` · Test · discovery — verify tool continuations still request current schemas
- `4a47ae636` · Test · discovery — exercise the published page size through both SDK modes
- `ae77dc3c9` · Fix · discovery — share action constraints between preparation and invocation
- `380a0ed88` · Fix · discovery — match prepared inventory and renderer inputs to SDK validation
- `4eacf2aac` · Fix · routing — prevent job addresses from falling back to a namesake Editor
- `698486d9a` · Fix · discovery — validate rich drafts against the serving registration
- `b22776614` · Fix · discovery — enforce selected operations and inherit neutral draft targets
- `806969ca6` · Test · discovery — compare neutral and omitted drafts on the HTTP router
- `280cffbfb` · Fix · routing — bind ID-bearing starts and retries to the addressed project
- `2b1acff60` · Fix · routing — pin SDK jobs before their handlers generate IDs
- `dd9ef0557` · Fix · catalog — distinguish JSON types across catalog and SDK refreshes (INPUT-73)
- `4c672c507` · Fix · catalog — recheck SDK tool ownership during publication and rollback (INPUT-74)
- `44b4ee6b4` · Fix · catalog — order pull and push updates and preserve adopted tools on rollback

</details>

<details>
<summary>Setup, connected clients and credentials (52)</summary>

- `86250383d` · Docs · setup — start CLI checks with the installed package pin
- `1601f95f3` · Fix · config — preserve unrelated source tokens when updating clients
- `be4bbc3a2` · Fix · config — refresh managed server-tree overrides
- `7fdc13488` · Fix · config — bind user HTTP authentication to its original origin
- `ee3af0ff0` · Fix · config — scope automatic client rewrites to the configuring project
- `877757163` · Fix · setup — offer connection recovery after local authentication fails
- `46dbc21b7` · Fix · setup — retry clients when their setup destination changes
- `5e27c3a82` · Test · setup — avoid shadowing configuration parsing discards
- `e43e7f49b` · Fix · setup — recover from invalid remote endpoints
- `876ca04bc` · Fix · clients — scope Claude registration directories to Unity projects
- `3e769b034` · Fix · setup — revalidate static client headers before completion
- `73789015d` · Fix · connection — keep managed launch controls across port changes
- `bd0c2f200` · Test · clients — assert retryable Claude registration failures
- `41d3cece8` · Fix · clients — compare Claude stdio package references exactly
- `f673817dc` · Fix · setup — cancel skill downloads and roll back interrupted installs
- `ac5205f10` · Fix · setup — launch the uv executable verified by dependency setup
- `2407c5dc3` · Test · setup — isolate executable replacement from package probes
- `664e5bc1f` · Fix · setup — recheck the verified executable before advancing
- `2aa626599` · Fix · setup — preserve neighboring settings and verify managed client profiles
- `df1e6e06b` · Fix · setup — preserve configuration source and flag competing writes
- `7b694bae4` · Fix · setup — reject overlapping package copies before creating staging folders
- `94ba960d0` · Fix · setup — serialize Roslyn publication and retain unresolved recovery files
- `9a4189c91` · Fix · clients — preserve JSON encoding and resolve OpenClaw entries consistently
- `f36261a34` · Fix · setup — revalidate saved client entries before retry and completion
- `5ba95c6bc` · Fix · claude — resolve shared local registrations and probe captured profiles once
- `889c08ae2` · Fix · clients — align Kilo launch arrays and Qwen HTTP endpoints with their transports
- `47d7c2311` · Fix · clients — retain Kilo unregister and show the shared Claude root
- `2da6d2d6e` · Fix · auth — bound active requests independently of long-lived remote sessions
- `8f578db11` · Fix · connection — reuse stored key presence across status polls
- `f6d1ce122` · Fix · setup — remove only declared dependencies before cleaning Roslyn
- `a21286a9b` · Fix · keychain — write macOS passwords through native Security calls
- `0c8154f90` · Fix · config — preserve linked parents and reject linked configuration files
- `05464d0a7` · Fix · setup — discover user Python installations without downloading runtimes
- `943a9b96f` · Fix · setup — share background Codex checks and revalidate delayed writes
- `bced1e290` · Test · credentials — exercise native Keychain writes in lifecycle checks
- `8f964e800` · Fix · credentials — read and write Keychain values in the same process
- `030b8ebee` · Fix · credentials — publish fallback key material without overwriting another initializer
- `9a051d3b2` · Fix · connection — refresh remote key state when endpoint policy changes
- `8b2238023` · Fix · setup — isolate unavailable registrations and recheck pending Codex support
- `81cf3d630` · Test · setup — exercise project-scoped tools across HTTP, stdio and preferences
- `61e4db214` · Fix · setup — preserve concurrent Unity manifest edits during source selection
- `1295c3090` · Test · clients — isolate HTTP field selection from transport and key checks
- `7238946c4` · Fix · setup — reject linked input paths before resolving archive and sample sources
- `5e05c5e19` · Fix · setup — preserve installation progress and recover interrupted skill updates
- `09500d9ad` · Fix · setup — align menu and installer guidance with current Editor labels
- `debaef1d0` · Fix · server — validate the macOS home directory before selecting state paths
- `6832b37a9` · Docs · skill — align script preview limits in both distributed copies
- `5b119a1bf` · Fix · setup — preserve exact local skill filenames under Windows Mono
- `b80f81f65` · Feature · setup — keep client choices and show the next available step
- `9aaa0e2d1` · Build · skills — bundle the corrected script preview guidance
- `38ddacd92` · Fix · ci — verify all three Windows process cleanup variants
- `63b395696` · Fix · tools — observe macOS child exit before releasing the owned process group

</details>

<details>
<summary>Transport, batching and recovery (200)</summary>

- `6ccd96774` · Fix · transport — honor request deadlines during WebSocket result delivery
- `57ebf201d` · Fix · transport — hand off cancelled stdio inventory refreshes
- `17766bde9` · Fix · transport — reconnect after an aborted in-flight WebSocket write
- `80b06a2b1` · Test · transport — verify cancellation with a saturated WebSocket writer
- `02e489e8d` · Fix · transport — wait for the configured project to reconnect
- `a1198c43c` · Fix · batch — preserve native preview envelope rejections
- `f459ef6ab` · Fix · batch — defer unknown limits to the selected editor
- `12de2b662` · Fix · stdio — route native heartbeats by the complete project hash
- `f978f528f` · Fix · stdio — verify listener readiness before overriding a stale reload
- `aef362ac7` · Fix · batch — verify legacy preview rejection rows against requested inputs
- `6838b9ddb` · Fix · transport — verify guarded selection against the live socket
- `675b93f07` · Fix · batch — distinguish native cap and input preview rejections
- `8411aae54` · Fix · transport — keep configured full hashes bound to project identity
- `d5f5bbf7c` · Fix · transport — observe guarded readiness and inventory together
- `de34463f9` · Fix · stdio — preserve confirmed reloads across missing heartbeats
- `44b77d347` · Fix · stdio — preserve caller deadline timeouts during connection selection
- `fba3ddd94` · Performance · stdio — share overlapping full instance discovery
- `d7873c7b0` · Automation · heartbeat — verify same-commit Apple Silicon runner evidence
- `7137b5734` · Automation · heartbeat — settle native evidence independently of unassigned runners
- `c135712b8` · Test · routing — align dispatch probes with current target selection
- `5d65aa70b` · Fix · transport — preserve completed execution on result delivery limits
- `148599ecf` · Fix · transport — list available editors on immediate selection refusal
- `242bb7f51` · Fix · tasks — admit observer cancellation independently of result delivery
- `d1291c8af` · Fix · transport — retain verified completion on HTTP delivery refusal
- `240feface` · Fix · transport — report instance registration time across heartbeats
- `69f5f8cbe` · Performance · transport — resolve explicit stdio selections without a full census
- `bf6e9d937` · Fix · transport — time heartbeat replies from the first sent challenge
- `9d7252237` · Fix · transport — bound editor state reads and keep static resources available
- `f0ce40418` · Fix · transport — limit missing editor lookups to the selected identity
- `3cb9d9728` · Fix · stdio — report uncertain Blender replies after dispatch
- `d157e1fb5` · Fix · batch — preserve native compilation options and job identifiers
- `f3cd9728e` · Fix · stdio — identify requests that expire before dispatch
- `abd0490fc` · Fix · http — preserve the full explicit test job wait budget
- `72644fff0` · Test · stdio — assert Blender resume frame count explicitly
- `92e693f59` · Fix · stdio — preserve pre-dispatch timeouts at the socket lock
- `fc421a3cc` · Fix · http — deliver the last test status at the polling deadline
- `26f493959` · Docs · jobs — clarify test summary recovery during a single poll
- `aa4b74b56` · Fix · batch — admit script verification targets before dispatch
- `9f34c532c` · Fix · batch — reject case-ambiguous verification paths before editing
- `888fad4d5` · Fix · batch — check verified paths under both Editor path conventions
- `9fb051fe2` · Fix · batch — normalize absolute verification targets before comparison
- `c53dea571` · Test · http — restore shared callback signatures after SDK registration
- `740f3c139` · Feature · jobs — encode issuance time in mutation identities
- `449761018` · Fix · transport — preserve selected generations and bounded operation observations
- `dd09dc82d` · Test · transport — verify shared generations and original wait deadlines
- `07c7f458e` · Fix · transport — retain editor identity and deadlines for job observation
- `498e3d41f` · Test · transport — verify request-local selection on the intended protocol
- `c4b66035d` · Fix · stdio — retire completed selections and publish pool tasks before startup
- `90f93f9ea` · Fix · transport — fence discovery and revalidate shared Editor selections
- `dc3550a5f` · Fix · transport — keep hosted discovery independent of local Editor pools
- `1fb81513a` · Fix · batch — retain menu and job fields read by native handlers
- `fa3c04a48` · Fix · dispatch — guard raw mutations and keep script directory identity on older peers
- `1cb3e74f8` · Fix · transport — preserve startup intent across interrupted Editor connections
- `a9e920822` · Fix · batch — preserve identity keys through nested editor requests
- `0b3573c45` · Fix · batch — preserve preview diagnostics before validating delete selectors
- `16744c753` · Fix · jobs — verify submitted identities across tools, batches and CLI follow-ups
- `cbd8300df` · Test · jobs — classify identity checks for every optional wait caller
- `d4f7d5e2c` · Test · http — verify the submitted build ID in deadline checks
- `9d556627a` · Fix · dispatch — validate build guards and bind status replies to requested jobs
- `16adc4c58` · Fix · transport — release legacy event responses by canonical session identity
- `389405604` · Fix · transport — release completed calls before the second queue drains
- `67261dab1` · Fix · bridge — retire pending HTTP reconnects on explicit stop
- `0926638b9` · Fix · batch — validate capture budgets independently of refresh order
- `f4b42f844` · Test · batch — use a named object for the edit-only command limit checks
- `d81a033b4` · Fix · dispatch — preflight member routing and preserve VFX selectors across entry points
- `f9cec342b` · Fix · transport — release late response owners and isolate worker callback contexts
- `c0534cdf3` · Test · transport — check idle SDK messages after follow-up and disconnect
- `8b83419c4` · Fix · transport — bind reload and auto-start retries to their original endpoint
- `4e08dc28f` · Fix · tasks — recover interrupted journal finalization without replaying work
- `5522ec76f` · Test · transport — check idle SDK memory across simultaneous sessions
- `2c66bca20` · Fix · transport — preserve endpoint identity across pending reload notifications
- `57c149e20` · Fix · commands — reject ambiguous animation members before batch dispatch
- `10bb86f1c` · Fix · async — release cancelled preview inputs and selection callbacks
- `e0fae9487` · Fix · stdio — isolate cancelled resource lookups from request context
- `ac45358cb` · Fix · transport — retain unknown outcomes when a resumed catalog changes
- `4ab71851e` · Performance · transport — move large REST and receipt encoding off the event loop
- `02b68959d` · Fix · state — release scan handles and pace verified background passes
- `c11de6e47` · Performance · stdio — check registered editor endpoints in bounded parallel batches
- `f83d5b478` · Fix · transport — release closed session state and surface editor selection errors
- `4de77ee76` · Fix · batch — preserve native GameObject rejections and enforce signed IDs
- `e48c642b8` · Docs · transport — explain legacy Python client response limits
- `265277faf` · Fix · logging — preserve shared Windows logs across interrupted rotation
- `4ce13d8d4` · Fix · routing — preserve HTTP selection errors on resource and inventory calls
- `61ef8c711` · Performance · receipts — coalesce repeated native admission refusals
- `bae6028e7` · Performance · resume — reuse unchanged journal entries and publish stable expiry times
- `bf0b0d135` · Performance · stdio — reuse unchanged heartbeat files between periodic publications
- `fb7830710` · Performance · stdio — coalesce busy receipt attempts on the owning generation
- `830075994` · Fix · receipts — verify coalesced retries against their last durable intent
- `f3a1039f9` · Fix · transport — return retry headers for plugin socket capacity limits
- `dce421170` · Test · process — model boolean preferences in the managed identity harness
- `9e339b64f` · Fix · logging — drain and detach writers when execution logging is disabled
- `60d4f3068` · Fix · stdio — retire launch credentials after confirmed editor exit
- `41a23eff7` · Test · routing — assert useful selection errors on both SDK protocols
- `4682828fc` · Test · transport — verify retry guidance on busy socket admission
- `1ef975a62` · Fix · logging — serialize Windows log rotation across active servers
- `f73941776` · Fix · receipts — settle observed responses before propagating cancellation
- `68e33b793` · Fix · transport — preserve bounded request errors and skip irrelevant metadata scans
- `33b2cc0d4` · Fix · receipts — retain publication facts from oversized canceled import batches
- `9444dd23c` · Performance · transport — stream resume digests and reuse authenticated rows
- `ec1e74117` · Test · stdio — expire job polling after the replacement read starts
- `82fbab17c` · Refactor · server — separate validated REST commands from input failures
- `1194401c7` · Fix · transport — preserve tool and handoff errors across MCP protocol versions
- `9f86f58ef` · Fix · transport — report effective deadlines and retain interrupted delivery
- `71cdc0896` · Test · transport — align standalone fixtures with current command boundaries
- `104058eec` · Fix · server — retain large execute_code replies for project-bound paging
- `8d9330997` · Fix · transport — separate interrupted WebSocket diagnostics from result delivery
- `7cd61d2ac` · Performance · transport — freeze opted-in execution results and preserve decimal receipts
- `be10f12ea` · Performance · server — budget command accounting and release retired stdio targets
- `12db9a8fe` · Performance · server — check resources off loop and page large execution batches
- `f8d694825` · Performance · transport — keep console observations out of the mutation journal
- `484bcdd13` · Performance · server — move large receipt delivery and recovery checks off the event loop
- `8dfee5ace` · Fix · client — include retained response decoding in the assembly deadline
- `922e45bd7` · Fix · transport — preserve queue refusal evidence and retire late WebSocket results
- `3e39cbdd5` · Fix · transport — check elapsed deadlines before WebSocket delivery
- `2ece7b985` · Performance · server — materialize large receipt responses on bounded workers
- `432e72ac8` · Fix · client — join canceled decoders and yield between ready pages
- `4f51d8eea` · Fix · transport — reject invalid JSON and preserve exact script decimals
- `6000b9aac` · Test · transport — exercise deadline ownership with the admission clock
- `96fb8a693` · Fix · transport — record stdio dispatch only at the command body write
- `f28994398` · Performance · client — bound concurrent response assembly before reading pages
- `9624a0388` · Fix · receipts — restore project-scoped paging on replay and lookup
- `b689e2668` · Fix · transport — retain socket writers through bounded cancellation and shutdown
- `87549653f` · Fix · transport — enforce editor deadlines at dispatch and delivery
- `2c4a67735` · Refactor · json — share strict value validation and exercise current model polling
- `09fe1a817` · Fix · transport — validate completed raw JSON values and nested response depth
- `37d523c8d` · Fix · batch — bound accumulated script results before dispatching more commands
- `695f39b16` · Fix · stdio — recheck command ownership before writing the request body
- `5639e4d00` · Fix · transport — preserve cancellation outcomes when the WebSocket closes
- `387e4ce91` · Fix · stdio — bind synchronous first dispatch to the selected session
- `7454ed628` · Fix · batch — count frozen error and history rows before running more commands
- `3bfabe9a6` · Fix · transport — recheck cancellation after checkpoints and before script execution
- `3a8c2304b` · Fix · websocket — stop completed replies when delivery ownership changes
- `d37c5b1a3` · Fix · transport — honor cancellation markers and elapsed progress deadlines
- `2362c33d6` · Fix · stdio — preserve dispatch evidence across interrupted resume headers
- `b0ac7d55c` · Fix · focus — respect intervening Windows input during editor activation and restore
- `750c1b672` · Fix · transport — retain oversized mirrored results through receipt delivery
- `d08197ac8` · Test · transport — distinguish SDK mirrors from independent oversized text
- `145e811c6` · Fix · tools — refuse unsupported keys in batch members and adapter entries
- `3096b7fad` · Fix · server — start Git and PowerShell from fully qualified paths
- `e91561efc` · Fix · stdio — follow a changed Editor launch instead of reporting an authentication failure
- `4db4152fb` · Fix · server — use absolute operating system paths for logs and state
- `80cc2926c` · Fix · editor — validate component aliases before prefab and batch edits
- `03e8fb9f4` · Fix · tools — refuse ignored input and history options before dispatch
- `8ee3cf617` · Fix · ci — check compiler receipts and require specific container refusal evidence
- `f8b2f7fac` · Fix · stdio — select exact stress targets and exercise the current bridge protocol
- `0dca03f30` · Test · stdio — verify timestamps and duplicate keys at the current parsing boundary
- `6e1501a62` · Fix · stdio — retain project identity across admission and command retries
- `ecd6701f8` · Fix · transport — preserve execution outcomes when responses exceed delivery limits
- `4491c4857` · Fix · transport — preserve uncertain execution across oversized SDK and receipt results
- `868bd987b` · Fix · transport — reject duplicate arguments to destructive native commands
- `2b539e837` · Fix · stdio — retain the selected project when the first connection fails
- `dd69636f4` · Feature · editor — show connection progress and prioritize the next available action
- `e8bfb6477` · Fix · transport — propagate operation budgets and classify refresh queue expiry
- `4da89aa33` · Fix · transport — guard related native starts and retain compile evidence on stdio timeouts
- `39b61de8d` · Test · stdio — distinguish socket timeouts from disconnected replies
- `5ef192036` · Fix · stdio — retain pool ownership through retired selections and command resume
- `a23098653` · Test · stdio — isolate pool selection and target validation from earlier sessions
- `df41dde8c` · Test · stdio — separate delayed catalog refresh from foreground reconnect frames
- `746107bec` · Test · http — assert absolute request deadlines at the CLI timeout boundary
- `68a975741` · Test · stdio — expire resume budgets after the peer reaches the wire boundary
- `773079563` · Feature · editor — scope connection health observations to the active session
- `cd17354e7` · Fix · batch — preserve settled omissions and bind test recovery to requested jobs
- `a83dd9a7b` · Maintenance · server — pin the reviewed admission and recovery changes
- `8706bbf04` · Fix · transport — enforce refresh deadlines at final dispatch
- `de19ed433` · Maintenance · server — pin the reviewed recovery and reporting fixes
- `3593aa441` · Maintenance · server — pin the final request budget correction
- `fe880b203` · Fix · batch — reconcile graphics aliases before permission checks and dispatch
- `788cc0d97` · Fix · transport — enforce the original refresh deadline on both REST routes
- `d5812ef52` · Fix · transport — fence source probes and test starts at the CLI admission deadline
- `843fcee80` · Fix · jobs — reconcile transport and member evidence before retrying or settling starts
- `3e542c8bc` · Maintenance · server — pin the reviewed dispatch, job and evidence fixes
- `a066c506a` · Fix · http — identify the selected project in read-only inventory replies
- `1db2c54b8` · Fix · http — preserve the accepting project across batch and compile timeouts
- `0a13ff63d` · Fix · batch — retain native compile IDs and reconcile implicit legacy acknowledgements
- `798f9ec46` · Fix · http — suppress acceptance on a returned pre-dispatch refusal
- `6d5e07f21` · Fix · batch — honor pre-dispatch receipts and conflicting implicit results across wrappers
- `ad59a7b09` · Maintenance · server — include partial batch receipt checks in the pinned source
- `2dc6a6ddd` · Test · http — make the shared admission peer install its own inventory
- `e8346362d` · Fix · batch — discard unverified summary aliases on partial replies
- `0e83014f1` · Fix · batch — settle counts and compile ownership from the final member verdict
- `30750f997` · Fix · transport — resolve addressed jobs by exact project across stdio and HTTP
- `f287cafc9` · Fix · reports — reconcile Player lifecycle, replay and failure evidence across readers
- `dcdcd24d1` · Fix · transport — preserve HTTP diagnostics on missing exact job targets
- `d5ad73374` · Fix · batch — remove summary addresses after final member validation
- `084cc92b1` · Fix · batch — validate compile reads and preserve uncertain refresh addresses on first projection
- `0b7e0dd25` · Fix · reports — apply Player progress and replay checks to end-to-end evidence
- `3ba7fbe3e` · Fix · jobs — bind replayable status arguments to the original build or package owner
- `86f264b83` · Test · transport — check ordinary docs selection at the SDK boundary
- `c83bc6a67` · Maintenance · server — pin the reviewed job and evidence repairs
- `44f5beba9` · Fix · batch — keep compile evidence consistent across failed and skipped replays
- `f023fa857` · Fix · batch — reject missing compile results and retain conflicting row decisions
- `07228a5a0` · Fix · batch — require attempted results and align cleanup observers with public receipts
- `6ec2255fa` · Maintenance · server — pin the reviewed job, routing and evidence repairs
- `fdf0bade7` · Fix · batch — reconcile attempted rows, compile intent and recovery addresses (OPS-186, OPS-188, OPS-202, OPS-203)
- `9863f54f7` · Fix · batch — use confirmed script writes for capacity and final verification (SCRIPT-62, SCRIPT-63)
- `6de0411ab` · Test · batch — exercise historical REST replies with explicit wire envelopes (OPS-186, SCRIPT-63)
- `d4bfb5e96` · Fix · batch — verify delivery, attempted members and recovery instructions before replay
- `8d8e9331a` · Test · stdio — isolate SDK registration from later positional callers
- `e35699770` · Test · http — separate live progress from settled batch receipts
- `f39ad34e4` · Fix · transport — preserve heartbeat cancellation when a socket write finishes

</details>

<details>
<summary>Editor refresh, compilation and test execution (151)</summary>

- `de8b63784` · Fix · testing — preserve NUnit suite failures in job results
- `8c3c1357e` · Fix · testing — recover uninvoked test jobs after admission write failures
- `f8f386d5f` · Fix · testing — keep stdio discovery within the polling deadline
- `726a774e8` · Fix · testing — preserve native ownership when a queued waiter resumes
- `72aaefe71` · Test · testing — isolate NUnit teardown evidence from the editor runner
- `5f43ca758` · Fix · testing — propagate root failures to exported test results
- `d7504f78d` · Test · testing — wait for native admission before checking dispatch
- `68d9d2846` · Docs · testing — explain failed test results and retained pages
- `5a3b86fa9` · Fix · testing — reject explicitly empty test selectors before admission
- `0a0d730a6` · Fix · testing — validate legacy array selectors before choosing an editor
- `c65f387a0` · Fix · testing — reject empty selectors on raw CLI and REST ingress
- `98c0f4de5` · Fix · compilation — scope checkpoint uncertainty to affected generations
- `83213da33` · Fix · testing — count replayed test results once across reloads
- `bd659bd9c` · Fix · testing — preserve decorated NUnit outcomes across replay
- `bb46bdd8b` · Fix · testing — preserve decorated NUnit outcomes in JUnit exports
- `6030eb862` · Fix · tests — retain same-job guidance after a lost status reply
- `1caac2522` · Fix · tests — recognize commandless native status interruptions
- `d7bb2c22b` · Fix · tests — preserve server imports in spawned workers
- `f129cf6b5` · Fix · tests — avoid reimporting irreparable discovery exclusions
- `3893bfcf6` · Fix · tests — verify run admission before saving dirty scenes
- `d7894ba1e` · Fix · tests — preserve truncation evidence through result merge and export
- `33075e837` · Fix · testing — require complete terminal evidence for test exports
- `cff918901` · Automation · testing — run independent project contracts and players on beta
- `7a0c98461` · Automation · testing — remove the duplicate verification project path
- `8dbf2bc34` · Test · preflight — provide the exact Editor in dirty-state checks
- `1313df277` · Fix · tests — retain terminal summaries when failure pages are unavailable
- `507f77543` · Fix · tests — preserve case identity in reusable discovery pages
- `ec45758e2` · Automation · testing — select checkout path checks for shared I/O changes
- `98ab6ae3d` · Fix · tests — retain discovery snapshots for concurrent readers
- `89ae134c3` · Docs · tests — explain discovery snapshot limits and continuations
- `51f052efd` · Fix · testing — return native recovery guidance from job waits
- `0f3296777` · Fix · testing — retain native identities in detailed test results
- `42594ddf0` · Fix · source — preserve checkout transport settings for cold remote tips
- `998ab7223` · Fix · source — preserve URL-conditional transport during filtered fetch
- `8a3b517d5` · Fix · testing — expose scene save policies and per-scene admission evidence
- `f00e477c6` · Fix · wait — retry stdio contention on the pinned socket
- `ad6c1f6c2` · Fix · testing — bind single-case reruns to current discovery snapshots
- `5bda62828` · Fix · testing — reject misplaced case and scene policy options
- `6206c57ea` · Fix · testing — direct case discovery hints to the tests resource
- `dc24d36c3` · Fix · testing — serialize scene preparation handles across Unity versions
- `6d354d124` · Fix · testing — compile force selector checks on Unity 2021
- `1506f26d9` · Fix · tests — retain ownership of admitted native jobs across lost replies
- `cb9b8d1c6` · Fix · tests — keep native job ownership through admission and reply loss
- `2148dc91e` · Fix · tests — preserve raw capability evidence through editor disconnects
- `9ce73471d` · Test · tests — distinguish status budgets from native start admission
- `c7c87d9b2` · Fix · testing — bind job observations and enforce the harness deadline
- `a735da14b` · Fix · testing — bind job receipts and preserve bridge deadlines
- `0c8fe2a89` · Fix · refresh — derive goal satisfaction from the matching compile cycle
- `b707a848b` · Fix · refresh — check compile goals on CLI and batch acknowledgements
- `93bcc5ce6` · Fix · freshness — serialize observations and reject superseded assembly evidence
- `14482c4bb` · Performance · console — stop unpaged reads after the newest filtered matches
- `8df8c95d1` · Fix · refresh — bind compile evidence and retain stop and dirty state across reloads
- `158e8fde5` · Fix · results — verify generation contents before reclaiming test evidence
- `8d90704a2` · Fix · refresh — distinguish first scan from edits and track nested source folders
- `888f7aacd` · Fix · tests — retain distinct jobs and reclaim superseded result generations
- `049c753f9` · Fix · wait — bound retained status diagnostics after lost observations
- `641ff7e9d` · Fix · tests — retain verified results across transient reads and interrupted retirement
- `48b08e296` · Fix · tests — distinguish legacy capability from contradictory freshness evidence
- `4256d7c23` · Fix · refresh — bind scanner coverage to verified roots and manifest bytes
- `f78a71cdc` · Test · results — verify file-backed history across ten published jobs
- `d3ff6162a` · Fix · tests — validate progress before bounded focus activation and guarded restore
- `111b081d1` · Fix · focus — retire inspection waits and restore only observed editor switches
- `7930965af` · Test · freshness — distinguish malformed evidence from native queue refusal
- `eac54e90e` · Performance · source-freshness — bound compiler evidence and share test admission deadlines
- `230e63638` · Fix · tests — bound persisted rows after JSON escaping
- `706679cd7` · Performance · console — measure escaped tail entries incrementally
- `dd4bd3a19` · Fix · freshness — skip excluded discovery entries before probing them
- `4628f4e7d` · Fix · scanner — charge hidden names during bounded directory discovery
- `19effa9ce` · Fix · test-runner — retry release after partial preference acquisition
- `4ad1d5a0e` · Fix · scanner — fingerprint exact file and directory names
- `b2a9ff737` · Docs · freshness — distinguish skipped discovery roots from explicit compiler inputs
- `c0b57fb25` · Fix · scanner — require a verified post-request pass before test admission
- `f690b77c3` · Fix · testing — reap owned stripping fixtures on interruption
- `f3d76a535` · Fix · tests — respect Unity object lifetime in focus and fixture probes
- `f813f40e0` · Performance · tests — defer case identity strings until a discovery row is emitted
- `ae2425761` · Fix · tests — preserve live Editor transports and pending connection recovery
- `f308fbe00` · Fix · server — recover targeted editor and console observations within budget
- `9bf3d0d1f` · Fix · editor — preserve compilation evidence and guide source recovery
- `b169c7496` · Fix · testing — wait for progressing scans and require post-import coverage
- `a83027417` · Performance · editor — stream canonical source digests and sort one snapshot pass
- `8df386fb6` · Fix · testing — reconcile resumed test identities and retain omitted failures
- `2763da074` · Performance · testing — store matching successful runs once and reuse encoded result rows
- `c835f5232` · Fix · testing — retire stale focus nudges before desktop activation
- `ab09f6ab0` · Fix · testing — reuse confirmed imports and preserve test admission evidence
- `f1094d4b9` · Fix · testing — recheck invalidated coverage and report disconnected starts
- `f6064ec1f` · Fix · testing — preserve resumed test counts and manual background settings
- `ba0ca41a7` · Performance · testing — read stored results once per checkpoint and final merge
- `a91429bbd` · Fix · tests — retire pending focus changes across test job observations
- `b716be495` · Fix · tests — surface incomplete run evidence in local JUnit reports
- `96ed8c1de` · Fix · tests — reconcile partial runs and preserve unresolved evidence in JUnit
- `c231e35fd` · Test · transport — synchronize local focus callback assertions
- `a3f10623b` · Fix · tests — suppress focus activation during editor work and stale polls
- `4f711d5b8` · Fix · tests — preserve user focus across shared polls and terminal observations
- `e30b9afd0` · Performance · tests — sample native runner ownership without transient JSON graphs
- `db7ca993e` · Fix · tests — order repeated terminal focus observations until restore settles
- `9c0112ea9` · Fix · tests — reconcile final suite counts and avoid duplicate live rows after reload
- `015f08fcc` · Performance · tests — reuse verified JUnit projections across inconclusive result pages
- `d7385041b` · Fix · tests — drop terminal focus state without a guarded restore
- `a676838c7` · Fix · tests — retire every owned JUnit export revision and its receipt
- `03dcd27f0` · Fix · tests — preserve replay identities and missing outcomes through export
- `5d78b33b4` · Performance · qa — resolve bulk EditMode selections once and verify exact native results
- `3d6e813fc` · Fix · tests — refuse ambiguous native case ids across filtered discovery
- `542cd56d6` · Fix · tests — reconcile repeated callbacks before charging result quotas
- `cf9ddccee` · Performance · tests — run anchored literal groups through exact Unity filters
- `ec71a7cfd` · Fix · tests — preserve bounded bulk selections across queued job reloads
- `534296038` · Performance · source — reuse directory entry types during freshness scans
- `298f5050d` · Test · focus — isolate desktop availability and observe activation tasks
- `171aaa5b1` · Test · tools — cover an unset POSIX search path in the source launcher
- `332903a9d` · Formatting · tests — format the empty shader page regression
- `43a75a71f` · Fix · testing — share the admission deadline with automatic imports
- `5f64f6bd7` · Fix · testing — bound admission callbacks and retain pending compile evidence
- `08c026faa` · Fix · testing — keep observing the original job after transient read limits
- `8c663d698` · Fix · harness — retain compile identity and reobserve interrupted test preparation
- `027ae5daa` · Fix · testing — check deadlines after scene saves and before native test dispatch
- `8e22f48ac` · Feature · editor — organize workspace navigation and restore keyboard focus
- `8c39ecdf0` · Maintenance · server — pin the reviewed test admission fixes and bundled skill
- `1d7185e0a` · Fix · testing — retain compile identity on structured timeouts and reject late evidence
- `97a771a5d` · Fix · harness — trust local compile acknowledgments across terminal and lost replies
- `d8d39d715` · Fix · testing — enforce the admission deadline at the final test start write
- `7618f33be` · Docs · editor — explain selection scope and test admission recovery
- `dc7c463f7` · Maintenance · server — pin the complete test admission and timeout fixes
- `3ab10af41` · Test · server — separate child readiness from bounded process teardown
- `badb26fd0` · Test · reports — verify PNG precision across visual comparisons and regression runs
- `bbca52925` · Test · tools — load Windows junction support only on the native platform
- `24d4be441` · Test · server — verify admission across fractional long-running script scans
- `95d8ada12` · Maintenance · server — pin the verified SDK and transport dependency refresh
- `f910c0df4` · Docs · testing — align PlayMode initialization guidance with native limits
- `0cfca51a8` · Fix · editor — restore keyboard focus to filtered activity rows and handle expired jobs
- `5c5f05139` · Fix · testing — enforce admission at handoff and trace test start phases
- `aad4ba53e` · Fix · tests — bind recovery to the requested job across dispatch, batches and replay
- `875f0c17c` · Fix · compile — bind refresh and batch evidence to the originating Editor
- `42f243043` · Fix · compile — retain wrapper-only Editor generations across follow-up reads
- `5bba631f2` · Fix · compile — check source proof ownership before admission and callbacks
- `1ef1ec61c` · Fix · tests — retire focus for every accepted cleanup spelling
- `aa65c0cf0` · Fix · refresh — prevent refused dispatches from confirming a compile cycle
- `502c03051` · Fix · tests — keep conflicting outer job IDs from authorizing a second run
- `0b92464b0` · Fix · refresh — reconcile dispatch evidence before unwrapping a successful cycle
- `737713f79` · Fix · compile — honor refused and uncertain starts before resolving receipt conflicts
- `69c4ac487` · Fix · tests — keep explicit dispatch uncertainty through retries and replay
- `055e97cf2` · Fix · tests — retain cleanup order until suspended focus reads drain
- `8bd460d40` · Fix · compile — validate every observation before releasing a pending child
- `0a35eb9d8` · Fix · tests — preserve unknown dispatch before legacy status and error conversion
- `1ceb8b787` · Fix · harness — reject unconfirmed source reads from older installed bridges
- `f4640d904` · Fix · compile — require completed transport for retained negative observations
- `69b36293e` · Test · reports — retain a real process interval in loader comparisons
- `e6485bb9b` · Test · jobs — isolate the detached response size check from short waits
- `b05688357` · Maintenance · server — pin the refresh observation fix
- `d1e30ddbc` · Fix · tests — require confirmed delivery before settlement or cleanup
- `425138188` · Fix · tests — bind observation and focus to confirmed job delivery (CLIENT-80, CLIENT-81)
- `94141e0df` · Fix · tests — require delivered replies and matching job ownership before retry or release
- `709d7e2cd` · Test · harness — recheck process liveness when procfs entries disappear

</details>

<details>
<summary>Project analysis and script edits (77)</summary>

- `c3299bf3c` · Fix · diagnostics — capture connection state before opening editor panels
- `a60135c2a` · Test · diagnostics — run preview interaction checks in headless editors
- `d3b3f9f3b` · Fix · diagnostics — explain disabled graph access in the preview
- `4147eb81b` · Fix · diagnostics — allow cold graph status to finish within the preview
- `9e94702c4` · Test · diagnostics — dispatch preview edits through a headless panel
- `d55b650ed` · Fix · diagnostics — read enabled graph status when generating previews
- `70f47257b` · Fix · diagnostics — isolate SQLite probe output in its offline entry point
- `258782323` · Fix · scripts — target methods by their direct declaring type and namespace
- `3c3c54cab` · Test · scripts — grant project-scoped consent in formatting fixtures
- `8d179f2a3` · Fix · scripts — distinguish conversion operators from editable methods
- `e2d9869dd` · Fix · scripts — retain function pointer return type selection
- `e688ea359` · Fix · script — preserve file trivia and class metadata during edits
- `65f8035b3` · Fix · auditor — retain recovery guidance in compact job observations
- `2747e0337` · Fix · auditor — return definitive start refusals without polling
- `b164ad0f9` · Fix · script — preserve insertion intent and plan counted regex edits
- `cbe1cce36` · Fix · script — validate methods within their active declaring types
- `aee0abf6a` · Fix · script — select structural targets with owning assembly symbols
- `cee65300e` · Fix · auditor — observe uncertain starts by their submitted identity
- `b0012e668` · Test · script — exercise prepared commits with path-aware validation
- `d0d3d2b1a` · Fix · script — protect conditional class attribute ownership
- `fda184d27` · Fix · script — keep shared conditional declaration bodies intact
- `6defe9039` · Fix · auditor — preserve proven journal admission refusals
- `b620a1085` · Fix · script — retain attribute ownership across conditional arms
- `a22d2cc86` · Fix · scripting — reject incomplete ranges before reading source
- `dfe46cc2e` · Fix · scripts — bind edit targets through preparation and recovery
- `6664d0738` · Fix · scripts — preserve locator identity through editing, verification and import
- `17c89ed7e` · Fix · scripts — track immediate imports through the compilation handoff
- `3413dad29` · Fix · scripts — bind staged changes and release recovery after external writes
- `f8f8b7115` · Fix · scripts — retire recovery ownership when an applied file disappears
- `659522357` · Fix · scripts — bind edit inputs and prepared bytes to the approved source
- `ea0cb73fb` · Fix · scripts — retain the first recovery conflict across an immediate recreation
- `87900e863` · Test · scripts — exercise staged byte conflicts in the managed publication harnesses
- `6004f0bdb` · Performance · scripts — index edit positions and stream bounded anchor searches
- `e1a7dbc0c` · Fix · scripts — bind edit positions and previews to round-trippable source and bound diff work
- `2c772b957` · Fix · quality — retain completed evidence when job admission fails
- `f15c7c3cf` · Fix · quality — expire cached results before checking job capacity
- `a6c6006cf` · Test · scripts — verify canonical edit options and content-bound range requests
- `1dd53f7ea` · Fix · scripts — reject ambiguous edits and retain committed phases on preview refusal
- `32efb4c86` · Fix · scripts — keep explicit deletions ahead of legacy replacement fallbacks
- `1cf206364` · Fix · scripts — reject null and conflicting payload aliases before editing
- `96a9d1f71` · Fix · scripts — preserve explicit anchors and validate ordered edit inputs
- `dd0fd3128` · Fix · scripts — keep closing anchors outside directive text and C# literals
- `b43081c99` · Fix · analysis — release late exits and retain process identity across reloads
- `2521cbc7e` · Fix · diagnostics — retire superseded installations and resume interrupted cleanup
- `fba97807d` · Fix · diagnostics — settle the job queue when a late analysis process exits
- `10556fb12` · Fix · diagnostics — defer reload cleanup while a verified install is in use
- `f734cc8d2` · Fix · diagnostics — recover retired host cleanup from recorded file ownership
- `552c457ff` · Fix · scripts — keep closing anchors shared across conditional branches
- `9178073f5` · Performance · scripts — inspect assets off the editor thread and retain bounded impact evidence
- `e9ec6e31d` · Fix · scripts — honor C# directive whitespace across declaration and text edits
- `2bb975974` · Performance · execute-code — reuse exact snippet hits before wrapping source
- `6f17ebbd3` · Fix · impact — keep graph coverage and avoid decoding unrelated diagnostics
- `1bd4e5dc9` · Fix · roslyn — preserve earlier assemblies and history exports on repeated saves
- `a07e44b65` · Build · diagnostics — align Roslyn analyzers and reported versions on 5.13.0
- `a04afc4a4` · Fix · diagnostics — keep Unity runtime analyzers out of the host compiler
- `93b1b3457` · Fix · scripting — surface nested invocation errors in execute_code
- `422da975c` · Performance · scripting — compile snippets off the editor thread and reuse Roslyn references
- `b0a0397a6` · Performance · scripting — reuse snippet digests and stop canceled reference preparation
- `27e139971` · Performance · scripting — prepare CodeDom metadata off thread and rediscover restored references
- `c66a60c7e` · Fix · scripting — bind execution replay to stable history entries
- `779e2651d` · Fix · scripting — retry incomplete CodeDom reference selection
- `7e7571979` · Fix · execute-code — revalidate partial references before reusing compiled snippets
- `147af9d72` · Fix · execute-code — preserve replay and safety arguments in batches
- `4b36db681` · Performance · execute-code — reuse unchanged partial Roslyn reference sets
- `9f97a9bde` · Performance · execute-code — probe missing references off the editor thread
- `3b8ef3308` · Fix · execute-code — recheck cancellation before recording pre-execution diagnostics
- `47eed36ee` · Fix · scripting — keep graph impact findings when a failed native observation has no data
- `d3d54229e` · Fix · scripting — restrict change-set cleanup to owned staging files
- `a0682825d` · Fix · source — report unknown module identity for invalid assembly metadata
- `10f6af429` · Fix · scripting — retain serialized member facts and report impact coverage gaps
- `faab159bd` · Fix · editor — preserve source file encoding and newlines across configuration edits
- `3ebe0de6b` · Fix · script — verify SHA and edit replies before trusting path or success
- `a7cb6cad2` · Fix · script — reject refusal and lost-result markers on either edit phase
- `caedebcd5` · Fix · scripts — validate the complete transport receipt before dependent work (SCRIPT-61, CLIENT-78)
- `aa3331084` · Fix · scripts — bind edit receipts and final verification to confirmed writes
- `ad0b9558b` · Test · scripts — match file search receipts to the requested directory
- `5c3b60092` · Test · scripts — verify sequential edits against a consistent preview identity

</details>

<details>
<summary>Reference graph, snapshots and storage (171)</summary>

- `18d420da7` · Feature · graph — page declaration versions within the response budget
- `69c688ff5` · Feature · graph — list user snapshots within the selected project
- `d499a06aa` · Fix · graph — return versions for oversized declaration rows
- `ee2e44414` · Fix · graph — measure compact declaration identifiers at their wire size
- `33a0d961b` · Feature · reference-graph — support passive status reads for diagnostic previews
- `d2f58869d` · Fix · reference-graph — bind named single keys in Addressables loads
- `1783cd39e` · Performance · reference-graph — index saved snapshot history by visibility
- `925e62270` · Performance · reference-graph — capture only new mutation incident edges
- `7341d85dd` · Fix · graph — bind local functions within their declaring block
- `8f5db4f34` · Performance · graph — reclaim abandoned staging rows after worker handoff
- `62abecedf` · Performance · graph — stream label and folder matches into bounded staging
- `cded28e04` · Fix · graph — recognize Unity YAML sources with a UTF-8 BOM
- `2cbca486d` · Fix · graph — preserve the analysis budget for external label candidates
- `39036ca5c` · Fix · graph — preserve proven YAML edges when upgrading existing indexes
- `3467fc64f` · Test · graph — preserve untitled scenes when checking saved dependencies
- `9d05cfb4e` · Feature · graph — report the linked SQLite runtime in storage diagnostics
- `c9adf5298` · Performance · graph — score bounded evidence once while streaming edges
- `2b75e9a00` · Performance · graph — index clean C# compilation candidates
- `83f30ab76` · Performance · graph — seek active diagnostic providers across cursor pages
- `7568fc041` · Performance · graph — reuse reserved pages during storage cleanup
- `3e224abc6` · Performance · graph — avoid redundant writes on unchanged watcher polls
- `902e683f2` · Fix · graph — reserve archive receipts before removing scope files
- `ea8dca3c7` · Performance · graph — batch mutation path admission before native probes
- `e627f5caf` · Fix · graph — resume interrupted archive recovery metadata writes
- `1487d60bc` · Performance · graph — publish mutation evidence from bounded capture pages
- `d80974b18` · Test · graph — forward admission options in census instrumentation
- `867305ef3` · Fix · graph — narrow dynamic key catalog invalidation
- `0edf4109f` · Performance · graph — invalidate cached summaries by aggregate inputs
- `d31aeaf5b` · Docs · graph — clarify deferred traversal cleanup
- `5d5d7a40f` · Fix · graph — preserve C# source lines across newline forms
- `306c5e7a5` · Fix · graph — preserve bounded cleanup for retired observations
- `57e6c212b` · Test · graph — close peer connections and report child process failures
- `37bd13cdc` · Performance · graph — skip identical snapshot rows when access is already proven
- `082c0ecbd` · Fix · graph — resolve string constants within their declaring scope
- `ea8886715` · Fix · graph — preserve parameter scope inside indexers and accessors
- `fbdce8c8b` · Fix · graph — restrict foreach bindings to their iteration body
- `f582f13d0` · Fix · graph — distinguish comparison operators from generic argument lists
- `469f30f47` · Fix · graph — preserve unchanged external source grants
- `bb10407cf` · Fix · graph — recognize compound comparisons in C# call arguments
- `0352a7a14` · Performance · graph — build guarded dependency pages after revalidation
- `b32277c56` · Feature · graph — compare logical Unity references across snapshots
- `350128db1` · Test · graph — isolate pending imports during guarded read checks
- `ac5bb92ce` · Fix · graph — resolve nested C# type arguments before consuming shifts
- `ed1d752d5` · Fix · graph — validate complete C# type arguments before grouping calls
- `f95fd0ed9` · Test · graph — exercise YAML parser cancellation and versioned migration
- `2b47bf7b7` · Test · graph — revoke hosted source authority at the commit boundary
- `c78cf04ad` · Fix · graph — bind bare delegate calls before static imports
- `87e1390ba` · Fix · graph — share nested string scanning with directive filtering
- `6c671c304` · Performance · graph — skip membership invalidation for call-free C# owners
- `34e515372` · Feature · graph — compare same-asset object references in snapshots
- `bb417e6f7` · Fix · graph — constrain delegate shadows to their declaring scope
- `287f820fa` · Performance · graph — invalidate script callers by changed declarations
- `59195bb34` · Fix · graph — bound delegate declarators to blocks and loop bodies
- `84740b613` · Fix · graph — refresh indexes created before local-reference capture
- `f458c69c6` · Fix · graph — follow compound statements when bounding loop variables
- `3af244a01` · Test · graph — verify script and YAML reads during index upgrades
- `e5ab3b828` · Fix · graph — distinguish absent and empty external value maps
- `207037927` · Fix · graph — recognize excluded Resources folder members
- `8c794a9be` · Fix · graph — resolve imports from their declaring namespace
- `1c1436abe` · Fix · graph — resolve inherited receiver members before Unity loaders
- `23dc9f971` · Fix · graph — bind import directives through enclosing aliases and types
- `f188a1378` · Fix · graph — bind loader receivers through enclosing type hierarchies
- `3f4cb3acc` · Test · graph — verify excluded root folder transitions
- `e027418c4` · Fix · graph — preserve ambiguity for policy-excluded key collisions
- `dca778477` · Fix · graph — scope wrapper rule invalidation to code evidence
- `6bb00971e` · Fix · graph — bind C# constant owners by type arity
- `9aa865538` · Fix · graph — match external CSV mapping columns literally
- `c7cf38c45` · Fix · graph — reject nonstandard constants in external JSON
- `c7dc958ce` · Test · graph — distinguish excluded key collisions from candidate evidence
- `1ffd5c996` · Fix · graph — reject non-boolean wrapper rule switches
- `fe25aa419` · Fix · graph — preserve serialized evidence across wrapper edits
- `fea5fea67` · Fix · graph — resolve C# wrapper overloads by method arity
- `9a16fb9e2` · Fix · graph — bind inherited C# members before static imports
- `eb60fa660` · Performance · graph — update Resources catalog order from membership changes
- `3de386c70` · Feature · graph — trace paths between exact Unity objects
- `2855969ea` · Fix · graph — keep unavailable generic inference unresolved
- `961022db7` · Fix · graph — prefer proven non-generic overloads on exact type ties
- `964ff696c` · Fix · graph — recover malformed historical wrapper enablement
- `7bf93cde1` · Fix · graph — resolve exact overload ties on implicit instance calls
- `2a7df75e8` · Test · graph — verify idempotent hosted wrapper imports
- `8c5722792` · Fix · graph — preserve constraint and inherited receiver evidence when rebinding
- `8a6a93f71` · Fix · graph — validate stored configuration and index exact object paths
- `1f33dbab3` · Fix · graph — resolve wrapper types and receivers in their declaring scope
- `eee93c16b` · Fix · graph — invalidate stale catalog resolutions and verify excluded cursors
- `acda0da2b` · Fix · graph — recover oversized snapshot listings and validate cursors before indexing
- `1dd5ed32c` · Performance · graph — restrict grant scans and skip empty runtime catalog work
- `6f412cf41` · Fix · graph — reserve reusable pages for required runtime upgrades first
- `d502b97dd` · Fix · graph — bound commit pages and avoid charging equal snapshot evidence twice
- `93bffc31f` · Fix · graph — defer index retries when remaining pages cannot hold the roots
- `58c707d73` · Fix · graph — bind runtime visibility to target identity and skip empty catalog reads
- `c37d7327b` · Performance · graph — acknowledge unchanged excluded imports without rescanning external files
- `0cb3cffb6` · Fix · graph — bound configuration writes and archive oversized legacy rows by receipt
- `7670c8c3e` · Fix · graph — prioritize path backfills and skip retired capture migrations
- `e0b12285f` · Fix · graph — fence historical snapshots and keep deleted private targets excluded
- `bb1a65ddf` · Fix · graph — bind archive receipts to scope and preserve configuration version floors
- `7e1cbfdc8` · Fix · graph — respect private GUID aliases before publishing runtime edges
- `f8c96e064` · Performance · graph — keep failed index probes deferred across idle periods
- `3e7205f01` · Performance · graph — retain revisions for unchanged hidden Addressables entries
- `29a4510bf` · Fix · graph — leave space for scan metadata when enabling external sources
- `e401ddf76` · Fix · graph — recheck unbound loads and historical visibility on every runtime upgrade
- `74ba5bbac` · Fix · graph — preserve snapshots after retired capture cleanup is deferred
- `57d05f626` · Fix · graph — budget repeated impact hops and optional diff labels
- `f0d840f04` · Fix · graph — preserve unverified archive partials during pending recovery
- `825ccb5dd` · Fix · graph — fence static history when asset identities enter excluded paths
- `190eaed7b` · Performance · graph — seek active runtime providers during admission refresh
- `279bd2879` · Fix · graph — retain restart policy inheritance after history migration
- `07b0afe4e` · Fix · graph — verify recovery scratch contents before archive cleanup
- `f0442d42c` · Fix · graph — preserve receipts under provider pressure and size single hops precisely
- `aa6ba5afe` · Fix · graph — retire verified restore scratch before deleting originals
- `e6149d0a4` · Fix · graph — retain bounded failure summaries across external source outages
- `129949a39` · Performance · graph — publish mutation appends without copying prior evidence
- `3bc770550` · Test · graph — cover interrupted WAL restoration across archive retries
- `846405878` · Fix · graph — size escaped declaration IDs precisely during snapshot comparisons
- `0de193ddc` · Fix · graph — resume archive recovery across destination creation
- `43d4fe64d` · Fix · graph — share cleanup limits with interrupted mutation captures
- `68285f25c` · Performance · graph — count mutation targets when publishing each batch
- `90d951201` · Fix · graph — detach watcher and shutdown callbacks from request contexts
- `d2427b7a3` · Performance · graph — invalidate native owners once per folder readmission
- `5d5a52e1b` · Fix · graph — canonicalize manual asset identities across exclusion and reopen
- `17e46a8a7` · Test · graph — verify readmission across repeated folder scan restarts
- `be81eea4c` · Fix · graph — revalidate exploration grants in bounded reads before delivery
- `2e3740db1` · Fix · graph — bind archive recovery to its destination and bound offline lock use
- `cb7d1d259` · Fix · graph — fence restart policy when prior database ownership is unresolved
- `56905040c` · Fix · graph — resolve policy supersession independently of ledger row order
- `c00357d19` · Test · graph — cover archive interruption before pending publication
- `4d42b3cfa` · Performance · graph — validate published mutation targets in bounded receipt ranges
- `75fa8c5c3` · Performance · graph — stream exclusion decisions and skip unrelated glob prefixes
- `abcf03595` · Fix · graph — batch proof checks and revalidate selected evidence after editor waits
- `c43c14c30` · Docs · graph — describe delivery checks and historical manual endpoints
- `f8202cab4` · Performance · reference-graph — bound publication and restart joins to selected owners
- `42187716b` · Fix · reference-graph — keep loader calls inside construction and guard expressions
- `b1209fe38` · Fix · reference-graph — fence delayed mutation and runtime pages against newer state
- `1047b06d4` · Performance · reference-graph — reset derived rows atomically and prune removed source evidence
- `aa55230bb` · Fix · reference-graph — retire unwatched scopes and release idle storage claims
- `c7dcbad73` · Fix · reference-graph — preserve unaffected evidence across parser and policy changes
- `937dfe86c` · Fix · reference-graph — settle terminal capture pages after concurrent ingestion
- `d62c25098` · Performance · graph — reuse capture metadata from the spool inventory
- `e60ae7c11` · Performance · graph — drop redundant GUID ordering from history trimming
- `a3b124940` · Fix · graph — release undelivered receipts and avoid inline collection on writes
- `19246983f` · Feature · graph — page mutation receipts and reclaim unclaimed automatic history
- `ab7787ff4` · Fix · graph — distinguish migration state from editor policy on restart
- `17646c41a` · Fix · graph — archive empty reservations only when all sidecars are absent
- `cedea4700` · Fix · graph — protect pending waits and preserve cancellation during cleanup
- `123ec1756` · Fix · graph — reclaim inactive write reservations without deleting donor evidence
- `6984a3df0` · Performance · graph — reuse a clean writer during each reconciliation pass
- `9ca9d01a5` · Fix · graph — charge open capture streams against the shared spool limit
- `eef087330` · Fix · graph — reject ambiguous string bindings in guarded switch arms
- `e18de95aa` · Fix · graph — retain storage headroom for live editors after idle eviction
- `2e66004f3` · Fix · graph — charge orphaned automatic receipts to the cleanup budget
- `20be9a8f1` · Performance · graph — reopen current schemas and read claimed receipts beside writers
- `59c9d41f6` · Fix · graph — renew admission before the first tracked mutation after reload
- `5c06bd061` · Fix · graph — protect active scopes while reclaiming idle peer allowances
- `a4cbd6c8a` · Fix · graph — retire stale scope inventories before granting storage claims
- `336803b3a` · Test · graph — verify shutdown publishes a single release inventory
- `99567860a` · Fix · graph — preserve exclusion history and policy revisions across editor recovery
- `5682cf486` · Fix · graph — fence restored collection policies across readers and workers
- `69e42f0d2` · Fix · graph — retire detached first-page handles on the original Editor connection
- `2a05468cd` · Performance · graph — read policy revisions from a transactional partial index
- `48302892b` · Fix · graph — fence late workers and runtime writes against the admitted policy
- `8811afe5d` · Test · graph — make the runtime policy race fixture binding explicit
- `99747b21e` · Test · graph — guard worker proof coverage and runtime stop races
- `022a038ed` · Test · reference-graph — isolate shutdown writes by directory and owner
- `a7eded91a` · Fix · graph — keep interrupted native capture cleanup discoverable
- `fd5773917` · Fix · graph — preserve loader identity when resources move or rebind
- `995efa17a` · Fix · graph — bound Git revision reads when a descendant holds the output pipe
- `5053aa11e` · Fix · graph — preserve interrupted capture files for verified retirement
- `65ad35f35` · Docs · reference — regenerate public contracts and command help for validated inputs
- `f9ac403cd` · Fix · graph — bind recovery decisions to policy content and workspace generations
- `eb83a11f8` · Fix · graph — bind lost-policy decisions to stable donor generations
- `4372d834d` · Fix · graph — separate absent donors from incomplete restored policies
- `83750af12` · Fix · graph — bind unreadable policy recovery to stable bounded database bytes

</details>

<details>
<summary>Verification, selection and evidence (58)</summary>

- `5f61b4348` · Fix · verification — release slots after pre-dispatch hub capacity refusals
- `baf08b858` · Fix · verification — keep dependency checkpoints consistent through export
- `0f77315e7` · Performance · verification — compare slots from changed dependency owners
- `242e4b6f2` · Performance · verification — choose consumer traversal from graph density
- `dec199d3a` · Fix · verification — settle guarded analysis rejected before native dispatch
- `10790285e` · Test · verification — allow long paths in draft boundary fixtures
- `c11c16c23` · Fix · experiments — isolate menu wording from discovery ranking
- `b160cbac8` · Fix · verification — report native test recovery without releasing ownership
- `4337e1924` · Fix · verification — retain owned test recovery in selected check reports
- `61932c03c` · Fix · verification — honor scene save policies across test profiles
- `b373c589b` · Fix · verification — require the exact case before reporting a selected test pass
- `d3988ae90` · Fix · verification — leave foreign failed cases outstanding
- `4876e2170` · Fix · evidence — bind capture replies and verify omitted report details
- `51334285d` · Fix · verification — retain dispatch evidence through cancellation and settlement
- `6276aac4f` · Fix · verification — retain terminal evidence and release unused request state
- `eda41d87c` · Performance · verification — share upstream work and stream sparse consumer masks
- `44012cc17` · Test · verification — bind each query cost sample to its own run
- `9b9e1cff5` · Performance · verification — choose dependency walks by overlap and preserve interrupts
- `5d1b0c14e` · Performance · verification — expand serialized slots one asset at a time
- `addeddce4` · Fix · verification — distinguish local selection gaps from removed dependencies
- `6fa4c4ea6` · Performance · verification — bound consumer walks to the affected ancestor subgraph
- `4ddef891d` · Fix · verification — preserve uncertainty for descendants of excluded types
- `57d3dc956` · Refactor · verification — validate selection identities without capturing loop state
- `284c98c16` · Test · verification — check split blob recovery after an interrupted scan
- `9a5f91b8f` · Fix · verification — require complete unambiguous player state evidence
- `5728da5af` · Fix · verification — preserve dependency endpoint coverage and reject ambiguous slots
- `d81471354` · Fix · verification — require unique typed Unity reference fields for player pairs
- `8c5e58027` · Fix · evidence — compare only complete observations from the same log marker
- `20d4d0a79` · Fix · verification — validate player pair steps against the admitted scenario
- `150ca07e4` · Fix · evidence — bind reused observations and shared comparisons to their marker
- `b714f2ddd` · Fix · verification — match serialized spelling on the parsed field itself
- `d2daac397` · Fix · verification — match component references by their requested owner
- `123246641` · Fix · verification — honor reference type filters and full entity identities
- `fde3ad57d` · Performance · verification — cache immutable script facts across merge trees
- `dcca0654c` · Fix · verification — settle stopped editor processes without replay or false passes
- `6b4893847` · Fix · verification — pin refresh and initial stdio admission to the authorized editor
- `321a99f21` · Fix · evidence — require execution of each mapped NUnit case
- `c699aaa33` · Fix · qa — verify warm project refreshes against pinned inputs and planned changes
- `a59df7f30` · Fix · verification — refuse mapped case names that expand into filters
- `53b80f1de` · Fix · qa — bind owned MCP samples to the running Editor listener
- `009c4669c` · Fix · verification — materialize pair projects from blob bytes under any Git settings
- `fc85190be` · Fix · verification — distinguish resource collections from single loads in merge evidence
- `a89fd94a6` · Fix · verification — honor source object formats and default POSIX program paths
- `c8154bbed` · Fix · verification — isolate the prefab move command from the current directory
- `8f655cba7` · Fix · verification — read authored JSON with a BOM and materialize both Git object formats
- `1dcf188da` · Fix · verification — follow resource aliases and wrappers in merge reports
- `a71257790` · Fix · verification — retain deadline evidence and separate compile identities
- `7ba2a63ae` · Fix · verification — validate candidate GUIDs and reject incomplete history indexes
- `679b88d42` · Fix · verification — bind resumed compile and harness observations to their Editor
- `2f7a1b237` · Fix · verification — reconcile player lifecycle receipts before comparing pixels
- `067609c8b` · Fix · verification — keep contradictory legacy test refusals unsettled
- `666c70d41` · Fix · verification — bind freshness and resumed children to the negotiated editor generation
- `3504f15d0` · Fix · verification — match the player request and terminal ledger before reading pixels
- `1fd39ec7c` · Maintenance · server — pin the project selection, recovery and verification fixes
- `0686b8c44` · Fix · evidence — require matching requested and applied replay controls
- `852409945` · Test · evidence — select replay fixture paths explicitly for type checking
- `d7f485d78` · Fix · evidence — reject contradictory seeded Player captures before projection (REPORT-82)
- `7c9797f7e` · Fix · evidence — enforce standalone mode and scenario identity before projection

</details>

<details>
<summary>Assets, search and packages (38)</summary>

- `f8c7f8ac1` · Docs · assets — align search snapshot limits with the editor
- `e59b6131b` · Fix · assets — preserve pending edits on unchanged scriptable object patches
- `61b814b0d` · Fix · assets — validate growing array elements during patch previews
- `6ee5fbee3` · Fix · assets — require unambiguous prefab component selections
- `19e97063a` · Automation · upm — verify the public Windows install and qualified release tag
- `c06606287` · Fix · assets — preserve accepted edits across ordered patch previews
- `3ee50553b` · Fix · assets — preserve pending edits in material asset files
- `9c4f97d78` · Performance · search — skip resource discovery for tools-only agent pages
- `162496b99` · Test · assets — assert missing texture errors in the command response
- `a5316f535` · Fix · asset — preserve GUIDs across case-only moves
- `5d48d3cde` · Fix · asset — compare importer arrays by serialized values
- `2bb063d1f` · Fix · asset — preserve occupied clip and physics material destinations
- `03fb189d4` · Fix · import — preserve pending audio and sprite importer edits
- `3c5b7e819` · Fix · scriptable-object — verify target identity before patching
- `b1e4fcca4` · Fix · packages — retain submitted query identities across lost replies
- `57e1a41e8` · Fix · packages — preserve query IDs on dispatched delivery failures
- `48a1206ad` · Fix · packages — require registry selectors to identify one row
- `e9a66ff35` · Fix · packages — treat null registry selectors as omitted
- `23dd2a5db` · Fix · packages — share package identity parsing across admission and recovery
- `10e5f9cdd` · Fix · packages — correlate mutating jobs before dispatch
- `d94483b08` · Fix · packages — preserve null payloads in scoped registry selectors
- `7548a9a03` · Fix · packages — retain mutation bindings after result eviction
- `72d4d028f` · Docs · packages — document the mutation recovery window
- `543e63b22` · Fix · asset — protect pending edits when saving shared asset files
- `bb767ddeb` · Fix · assets — guard file ownership across copy and rollback saves
- `aeb89f3c0` · Fix · assets — recheck file identity and dirty siblings after edit callbacks
- `0977d0ded` · Fix · assets — preserve peer changes across ScriptableObject replacement and rollback
- `c2550f350` · Fix · packages — preserve registry bytes and expose interrupted publication recovery
- `075af993d` · Performance · assets — retain compact immutable metadata rows between search pages
- `3e878e116` · Performance · search — count matches while retaining only the requested page
- `d914bdc36` · Docs · assets — regenerate snapshot lifetime references for both search tools
- `e308602cb` · Performance · search — skip known line boundaries and bound excerpt copies
- `6124b3fbe` · Performance · assets — reuse verified parent folders within synchronous discovery
- `816843ba9` · Fix · assets — require exact bare names and reject missing renderer materials
- `5bafef99b` · Fix · download — observe late name lookup faults after cancellation
- `be187a4e3` · Performance · assets — bound folder reuse and revalidate search paths before publication
- `2fc22d085` · Test · asset-gen — verify tracked ZIP preparation before staged import
- `866a9cd04` · Fix · asset — reject unused deletion filters and report existing folders accurately

</details>

<details>
<summary>Addressables, localization and input (29)</summary>

- `a73395e9d` · Fix · localization — expose retained metadata on empty translations
- `3af906d3c` · Fix · addressables — check folder-derived keys before renaming entries
- `259952140` · Feature · input — page all Input Actions rows and expose action configuration
- `bdc47d074` · Fix · addressables — validate profile edits across inherited descendants
- `dd41a6979` · Feature · localization — preview and guard localized asset entry edits
- `b6db661b6` · Test · localization — check the installed AssetTable editing capability
- `1522e9548` · Feature · addressables — preview and guard registration of existing assets
- `32bb9a049` · Fix · localization — reject conflicts with inherited Addressables keys
- `c0c0a7e03` · Fix · localization — preserve pending sibling edits during asset saves
- `3c3583f68` · Fix · addressables — project folder keys without touching cached entries
- `136f968a4` · Fix · localization — require persisted inputs for matching asset entries
- `4923a4401` · Fix · addressables — resolve folder GUIDs across Unity versions
- `93e5faf19` · Fix · addressables — bind reference coverage to actual serialized types
- `715c55017` · Fix · addressables — check implicit prefab keys and entry capacity before registration
- `be8c8821d` · Feature · addressables — support large catalogs with bounded group membership pages
- `3038c1147` · Fix · addressables — identify skipped fields in scoped verification
- `c31a5c9f0` · Performance · addressables — reuse verified snapshots and index sorted group members
- `1d7323d19` · Test · addressables — exercise the native catalog limit and last page
- `31e2ffdba` · Fix · addressables — reject Player Data boundary changes before mutation
- `630221db1` · Feature · addressables — page bounded read-only snapshots in the Editor
- `ef60547bc` · Performance · addressables — encode detached catalog snapshots off the Editor thread
- `4b7730fdc` · Test · addressables — release replacement fixtures after domain reload
- `93928a2cc` · Fix · localization — enforce fallback depth across shared locale chains
- `90b1cc7af` · Performance · addressables — bound live preflight and validate move growth before undo
- `c2ae02e50` · Test · addressables — exercise native moves at the exact snapshot byte limit
- `04490b73e` · Fix · inputs — reject conflicting script edits and command selectors before dispatch
- `b155da7f8` · Fix · input — retain complete undo groups within the file snapshot budget
- `ca11e0088` · Fix · input — retain touch identifiers in batched commands
- `93431ef79` · Test · input — exercise raw packets on both supported routing APIs

</details>

<details>
<summary>Scenes, components, prefabs and Editor state (97)</summary>

- `d6aa02f2c` · Fix · scene — validate lifecycle selectors during tool preparation
- `1340b8e1f` · Docs · scene — align the creation example with the editor contract
- `6191c5148` · Fix · scene — detect static flag changes before applying structural plans
- `2d0878dde` · Fix · prefabs — count remaining GameObject property overrides
- `f9b5e4bf5` · Fix · scene — identify the owning scene in hierarchy pages
- `d57f79cdb` · Fix · prefab — restore source links when prefab creation fails
- `158b7c458` · Fix · prefab — protect linked sources from overlapping overwrites
- `6bfc40ee9` · Fix · editor — honor pre-cancelled prefab reads and validate additive hierarchies
- `660a8b2b8` · Test · scene — exercise additive hierarchy reads with saved fixture scenes
- `a2bdee486` · Fix · scene-edits — compare expected values at native precision
- `e45c27349` · Fix · gameobjects — reject ambiguous single-target mutations
- `581e34569` · Fix · gameobjects — detect ambiguous mixed selectors in native batches
- `9a2c51b0a` · Fix · editor — keep connection URL edits bound to their scope
- `ad657cce0` · Fix · editor — keep local launch diagnostics available after exit
- `b6b2e594a` · Fix · editor — preserve access to full local launch logs
- `4503c7674` · Test · editor — drive URL commits through real focus changes
- `149e642b6` · Test · editor — await completed local server probe samples
- `aba6e997d` · Fix · scene — honor all selectors before scene repair and lifecycle edits
- `ad44326a1` · Fix · gameobjects — reject ambiguous secondary edit targets
- `31c108491` · Fix · scene-edits — restore inherited prefab properties on receipt undo
- `2387e91a5` · Fix · prefabs — bind inspected hierarchy targets to the asset revision
- `ebb407954` · Fix · gameobjects — preserve explicit transform precision
- `baf44d1a5` · Fix · scene — reject blank selectors before validation preflight
- `1da8db648` · Fix · gameobjects — round-trip exact integer secondary selectors
- `acba04311` · Fix · scene-edits — preserve explicit overrides equal to the prefab source
- `09a014013` · Fix · gameobjects — keep repeated world rotations from dirtying scenes
- `89a917578` · Fix · scene — skip unchanged fields before recording undo
- `c589d4b01` · Feature · prefabs — guard selected override writes with reviewed field values
- `a697bda60` · Test · scene — cover undo when prefab source matches the override
- `65e495854` · Fix · scene — restore local prefab axes after reverting inherited values
- `8f326172f` · Test · scene — save owned scenes before checking mixed edit dirtiness
- `7e153336b` · Fix · prefabs — skip unchanged guarded root fields and undo receipts
- `aed362810` · Fix · editor — explain policy-excluded reference queries
- `741e40fac` · Fix · prefabs — remove components before adding their replacements
- `05926e653` · Fix · prefabs — verify saved hierarchy targets by asset object identity
- `5f4c930c2` · Fix · prefabs — preserve required components while replacing providers
- `165c77a22` · Fix · prefab — preserve small authored transform changes
- `7538f042e` · Fix · hierarchy — publish the native cursor lifetime
- `7fc3853bf` · Fix · editor — require unique targets for graphics and physics edits
- `2e669f038` · Fix · editor — honor Unity null semantics in asset and camera lookups
- `91abea58a` · Fix · editor — preserve pending assets and enforce scene mutation targets
- `f5de0db75` · Fix · editor — retain target identity and scope across object selectors
- `05f7086bb` · Fix · editor — preserve batch selectors and reject ignored mutation inputs
- `1e25d6d3e` · Fix · editor — preserve reload evidence and fence stale canvas selectors
- `993c6bda5` · Fix · editor — discard stale connection probes and queued client settings
- `03620ed52` · Fix · gameobject — reject destructive selectors that would default or be ignored
- `9e0fe0939` · Fix · editor — bind hierarchy paths and camera targets to eligible objects
- `d8a4cc58f` · Fix · gameobject — preserve empty component lists and preview diagnostics on create
- `bc0e03ff7` · Fix · gameobject — preserve prefab destinations and undo owned mesh creation
- `488a8c4c7` · Fix · editor — preserve nested binding ownership across rollback and redo
- `a81846e3e` · Fix · gameobjects — resolve parsed date names and exercise action-specific inactive edits
- `94ec2f5a5` · Performance · editor — bound fuzzy property distance storage and skip impossible matches
- `bab6f540f` · Fix · play — recognize published terminal reports before retrying retention
- `f53d77f32` · Test · editor — isolate busy and idle samples during local probe recovery
- `08884f511` · Test · editor — exercise camera save callbacks and result eviction over reload
- `821d35728` · Fix · editor — preserve adopted panels and occupied asset destinations
- `342867cb4` · Performance · scene — bound structural impact and retire stale previews on idle and close
- `cdbb8757c` · Test · components — exercise valid and conflicting mutation selectors separately
- `48c2fb8c2` · Fix · components — preserve partial values and validate nested reference ownership
- `dec85a230` · Fix · components — validate collection members and persisted asset references
- `cd4c106d2` · Fix · editor — emit executable macOS focus scripts
- `0ee18b555` · Fix · editor — identify Windows listeners by their TCP endpoints
- `db0e655bb` · Fix · editor — share the project-scoped tools preference across transports
- `00080d527` · Fix · editor — report the actual Game View and hierarchy limits
- `d0db17b19` · Test · editor — exercise capture and import guards with valid action fields
- `be35094db` · Fix · editor — respect the current stage and guard scene edits during play
- `6078dc5ae` · Performance · editor — expire placement previews and hash captured state
- `662fc711f` · Fix · editor — evict the oldest game view restore token
- `6834c8f1e` · Fix · editor — reveal provider credentials and actions after layout
- `3c51c0134` · Fix · scenes — verify the actual active scene across selection and recovery
- `c1e4a2e8b` · Fix · editor — respect Unity null semantics and retain legacy projector checks
- `3843fb67b` · Fix · prefabs — skip transient renderer hierarchies during material persistence
- `cc76a61ba` · Fix · components — isolate native property edits and protect cached scene materials
- `3b14f6176` · Fix · inspection — read native Unity values and skip unavailable component getters
- `166b7be61` · Fix · prefabs — track moved objects and verify particle materials across stage saves
- `5a65a6dfa` · Fix · editor — preserve live process leases across Unix clock skew
- `f5136968d` · Test · editor — invoke the current package request coroutine on failure
- `ae2023d70` · Test · editor — exercise placement expiry and named camera capture without focus changes
- `6245124b1` · Performance · hierarchy — reuse verified root order across independent scene searches
- `c05e8463e` · Fix · components — write detached curve and gradient changes back to native owners
- `70e67087b` · Fix · hierarchy — reject incomplete filters in compound scene searches
- `d3e3cf871` · Test · components — exercise native trail keys through game object edits
- `ef528d3b3` · Fix · probuilder — enforce mesh revision guards across flat and batched edits
- `4c92f6552` · Fix · capture — validate window requests before changing editor focus
- `19bd6d5eb` · Fix · scene — prepare the Game view only after composited capture admission
- `4b4c447fa` · Fix · editor — centralize invariant serialization and input validation
- `afa1a2f42` · Fix · editor — bound process waits when descendants retain output handles
- `03b6b6847` · Fix · editor — preserve invariant job and component values across project cultures
- `c25b6784d` · Fix · editor — preserve textual JSON inputs through nested parsing
- `517fb6860` · Fix · editor — refuse ignored arguments before scene and asset operations
- `3e4b84ddc` · Fix · components — reject duplicate fields and type-conflicting aliases before dispatch
- `3e1fb4fa7` · Fix · components — accept digit separators only for numeric properties
- `7d2901124` · Test · probuilder — resolve face metadata and check valid color writes
- `0a567dec6` · Fix · editor — explain which tools bulk activation leaves disabled
- `d2a062369` · Build · unity — refresh Input System and cover Hold actions across BeforeRender
- `2e0a4704e` · Fix · prefabs — verify created materials and recheck rollback dependencies
- `df9c9e156` · Fix · prefabs — retain variant parents and verify material slots at final publication

</details>

<details>
<summary>Animation, sprites, Timeline and physics (62)</summary>

- `cca9546d5` · Fix · sprite — reject ineligible clips before slicing
- `9ab3957c8` · Fix · sprite — preflight clips against the resolved slice grid
- `ba1a9a2a4` · Fix · animation — honor clip file IDs on curve and event writes
- `d81f42e29` · Fix · animation — reject blend tree edits outside the selected controller
- `a630a3d56` · Fix · sprite — reject duplicate clip destinations before setup
- `d8644f77c` · Fix · animation — reject conflicting clip file ID aliases
- `3340bd8e6` · Test · animation — preserve scalar keyframe arrays in write regressions
- `f01c85bd6` · Fix · animation — preserve revision-bound main clip selection
- `0ac25ec3e` · Test · animation — assert controller validation errors before mutation
- `38f6957ed` · Fix · animation — reject explicit null controller parameter defaults
- `fa9d850bb` · Fix · animation — resolve exact clips before assignment or conversion
- `3a4bfcb49` · Fix · animation — preserve unsaved edits in sibling subassets
- `c24d44aac` · Fix · animation — preserve explicit blend tree thresholds
- `473299a08` · Fix · animation — restore curve revisions when saved limits are exceeded
- `5438b9d55` · Fix · animation — validate curve size before changing the live clip
- `352e37059` · Fix · physics — remove one joint when a type is specified
- `bb54ec040` · Fix · animation — reject unsupported transition condition modes
- `232dc5be4` · Fix · sprite — expose the frame order used by animation clips
- `2e013302a` · Fix · animation — preserve null transition condition placeholders
- `2f6f32416` · Fix · sprite — preserve clip order and inspect native sprite assets
- `ac8f9f186` · Fix · timeline — preserve pending asset edits and expose GameObject bindings
- `5a3349541` · Test · timeline — reopen saved bytes under a fresh asset identity
- `41200453f` · Fix · animation — preserve pending edits when extending controllers
- `5a2597c3a` · Test · animation — cover saved and pending controller creation paths
- `9fd7f2675` · Fix · animation — protect pending edits when changing controller layers
- `7d938d434` · Fix · animation — preserve pending edits on selected clips
- `4ed17b713` · Test · animation — verify pending curve undo before retrying deletion
- `6e1ca7f58` · Test · animation — cover pending edits when saving animator controllers
- `a2e8011cc` · Fix · animation — protect pending controller edits when authoring blend trees
- `2e0b2154b` · Fix · animation — guard graph edits and parameter defaults before saving
- `b27fe52b4` · Fix · animation — use the default blend type for a null string token
- `64ec6ad48` · Fix · animation — refuse conflicting revision and layer selectors before writes
- `bb3cdfa24` · Fix · animation — preserve layered options and validate native aliases
- `f9c482616` · Fix · atlas — preserve v1 dirty-file diagnostics for every writer
- `1ea1d635f` · Test · physics — cover every mutation search method and simulation refusal
- `aaf86a7aa` · Fix · physics — reject invalid scalar and material inputs before mutation
- `fcbde293f` · Fix · animation — preserve selector evidence across command envelopes
- `2ddc166c3` · Test · animation — preserve scene assignment and undo on selector refusal
- `8c53d4f32` · Test · animation — distinguish guarded actions and conflicting raw targets
- `e2c966e56` · Test · physics — exercise native simulation result selectors with JSON tokens
- `3170f0bc2` · Fix · animation — recheck shared clip owners at the save boundary
- `0b706cd7b` · Fix · animation — remove unshared blend trees with their states
- `c0c63eff9` · Fix · sprites — preserve live clip and controller references on rebuild
- `7e1e96300` · Performance · sprites — index subasset names once per geometry read
- `9be51cc98` · Fix · physics — reject ignored add_joint configuration fields
- `528d21640` · Fix · physics — record simulated body poses and restore Edit Mode stepping
- `dee4fc7c5` · Fix · timeline — restore preview state before saving its owning scene
- `6ab6d6334` · Fix · animation — persist raw Euler curves and retain targeted preset poses
- `845b3603e` · Fix · animation — distinguish synced layers from editable state owners
- `54c5216c0` · Fix · sprites — retain authored metadata when slicing an existing grid
- `7c0748b60` · Fix · animation — reject Euler curve writes shadowed by quaternion bindings
- `ef7806648` · Fix · sprite — preserve dirty controllers and shared animation sub-assets on rebuild
- `07117609c` · Test · animation — reload saved controllers after undoing blend tree creation
- `ca43b3804` · Fix · physics — preserve joint settings across partial drive and property updates
- `9041b6b1f` · Fix · animation — retire detached blend trees without breaking shared references
- `6f12f072a` · Fix · editor — retain indirect animation references and shared renderer features
- `a78ff770e` · Fix · editor — reject ambiguous component and prefab mutation targets
- `369695ee6` · Fix · assets — preserve shared subassets across saved and dirty references
- `0aa5b31ce` · Fix · animation — validate clip and layer edits before changing controller state
- `4467de60e` · Fix · animation — preserve serialized references to retired controller subgraphs
- `2a8fa710c` · Fix · animation — refuse referenced graph deletions and exercise valid mutation requests
- `b2c6563a1` · Fix · recording — serialize draft operations and isolate late observer failures

</details>

<details>
<summary>UI, graphics and effects (78)</summary>

- `4c7731f77` · Fix · material — preserve pending edits before saving material properties
- `968dcb4d1` · Fix · material — isolate generated renderer colors on change
- `e418b7a9e` · Fix · material — require a writable shader color before generating materials
- `93c0a89a9` · Fix · material — validate shared assets before renderer fallback assignment
- `adeaee3c0` · Test · material — assert atomic failure for missing direct textures
- `7d2a5c817` · Test · ugui — verify selection refusal uses one scoped session snapshot
- `8d6bce1b0` · Fix · ui — require an unambiguous document target before detaching
- `8e035385d` · Fix · ui — preserve explicit asset paths when detaching documents
- `962a1e8b5` · Fix · material — disambiguate renderer mutation targets
- `d514ea187` · Fix · texture — preserve unsaved importer edits during updates
- `0cfdbb6ed` · Test · material — verify renderer slots by persistent asset identity
- `cb30446f5` · Fix · material — preserve occupied material destinations
- `38bb0c824` · Fix · material — resolve explicit shaders before creating assets
- `bc664e24d` · Fix · camera — resolve camera selections before editing
- `e963bbe0b` · Fix · graphics — preserve persistent effects when unlinking volume profiles
- `95c920066` · Fix · graphics — isolate reflection probe bake destinations
- `fb9723feb` · Fix · graphics — require an unambiguous volume before editing
- `f698879e6` · Fix · texture — preserve source bytes for pixel-identical updates
- `acdc36397` · Fix · vfx — preserve child playback when changing emitter duration
- `a4d8c75ce` · Fix · vfx — honor component indices and exact graph asset paths
- `d9d10af3d` · Fix · graphics — validate complete effect definitions before volume creation
- `19ec406b6` · Fix · terrain — compare native samples and resolve layer subassets
- `27ccf79fb` · Test · graphics — save the fixture scene before opening another probe scene
- `a66ef1f63` · Fix · graphics — distinguish volume components on a shared GameObject
- `74b810aee` · Test · vfx — verify indexed component selection over the public SDK
- `5088b4d56` · Fix · graphics — resolve feature identity and save its owning asset
- `3767dc194` · Fix · ui — isolate deferred panel captures and preserve reattachment state
- `288e1ceb5` · Fix · camera — retain field names and distinguish explicit repaint budgets
- `f61fa0109` · Fix · shader — bind page contents and UI source receipts to the saved bytes
- `e873afb5e` · Fix · ui — bind source patches to complete XML attribute names
- `a2513ca17` · Fix · ui — locate UXML value spans without scanning whole documents with regex
- `bc5b41ce2` · Fix · capture — honor single-camera cancellation before image publication
- `d7e13bf50` · Fix · ui — keep live panel targets untouched during immediate capture
- `0d9b00e2f` · Test · ui — verify shared panel saves across capture and publication failures
- `bb9be7fb0` · Fix · ui — reserve capture ownership across setup and teardown callbacks
- `ce5cfb8cb` · Fix · materials — preserve shared consumers, occupied paths and single-step undo
- `0099c3f41` · Fix · capture — keep temporary cameras out of saved scenes
- `6c917c35c` · Fix · material — verify renderer selection and slot ownership after asset import
- `d682c033a` · Fix · capture — preserve camera bindings across saves and render callbacks
- `248971538` · Fix · materials — preserve shared and persisted consumers across edits and rollback
- `ea2dce2b0` · Fix · materials — honor render textures and adoption between delete callbacks
- `7d5e16a5c` · Test · materials — classify the search alias and refresh the generated reference
- `e5a684398` · Fix · materials — preserve renderer ownership across prefab and stage saves
- `647585e2e` · Fix · materials — validate complete property requests before creating assets
- `2aab7d570` · Fix · materials — guard imported bindings and validate the final creation shader
- `cae9dd364` · Fix · texture — preserve explicit CLI options and omit request echoes
- `9665d716a` · Fix · texture — reject blank import sources before generating pixels
- `790b36fbf` · Fix · graphics — record lighting undo and reject empty skybox updates
- `cd749cb76` · Fix · camera — avoid focusing the Game View for named captures
- `d01825ad3` · Fix · camera — assign stage ownership before Undo and reject ambiguous targets
- `b2e93e64d` · Fix · vfx — validate particle values and renderer choices before mutation
- `d30364768` · Fix · shaders — reject orphaned metadata before creating assets
- `4ea5066e9` · Fix · textures — preserve source precision and report lossy JPEG edits
- `69e656173` · Fix · probuilder — bound merges and preserve shared materials and child poses
- `887bf87a0` · Fix · materials — reject imported render edits and unsupported assignment modes
- `48aa33d52` · Performance · ui — read frame alpha in place and downsample before disposal
- `22b696a43` · Test · probuilder — require the shared material preservation regression
- `69c70805f` · Performance · materials — skip large value arrays without copying small iterators
- `cc6ff3f37` · Fix · ui — respect disabled canvases and reuse device profile observations
- `22a17548a` · Fix · camera — validate target scenes before creating or configuring cameras
- `5c8ce866d` · Fix · vfx — select shipped templates deterministically and report the copied path
- `81ae66c14` · Formatting · ui — align canvas profile checks with the pinned formatter
- `772c7b4a5` · Test · vfx — verify ordered template selection at the active lookup
- `a0ced1cb9` · Performance · vfx — account for exposed property page limits without repeated serialization
- `1e6a13ed2` · Fix · materials — honor explicit color ranges in direct and batched requests
- `3502c0e15` · Fix · graphics — retain skybox verification when all properties are refused
- `18c91c5e7` · Fix · materials — protect exposed and animated consumers during reuse and rollback
- `b433b40e2` · Test · materials — classify the color range alias for batch dispatch
- `d4a88f7a2` · Test · materials — verify saved shader edits before render state changes
- `5c65a0434` · Fix · tools — validate physics and graphics settings before applying changes
- `b4531192d` · Fix · camera — reject invalid changes before camera creation and configuration
- `2c4446d6a` · Fix · editor — validate mesh and effect values before mutating native state
- `141f63776` · Fix · ui — preserve stylesheet source bytes and validate UI targets before writing
- `9b46c5981` · Fix · editor — detect aliases that address the same physics or graphics property
- `2847536bd` · Test · ui — verify sidecar ownership before creating panel assets
- `5c2feffe0` · Fix · camera — frame scene view captures at supplied coordinates
- `0ee6b036f` · Fix · ui — register stylesheet dependencies before linking existing UXML
- `a831797a6` · Fix · graphics — preserve bake mode and renderer type across batch aliases

</details>

<details>
<summary>Media generation, audio and Blender (32)</summary>

- `dfdc0c1de` · Test · audio — verify the native importer rejection diagnostic
- `493a91541` · Fix · audio — reject ambiguous playback targets
- `07d053d5e` · Fix · assetgen — persist and retry verified journal retirements
- `b1f83efc0` · Fix · assetgen — persist interrupted jobs and retain receipts until cancellation is durable
- `927d48c7a` · Fix · assetgen — stage terminal ordering before replacing a receipt at capacity
- `ae886f79b` · Fix · assetgen — remove abandoned journal stages after confirmed publication
- `4380e4867` · Fix · assetgen — honor durable job displacement when restoring session history
- `a16f95b2c` · Fix · assetgen — retry busy checkpoints before restoring or admitting jobs
- `94a6aacd1` · Fix · blender — stage imports off-thread and expire aged bridge exports
- `a06d04ae7` · Fix · asset-gen — clear retirement state when reopening a job journal
- `0b4a552e4` · Fix · asset-gen — resume transient reads without resubmitting paid work
- `69a6e387c` · Fix · asset-gen — preserve checkpoint compatibility across package reloads
- `b28ca91c7` · Fix · asset-gen — report the aggregate archive inspection budget before extraction
- `d74307d19` · Fix · blender — await model preparation and retain late cancellation results in batches
- `4dceb88ce` · Performance · asset-gen — search JPEG scan data in buffered blocks
- `6ec517f9f` · Performance · asset-gen — stream artifact digests through Windows CNG with a portable fallback
- `2716dcdf3` · Fix · asset-gen — preserve replaced outputs and reclaim partial rollback reservations
- `c6b933b4c` · Performance · asset-gen — bind model admission to verified worker publications
- `84a76ed0f` · Fix · asset-gen — retain confirmed removals across disk budget retries
- `88e3cae74` · Fix · asset-gen — track staging ownership and bound deferred cleanup probes
- `448e98065` · Refactor · asset-gen — publish only inventoried files through the production model path
- `d3ad0ae02` · Performance · asset-gen — prepare model archives off-thread and verify publication ownership
- `da17a5e22` · Performance · assets — hash model and UI text in blocks and skip geometry token arrays
- `0a5313171` · Performance · assets — parse model geometry directly from a reusable character buffer
- `6fd74c73d` · Fix · asset-gen — retire unpublished zip output off the editor thread
- `37ee81859` · Fix · asset-gen — drain late zip validation results and their private rollbacks
- `2d7d0e76a` · Fix · asset-gen — retire local model preparations across reload and shutdown
- `4a1055571` · Fix · blender — drain private export staging after nested model readers on reload
- `87f3b4207` · Fix · asset-gen — preserve provider choices and reconcile generation and import outcomes
- `530ad2a44` · Fix · blender — retain the export budget and report uncertain delivery after timeouts
- `3b986ea7b` · Test · blender — assert import budgets on encoded HTTP requests
- `d035fb8ec` · Test · blender — check request cardinality explicitly under Pylint

</details>

<details>
<summary>Play scenarios, standalone Players and reports (120)</summary>

- `fd15db12d` · Fix · scenarios — retain completed suite IDs after report failures
- `e2138f6a8` · Fix · scenarios — restore a completed shutdown checkpoint
- `e174e8aca` · Performance · scenarios — read compact report headers when browsing history
- `c5dd14107` · Fix · scenarios — validate dataset identity when listing report history
- `f502cedf0` · Fix · scenarios — reject truncated legacy history and timestamp overflows
- `7cbca05ff` · Test · scenarios — cover the focus action in the editor picker
- `5ef5dbaa2` · Fix · scenarios — validate history times against bounded iteration evidence
- `4feb3e3ae` · Fix · scenarios — identify compact history with an explicit storage marker
- `16a3a02fc` · Fix · scenarios — preserve the stored report schema for older editors
- `b83e5a922` · Fix · play-scenarios — preserve date-shaped strings in soak reports
- `0916a38d9` · Fix · play-scenarios — track active scene through preflight
- `65f1e6ec3` · Fix · play-scenarios — support event and scene actions in the editor
- `18c7cfb3c` · Fix · play-scenarios — recover report exports after writer exit
- `6ea586edd` · Performance · play-scenarios — checkpoint completed editor step blocks incrementally
- `dee876eb9` · Fix · play-scenarios — retain recovery ownership while reports are unreadable
- `36ae19cb1` · Test · play-scenarios — verify preflight against two saved additive scenes
- `a8fafa613` · Fix · play-scenarios — retain owned report export guards
- `04aa3a76a` · Fix · play-scenarios — preserve verified native soak timeouts at the launcher deadline
- `fd178ba90` · Fix · play-scenarios — retain the executed step while player progress settles
- `e28d9ef2e` · Fix · play-scenarios — retain the suite deadline as the termination cause
- `157289de8` · Fix · play-scenarios — compare replay checkpoints using native scalar semantics
- `109bb6b30` · Fix · play-scenarios — report suite timeouts during player admission
- `be9ec25db` · Fix · play-scenarios — preserve seeded player cancellations before execution
- `1174ea68a` · Feature · play-scenarios — page compact scenario and suite report histories
- `971256388` · Fix · recording — return rejected starts without polling the active job
- `22a3da014` · Fix · play-scenarios — partition flakiness by effective run settings
- `f95f9e1d1` · Fix · play-scenarios — preserve native outcomes on suite launcher errors
- `8cd0ce37a` · Fix · play-scenarios — retire owned screenshots with expired reports
- `970cb8045` · Fix · play-scenarios — publish checkpoint images before tracking ownership
- `2438c762e` · Test · scenarios — mirror native settings in regression reports
- `7e143d67c` · Fix · player — include suite admission in the shared runtime deadline
- `fade04701` · Fix · recording — recover starts by their submitted job ID
- `c3643aae8` · Fix · reports — resolve suite screenshots inside their owning Player job
- `e81f01f3d` · Fix · play-scenarios — separate native batch and graphical run histories
- `cb30591ff` · Maintenance · player — make validated payload field iteration explicit for lint
- `b491d99da` · Fix · reports — render large suite exports one bounded child at a time
- `b642e912a` · Docs · player — align scenario and checkpoint limits with the runtime
- `3a5438850` · Test · player — preserve default visual checkpoint fixtures
- `089d5d0cf` · Test · player — include capture mode in regression profile run evidence
- `c545005c9` · Fix · recording — retain submitted identity after result delivery failures
- `b1e5638be` · Fix · play-scenarios — deduplicate archived legacy attempts
- `7bc1114b3` · Fix · recording — release mutation admission before waiting for completion
- `1646aa943` · Fix · player — reserve complete ledgers for repeated scenarios
- `069a7ecae` · Test · player — load the anchor scene in repeated ledger checks
- `e0fdb4619` · Fix · player — read optional ledger counts in editor reports
- `02eaa76bd` · Fix · play-scenarios — admit startup timeouts in saved reports
- `4b8175468` · Fix · play-scenarios — budget Editor run detail across reloads
- `1bae411ff` · Fix · play-scenarios — retain oversized suite children with verified identities
- `8ba021028` · Fix · play-scenarios — require matching capture modes for soak budgets
- `77d5aecbf` · Fix · play-scenarios — bind exported JUnit to the retained Player report
- `670c6f632` · Fix · play-scenarios — preserve retained child outcomes in JUnit
- `019e73e50` · Fix · play-scenarios — validate retained child identity in streamed HTML
- `afca30608` · Fix · play-scenarios — enforce typed Player evidence before publication
- `10183701b` · Docs · play-scenarios — specify capture mode requirements for saved runs
- `255df79c9` · Fix · play-scenarios — preserve admitted diagnostics when report export fails
- `3658c3b02` · Test · play-scenarios — expire the suite deadline on the intended child
- `67c110cf9` · Fix · reports — bind regression output to admitted run and soak evidence
- `c2ea736a6` · Fix · reports — admit frozen player definitions at their published byte limit
- `56ecaf377` · Test · reports — bind corpus suite rows to their admitted scenarios
- `11579c4a5` · Fix · scenarios — bind profile verdicts and history to admitted evidence
- `a57e75711` · Fix · reports — bind UI assignments and validate suite evidence before export
- `0468f44f3` · Fix · reports — bind visual checks to the exact report and image bytes
- `b6e8d90b9` · Fix · reports — retain bounded failure details for skipped scenarios
- `0dfcd51b7` · Fix · scenarios — recover report lists across interrupted retirement
- `cb108017e` · Fix · scenarios — retain published outcomes when report retirement must retry
- `36ea0d38c` · Fix · scenarios — verify suite attachments against committed and pending byte receipts
- `1ce48f83d` · Fix · scenarios — journal screenshot ownership before publication and retry orphan cleanup
- `30c8c24cb` · Fix · scenarios — keep retired suite checkpoints final across reload
- `abfd5a4ca` · Fix · scenarios — retry busy report reads without replaying child jobs
- `27f492856` · Fix · player — reject ambiguous native reports before accepting a verdict
- `da050a980` · Fix · replay — validate retained evidence during replay and session recovery
- `ed15931ad` · Fix · player — validate heartbeat and process evidence within artifact-specific limits
- `918b14394` · Fix · replay — reconcile iteration ledgers and recompute retained checkpoints
- `6dbc57058` · Fix · scenarios — read fractional budgets independently of editor culture
- `a4457a803` · Fix · scenarios — align soak and session readers with definition limits
- `9a06486cb` · Fix · scenarios — guard draft revisions and update only changed editor rows
- `af0216d01` · Fix · scenarios — isolate reset registrations and skip unrelated copies
- `e594e8ec5` · Fix · scenarios — retain selected object IDs in failure evidence
- `5333be1d6` · Fix · recording — match resize targets to the captured color space
- `90b5cea1b` · Fix · replay — retain accepted evidence when a later trial fails
- `b05ca9f03` · Fix · reports — reconcile final loader evidence with retained soak iterations
- `3eaba0d07` · Test · replay — distinguish rejected candidates from the last accepted reduction
- `8b8a76e2e` · Fix · player — recognize job-owned cancellation markers during session cleanup
- `e427a8b60` · Fix · player — align object budgets and reject unsaved build scene changes
- `83e1c8a8c` · Fix · reports — share scenario failure codes across execution and retained history
- `7b9a2c7fc` · Fix · scenarios — preserve saved choices and cancel actions after a conflict reload
- `5a8e9273e` · Docs · scenarios — align report and capture budgets with runtime limits
- `02ee5401d` · Fix · reports — keep malformed game diagnostics writable as strict UTF-8
- `861871174` · Fix · player — retry transient sharing conflicts during diagnostic publication
- `e4a5371f6` · Fix · player — bound startup and lost progress independently of scenario execution
- `2bed239df` · Test · scenarios — persist target diagnostics and reset owners across Play sessions
- `4f05975cb` · Fix · player — carry the absolute execution deadline through every launch
- `4702d2f03` · Fix · player — verify retained replay lifetimes and exact fixture outcomes
- `bab1feeff` · Fix · reports — count play scenario steps by the states the engine writes
- `296eb2adf` · Fix · play-scenarios — write soak baseline roots and pin reasons the Editor reader accepts
- `702c9ceed` · Fix · play-scenarios — reject ambiguous registry updates and clean failed publications
- `3b0dea384` · Fix · play-scenarios — refuse lossy 16-bit screenshot comparisons
- `580cbcb81` · Fix · play-scenarios — bound saved Player evidence and preserve elapsed time across clock changes
- `aefa2a98e` · Fix · play-scenarios — keep verified checkpoint retention independent of pixel comparison
- `7fbf21375` · Fix · play-scenarios — preserve recorded gestures and separate observation from capture deadlines
- `c92d997d6` · Docs · play-scenarios — describe replay, evidence and queued build deadlines
- `76461ce37` · Fix · play-scenarios — recheck suite and play deadlines after persistence
- `959e5f186` · Fix · reports — reconcile suite outcomes across CLI, saved reports and HTML
- `defc9efa4` · Fix · reports — propagate embedded Player diagnostics to suite consumers
- `082201d4b` · Fix · player — reject publication errors across live and retained verdicts
- `72b55b71c` · Fix · reports — reconcile suite repetition and release evidence before publication
- `aa6400b62` · Fix · reports — check standalone repetition evidence in HTML outcomes
- `60503081e` · Fix · player — reject success with failed steps across launch and retained evidence
- `a80065c21` · Fix · reports — require retained Player runs to fit their recorded process lifetime
- `8401d113b` · Fix · suites — preserve late native results while failing the client wait
- `303dfb7bf` · Fix · player — bind qualification to exact request bytes and process job
- `e6efd356a` · Fix · scenarios — recheck draft ownership at publication and teardown
- `9f80e2dfc` · Fix · player — reconcile main loop progress with the native process across launch and evidence replay
- `a54280ae4` · Test · player — build compact soak samples through the native receipt model
- `54a1e9692` · Test · scenarios — release only owned parameter and retry definitions
- `23f9392f2` · Test · scenarios — verify projection retention on refusal and versioned teardown
- `d5a04d8e1` · Fix · player — bind request, progress and interruption evidence to the launched process (REPORT-48, REPORT-83 to REPORT-85)
- `c570dbc2b` · Fix · soak — preserve the owned journal prefix after interrupted Player runs
- `37800fe0b` · Fix · player — verify launch requests and reconcile progress across all observations
- `406a8784b` · Test · scenarios — advance suite waits and HTTP admission on one clock

</details>

<details>
<summary>Command-line interface (104)</summary>

- `c35787ee8` · Fix · cli — verify the expected project in connection diagnostics
- `8dbdac2bb` · Fix · cli — identify the owner of a mismatched server
- `2057b92fa` · Fix · cli — negotiate source recovery details with compatible clients
- `4c64688a4` · Fix · cli — confirm readiness against server target selection
- `4424c7143` · Fix · cli — validate instance inventory before reporting discovery
- `bd648f939` · Fix · cli — preserve connection diagnostics for inventory requests
- `7bf3712f4` · Performance · cli — keep test selector validation out of tool registry imports
- `875ec5071` · Fix · cli — route composed tools to the requested editor
- `669303cec` · Fix · cli — report incomplete scene validation and support continuation
- `c15826d63` · Fix · cli — verify the selected project before describing tools
- `27fc63dd0` · Feature · cli — include bundled skills in the offline tool catalog
- `4c07f505c` · Feature · cli — list the connected server's advertised tools
- `84dae316b` · Fix · cli — restart advertised inventory reads when the catalog changes
- `81687e58c` · Fix · cli — disclose consistency for unmonitored tool pages
- `1fb107ea3` · Feature · cli — enforce project guards for composed verification calls
- `d23723f47` · Feature · cli — preview and apply batches with signed target receipts
- `5e603c313` · Fix · cli — signal unknown tool families with a failing exit code
- `14f46c894` · Fix · cli — verify project scope for custom tool inventory
- `cb96d6bfd` · Feature · cli — link discovered resources to supported reads
- `c957f9efd` · Performance · cli — list offline tool families in one invocation
- `78244f03b` · Fix · cli — bind pending package queries to their accepting editor
- `29db7606a` · Fix · cli — render every advertised tool in table output
- `3a1576618` · Fix · cli — pass exact animation clip IDs through dedicated commands
- `c6965d937` · Fix · cli — accept the full Player checkpoint range
- `10c8d0cbd` · Fix · cli — render search route identifiers in table columns
- `d33b3d814` · Fix · cli — publish conditional schemas in offline discovery
- `5f3b2054f` · Fix · cli — select loaded scenes by exact asset path
- `73b332ca2` · Fix · cli — stabilize named tool advertisement scans
- `d007b1a49` · Fix · cli — show complete prefab override review values
- `d4208a5b8` · Fix · cli — preserve resource read scope in search tables
- `25887f121` · Fix · cli — withhold unverified named tool advertisements
- `a0afb27b1` · Fix · cli — deduplicate catalog required parameters
- `45b7f4424` · Test · cli — assert the offline catalog result count explicitly
- `de61ae61e` · Fix · cli — keep search handles and continuation tokens copyable
- `4cc9c8f66` · Fix · cli — preserve discovery constraints and actionable result identities
- `8731ae5a2` · Docs · cli — regenerate build settings subtarget reference
- `274e4e17b` · Fix · cli — preserve transport diagnostics outside native test starts
- `8a7b3a348` · Fix · cli — preserve sprite identifiers and test result continuations
- `b7d8c0395` · Docs · cli — regenerate the sprite paging reference
- `83369a0c3` · Fix · cli — preserve terminal page identities and publish the UI patch bound
- `7ae346aa2` · Fix · cli — guard explicit ProBuilder arguments across property aliases
- `3ec2aa17b` · Fix · cli — protect VFX options and reject ambiguous shape property bags
- `378f13ae8` · Fix · cli — let material shaders determine default color properties
- `1de7850cf` · Performance · cli — defer network imports and tolerate legacy output encodings
- `dc3f0367b` · Fix · cli — keep redirected JSON round-trippable on legacy code pages
- `2fcf4e906` · Fix · cli — forward camera owners, capsule sizes and skybox properties
- `75443b65d` · Fix · cli — preserve relative and comma-bearing skybox texture paths
- `eacce532b` · Feature · cli — expose capsule cast endpoints and 2D shape angles
- `c88c988c3` · Fix · cli — decode Blender source files consistently with inline execution
- `d881df374` · Fix · cli — retain uncertain test starts and render empty page metadata
- `0c63503d9` · Fix · cli — preserve job recovery on unreadable start acknowledgements
- `c6e4adcd1` · Fix · cli — keep the working directory off the import path of module launches
- `8e942cb0a` · Fix · cli — refuse blank option values instead of treating them as omitted
- `018d8e412` · Fix · cli — send property text that is not JSON unchanged and add text-valued options
- `14ea63954` · Fix · cli — keep source line endings when reading files and printing shader pages
- `6e4f52c4d` · Fix · cli — keep waiting when a status read does not reach the Editor
- `ebcfdff70` · Fix · cli — verify suite ownership and preserve dispatch state across wait failures
- `f39bf666b` · Fix · cli — distinguish empty shader pages and reject competing source inputs
- `057284f7d` · Fix · cli — verify interrupted suite starts and bound transport diagnostics
- `7e8d0a092` · Fix · cli — validate typed arguments and report unapplied edits accurately
- `47db77306` · Fix · cli — require a readiness wait for explicit play timeouts
- `8de45c5f3` · Refactor · cli — separate unknown suite outcomes from transport refusals
- `8d72d37a5` · Test · cli — separate duplicate profiler areas from successful edits
- `e41f83e5d` · Fix · cli — honor explicit operation budgets during composed and source calls
- `b39618cfd` · Fix · cli — keep fractional suite and cancellation deadlines
- `7558f8ff2` · Fix · cli — propagate long source and test budgets through both REST routes
- `f7db2ec37` · Fix · cli — retain observed compile identity across request and queue timeouts
- `0e7ac7977` · Fix · cli — validate receipt identity and preserve recovery after uncertain delivery
- `bc0ef19a4` · Fix · cli — reject implicit handler failures inside protected success replies
- `7a69937e7` · Fix · cli — distinguish pre-dispatch failures from lost acknowledgements
- `236e578ea` · Fix · cli — validate receipt ownership and bind compilation evidence to the original target
- `0f6ac426a` · Fix · cli — validate dispatch and remaining time after request encoding
- `650eca26e` · Test · cli — exercise final HTTP requests through the transport boundary
- `0e82b97b6` · Fix · cli — align derived native timeouts with the encoded request budget
- `b8ceada14` · Fix · cli — cap derived command timeouts at the final HTTP handoff
- `1cccc3b51` · Fix · cli — validate both prepared receipt handles before displaying them
- `8e77b687f` · Fix · cli — refuse a compile lookup from a conflicting Editor
- `9fe6d5b98` · Fix · cli — validate bare and nested compile acknowledgement copies
- `fa7919242` · Fix · cli — derive the refresh verdict from the final displayed job
- `37d9f4869` · Fix · cli — keep the accepting project on uncertain test starts
- `15fdb2d16` · Fix · cli — forward the final admission limit independently of native defaults
- `4bd72aed1` · Fix · cli — retain the accepting Editor through uncertain HTTP errors
- `f48726d5f` · Fix · cli — keep compile verdicts and follow-up calls visible in tables
- `64186a5db` · Fix · cli — bind displayed compile recovery to the acknowledged editor
- `53a0fb7c1` · Fix · cli — pin dependent script edits and source imports and report saved changes
- `226678c30` · Fix · cli — keep possible job reads when a batch response is lost
- `2f4bd3625` · Test · cli — exercise selection inside the shared test admission deadline
- `a39a133cb` · Fix · cli — distinguish missing batch results from usable partial receipts
- `275d4c3db` · Fix · cli — retain the selected Editor through waits, export and cancellation
- `9d4f68cc8` · Fix · cli — confirm saved text edits only for the submitted count
- `ec0d38f1d` · Fix · cli — pin legacy project hashes before waiting for jobs
- `23d7197bb` · Docs · cli — explain pinned follow-ups and the evidence needed for a successful run
- `18b40d240` · Fix · cli — bind copied job commands to the accepting project
- `9a6319c07` · Fix · cli — reuse the admitted test owner without a second inventory read
- `9e672a1c3` · Fix · cli — keep legacy job selectors exact through source and default selection
- `48b4c226f` · Test · cli — replay owned generation follow-ups at the HTTP boundary
- `2203371e7` · Fix · cli — preserve legacy composite owners through test import
- `7bd7a0cda` · Fix · cli — charge request preparation against remaining job waits
- `215ca3274` · Fix · cli — keep refresh observations inside the remaining wait
- `8249b8c7f` · Fix · cli — canonicalize composite job targets before dependent commands
- `06e6c35b8` · Fix · cli — charge refresh preparation to the original wait deadline
- `bc53a5ad9` · Fix · cli — bound discovery handoffs and preserve poll timeout recovery
- `06bdfc5b5` · Fix · cli — preserve absolute wait deadlines and late poll outcomes (OPS-196, OPS-198)
- `8e430efad` · Test · cli — expire the diagnostic deadline during optional inventory

</details>

<details>
<summary>Builds, distribution, dependency updates and qualification (140)</summary>

- `8b885bda3` · Test · build — keep temporary .NET tool directories off the user PATH
- `1ad7653bd` · Automation · distribution — qualify both stable and beta server archives
- `9a0da7ab4` · Fix · ci — verify the Windows import in published tag qualification
- `c5ba697e4` · Maintenance · server — pin the validated beta server archive
- `a9efd22b2` · Fix · ci — recognize carried Windows jobs across qualification reruns
- `084c7e9c8` · Maintenance · server — include compact declaration paging in the beta pin
- `a786d3df7` · Fix · ci — keep qualification checkouts and permissions scoped
- `d014da5b5` · Maintenance · server — pin passive graph status for beta previews
- `7e7ac420e` · Fix · ci — preserve queued Windows Unity license jobs
- `a0ac7cc2c` · Automation · qualification — require the compile matrix at the receiving SHA
- `4df188e7b` · Fix · ci — exercise the installed unity-mcp console launcher
- `f7e3d4cca` · Test · ci — scope the actionlint runner label contract
- `248e46f80` · Fix · release — verify each qualified compile before accepting stable tags
- `14b8e07b0` · Maintenance · server — pin reviewed routing and graph changes for beta
- `f442d8412` · Maintenance · server — pin the stdio startup deadline fix for beta
- `62deaded4` · Fix · build — preserve settled batch reports across editor reloads
- `e4a969bd2` · Fix · build — reserve checkpoint capacity for terminal transitions
- `252f90781` · Automation · release — retain pending qualifications for each beta commit
- `2437e79f6` · Automation · release — verify and install the exact published archives
- `02d9f4769` · Feature · distribution — support and benchmark immutable server-only archives
- `a4f651295` · Maintenance · server — pin the reviewed project improvements for beta
- `393d601f3` · Test · build — preserve marker timestamps in the recovery fixture
- `964da230d` · Automation · workflows — recognize the qualification queue in pinned actionlint
- `55881c00b` · Maintenance · server — pin SQLite graph and verification improvements for beta
- `de0406fc4` · Feature · release — verify staged stable archives before publication
- `3c462879f` · Fix · distribution — verify server archive identity by release
- `9026a4d30` · Automation · deployment — validate standalone compose and Caddy configurations
- `1872808ae` · Fix · distribution — support historical archive identity diagnostics
- `6a8406ae9` · Fix · release — preserve archive verification for pre-staging publications
- `160ff3047` · Test · distribution — isolate the stable tag lookup from worker git settings
- `336cdf918` · Maintenance · server — pin the reviewed editor and server improvements for beta
- `c8153fd46` · Maintenance · server — pin the player soak deadline fix for beta
- `9cdc36a05` · Fix · ci — fetch push ancestry when qualification owns compilation
- `818a88f87` · Fix · ci — select distribution canaries for SQLite probe changes
- `3190af981` · Maintenance · server — pin the reviewed project improvements for beta
- `45bd16cbb` · Feature · release — recheck published stable assets from trusted beta
- `e499c8b31` · Fix · release — verify historical provenance and retained publication attempts
- `cd74800cc` · Maintenance · server — pin the verified project improvements for beta
- `798027019` · Fix · build — preserve native recovery requirements in completion receipts
- `3d5773d8a` · Fix · release — validate wheel format versions before publication
- `f7d6b052d` · Maintenance · server — pin the reviewed project improvements for beta
- `837222321` · Fix · ci — fail licensed PR bridges on Play Mode regressions
- `b8546776d` · Fix · ci — select Windows Player PRs for runner dependencies
- `15e271ba5` · Fix · release — verify declared wheel extras against pinned source
- `18e41dfe2` · Fix · ci — require exact-commit native Editor release evidence
- `bc7942515` · Maintenance · server — pin the reviewed project improvements for beta
- `70090c17b` · Fix · ci — select bridge coverage for Unity test project changes
- `2de65c0e8` · Fix · ci — preserve Git path bytes in optional module selection
- `298cb7b33` · Test · ci — exercise matrix selection against real Git paths
- `145bd940b` · Maintenance · server — pin the reviewed editing and recovery fixes for beta
- `5949592ec` · Fix · build — reject malformed scene lists before replacing build settings
- `fa98b856a` · Fix · release — bind UPM qualification to publication time
- `649da9dab` · Fix · build — honor or reject explicit build selectors before admission
- `b943f413a` · Fix · ci — require delegated predecessor qualification
- `7a93926fb` · Fix · build — bind queued jobs to identities allocated before dispatch
- `b194c1938` · Fix · build — reject incompatible server selectors during plan capture
- `e4202be8d` · Fix · build — reject expired start IDs after receipt eviction
- `bf3860f80` · Maintenance · server — pin the reviewed editing and verification fixes for beta
- `5ed41055b` · Test · build — isolate define edits from queue continuation tests
- `a58a22832` · Maintenance · server — pin the completed regression reporting fix for beta
- `cba700a5d` · Fix · build — preserve named target settings and registry path identity
- `93df349ad` · Fix · ci — reconcile installer evidence and select publication-time gates
- `0f785fdec` · Fix · ci — bind dependency cutoffs to their qualification attempt
- `df294835f` · Maintenance · server — pin the reviewed improvement fixes for beta
- `1448bf05b` · Maintenance · server — pin public contract corrections for beta
- `a883318c9` · Fix · ci — reconcile settling installer and qualification inventories
- `870e9b576` · Fix · build — bind guarded plans to the active target subtarget
- `2d9323592` · Maintenance · server — pin reviewed beta fixes for public clients
- `7db95e4e9` · Maintenance · server — pin the verified test admission changes
- `e424a35a8` · Test · ci — publish process identifiers before signaling readiness
- `d57b4ba39` · Build · deps — refresh reviewed SDK, diagnostic host and website dependencies
- `4757028b2` · Formatting · server — align conditional launcher calls with the pinned CSharpier
- `39d8f7320` · Feature · server — bind Addressables snapshot calls to their project and owner
- `3e7e6a975` · Fix · server — bind refresh recovery to the issuing Editor and compile job
- `2b24a5e9a` · Test · server — isolate source preflight transcripts from runner delays
- `da934d632` · Test · server — isolate SDK cancellation checks from process startup delays
- `2d30fa97d` · Fix · hooks — track every generated reference and contract input
- `278ff1f0d` · Fix · hooks — use the native Unity checker on Windows
- `bc0dcb2b2` · Fix · server — classify all sprite reference reads
- `ea7856b8f` · Fix · server — retain uncertain custom jobs across interrupted status reads
- `ee90468b9` · Performance · server — adapt large HTTP command payloads off the event loop
- `27e5e8d22` · Fix · deployment — retire verified backups after a successful replacement
- `7505c52c3` · Fix · hooks — set a process policy for the Windows pre-push checker
- `39efa883c` · Fix · hooks — scope reference preflight to contract and example inputs
- `bbca60dbd` · Fix · build — yield between cleanup slices and recheck output identities before deletion
- `057bd59ea` · Maintenance · server — distinguish the local development build from the pinned 2.7.0 archive
- `f9740aef3` · Maintenance · server — pin the integrated beta fixes for public clients
- `5016023aa` · Performance · build — stream cleanup previews and recheck deletion paths
- `722243cd6` · Maintenance · server — pin the verified graph admission changes for beta
- `c8073d91f` · Maintenance · release — pin the server archive with graph recovery fixes
- `9c2b705f5` · Maintenance · release — pin the server archive with scoped search validation
- `cce88ab78` · Fix · release — recover only source pin changes published by this transaction
- `e74ae2047` · Fix · packages — verify registry provenance before reusing staged dependencies
- `139715edd` · Maintenance · release — pin the verified graph, selector and Player server changes
- `4bdec9476` · Maintenance · release — pin the verified graph policy and runtime fixes
- `7bd63cc16` · Build · website — update webpack and the development server
- `cf20d5e61` · Build · ci — align workflow and container installs on uv 0.14.0
- `a26566898` · Build · deps — update FastMCP and MCP with bounded response validation
- `4437e220c` · Docs · deps — record the December SDK and packaging review
- `7f3d80654` · Docs · release — keep stable install links on the verified publication
- `0ab11eb82` · Maintenance · release — prepare the 2.8.0 server
- `481a3092b` · Maintenance · release — pin Unity MCP 2.8.0 to the verified server
- `6a583acfb` · Docs · release — preserve Git payload bytes when staging archives on Windows
- `bc1d01423` · Fix · ci — distinguish unassigned Apple Silicon job outcomes
- `d5d56d190` · Fix · ci — stage all required consent and registration helpers for native fixtures
- `4f352c678` · Fix · ci — validate native selectors and tracked inventory owners
- `0d66cb091` · Fix · build — give each queued child its own start window
- `7c2d868ac` · Fix · ci — retain failure evidence and isolate malformed report archives
- `20cc53ece` · Fix · ci — fetch missing source and API references without truncating clone history
- `6b50ea2bc` · Fix · ci — retire owned descendants and bound process output collection
- `7dbf73e2e` · Fix · ci — cover shared inputs in onboarding and native workflow triggers
- `0bacd6150` · Fix · ci — select both reference workflows when schema and CLI inputs change
- `475be1bd5` · Docs · dependencies — plan release review and project-specific upgrade checks
- `e8594fbf5` · Test · ci — bind fixture properties to each project input check
- `9eea72ea9` · Docs · dependencies — qualify automatic refresh through the installed server pin
- `ae5154a05` · Fix · android — bound launch and result observation by a single deadline
- `676c15cfb` · Fix · build — recheck the start deadline after recording native admission
- `55304ca55` · Build · deps — refresh FastMCP and MCP and verify the Slim runtime independently
- `7070a9953` · Automation · deps — refresh verified action pins, build runtimes and server image
- `b2ae0b335` · Build · deps — enforce complete HTTP decoding and ordered SSE startup
- `2107b2d85` · Build · deps — compare the current C# MCP SDK and verify installed analyzer providers
- `b6d58ec6b` · Build · deps — preserve fuzzy matches at the start of scripts and refresh Python runtime locks
- `8063bb3da` · Build · deps — update Pylint to 4.2.1 for control flow and inference fixes
- `8aecbeab6` · Test · sdk — compare direct and batched dispatch across installed protocol versions
- `1f44db05e` · Fix · ci — preserve partial Unity seat assignments through fallback retries
- `f8013c9ea` · Fix · ci — run documentation assertions for their PR and beta inputs
- `b3f2ce8f5` · Fix · ci — check authored launch contracts before publishing Pages
- `7bdf4e79f` · Fix · ci — check installation and the stdio executable before publishing guides
- `59b018a96` · Fix · ci — verify the stable selection and CLI entry point before publishing Pages
- `c6c9413b5` · Test · ci — keep the mismatched publication fixture independent of beta pins
- `daf27a3f4` · Fix · ci — gate Pages publication on regenerated example semantics
- `8b32db2a6` · Test · ci — restore build, consent and scalar fixture dependencies (CI-85)
- `a581d622b` · Test · ci — exercise prefab path matching and rollback in managed smoke (CI-86)
- `dbe616f28` · Fix · ci — gate docs builds on shared CLI inputs and authored examples (CI-49, CI-83)
- `4f4dd14d7` · Maintenance · distribution — select the tested server revision 6de0411ab
- `191e5ec06` · Test · docs — validate each resource reference independently on mixed lines
- `ade8b5bba` · Test · sdk — acknowledge and check every batch member in installed probes
- `f9042fe28` · Automation · python — budget setup and uploads alongside the complete test suites
- `3b41fe8b3` · Maintenance · release — prepare the 2.9.0 server
- `807844207` · Maintenance · release — pin Unity MCP 2.9.0 to the verified server

</details>

<details>
<summary>Diagnostics, documentation and maintenance (145)</summary>

- `402e02b5e` · Docs · reference — regenerate scene, graph, and resource contracts
- `f1cd086d7` · Test · bench — measure sealed resource reads across editor reconnects
- `c7cb4f6fe` · Docs · reference — refresh the public tool and CLI contracts
- `f8da352c4` · Fix · docs — track the published stable install independently
- `802727d20` · Docs · reference — refresh material and gameobject edit contracts
- `bed205f8e` · Fix · dev — recognize local Git paths when switching package sources
- `ee94486b5` · Docs — regenerate tool and CLI contracts for project improvements
- `f73a8640d` · Docs — refresh the managed discovery contract
- `49ea1f1b7` · Fix · dev — derive the package identity from the selected source
- `b34fecab3` · Fix · dev — verify package identity at the published remote revision
- `263f57fde` · Docs · reference — refresh editor selectors and discovery contracts
- `f665cffc3` · Fix · migrations — refresh owned stdio entries per package and destination
- `2d7ce9073` · Docs · reference — refresh the reviewed tool and CLI contracts
- `0fe7addae` · Fix · migrations — verify the owned Claude source before marking completion
- `a181a585d` · Docs · reference — publish editing, discovery and test admission contracts
- `24c0007ff` · Docs · reference — link test discovery from rerun guidance
- `047ed47c2` · Docs · reference — publish updated editing and recovery contracts
- `c7fb526de` · Docs · review — record confirmed improvement families and closure criteria
- `0526383ee` · Docs · review — record verified fixes and remaining native coverage
- `9dc84d6af` · Docs · review — record integrated contract regressions and dispositions
- `32b8eb581` · Docs · review — record native selector closure and the force input follow-up
- `3679edd25` · Docs · review — record verified improvement families and uncovered callers
- `be8e96360` · Fix · docs — preserve type and name filters in project asset lookup
- `6bc2d054e` · Docs · review — record fixes, regression evidence and remaining coverage
- `d940640a4` · Docs · review — record full beta validation and CI follow-ups
- `d6c64deed` · Docs · review — record the December 7 review and same-type closure rules (#358)
- `549fdbba3` · Fix — resolve the December 7 review findings by problem type (#359)
  - Fix · scripts — refuse traversal before normalizing script locators
  - Fix · scripts — refuse reversed ranges and keep same-position edits in request order
  - Fix · scripts — count search, read and brace lines with the edit line rule
  - Fix · scripts — refuse UTF-16 rewrites and guard shader updates with the read digest
  - Fix · selection — route VFX, ProBuilder, animation, component, physics and UI targets through unique resolution
  - Fix · scripts — keep structural inserts, overlap checks, warnings and diffs on the edit line and order rules
  - Fix · selection — resolve simulation and reference targets before writing and widen the resolver inventory
  - Fix · localization — refuse string and fallback corrections while the file holds other unsaved edits
  - Test · localization — cover fallback corrections refused while the file holds other unsaved edits
  - Fix · ui — restore shared panel targets after immediate renders and keep attach settings on re-attach
  - Fix · inputs — rename through `new_name` with the name alias and refuse inputs the editor would ignore
  - Fix · inputs — extend ignored-input refusals from the review and check rename conflicts before planning
  - Fix · setup — double every powershell single-quote character in generated editor commands
  - Fix · client — align published profiler and ui bounds and report http auto-select failures as http outcomes
  - Fix · console — return the newest matches for counted reads and describe paged totals as lower bounds
  - Fix · cli — display every row of a page that prints a continuation cursor
  - Fix · client — format only the newest console matches and render nested, offset and long-path continuations in full
  - Fix · setup — read bom manifests, replace them atomically and keep local compose on loopback with a shared token
  - Fix · setup — rewrite only the owned codex entry, skip unchanged writes and report a changed startup profile
  - Fix · setup — normalize inline codex entries, follow line endings, keep manifest permissions and compare profiles for claude and opencode
  - Formatting — apply ruff formatting and avoid null coalescing on unity objects in particle create
  - Maintenance · deps — refresh the python lock and raise regex, uvicorn, httpx and pylint floors
  - Maintenance · deps — adopt fastmcp 4.2.7 and forward the http body ceiling through the app override
  - Docs · review — record december 7 fixes, verification limits, package refresh and follow-ups
  - Formatting — apply csharpier formatting to changed c# files
  - Docs · review — record the csharpier and gzip verification after installing the .net sdk
  - Fix · vfx — choose vfx templates by exact name and ordinal path instead of database order
  - Fix · inputs — refuse texture, capture, asset search and force inputs the editor would ignore
  - Fix · inputs — refuse ignored inputs in the editor handlers so batch and raw calls match the server adapters
  - Test · telemetry — register the `manage_script` action contract in the milestone test
  - Fix · scripts — keep preview undo names, add a cli shader digest and let line anchors meet lone cr endings
  - Fix · setup — warn on an unreadable token, keep manifest boms, flatten dotted codex entries and name shared profile owners
  - Fix · ui — release the render target after every ui capture so later calls cannot read old pixels
  - Fix · menu — block file/exit alongside file/quit
  - Fix · review — meet crlf line ends, keep regex comments, refuse long preview undo names and drop transient ui folders. The same anchors apply to the C# using-header check. Preview checks the 80-character Undo name limit before issuing a token. Local token reads warn about I/O failures, shared Claude registrations identify their owning project and the source helper preserves the manifest byte order mark. Render cleanup removes the empty Assets/UI directory only if this capture created it.
  - Docs · review — record the follow-up fixes, their verification and the remaining items
  - Fix · scripts — count `replace_range` lines by cr, lf and crlf, and block more quit routes in `execute_code`
  - Refactor · ui — delete the idle render-target cache now that every capture releases its target
  - Fix · menu — block shortcut-suffixed quit paths and project-switch menu items
  - Fix · review — block project switching in `execute_code` and recent-project submenus
  - Docs · review — record client-12 and menu-02 as fixed with their verification limits
  - Refactor · cleanup — delete dead local edit, model staging and terminal wrapper code
  - Fix · ui-snapshot — report ambiguous, missing and non-scene targets without echoing native text
  - Fix · cli — reach bind-all servers through loopback and narrow the default token directory
  - Performance · graph — skip decoding saved rules on idle checks and disabled drafts on registration
  - Fix · play-scenario — show passed-step details omitted by the report budget
  - Test · vfx — cover `particle_create` `by_name` on an inactive namesake
  - Fix · review — classify remaining snapshot target failures, show omitted step details in the Editor and drop leftover dead code. Prefab Stage and preview-scene refusals have specific codes. Cleanup removes unused class, extraction and Unix process wrappers. Tokenizer tests keep their string helper locally, CLI connections map bind-all addresses to loopback and the copy check follows the active LocalModelPreparation path.
  - Docs · improvements — record optional proposal outcomes and correct SCRIPT-10
  - Fix · operations — release worker ownership before an awaiter can see a finished future
  - Fix · operations — release the stdio connection gate early and close every pin
  - Docs · improvements — record the stdio lease release race and its fix
  - Test · http — keep short command budgets off setup and detect fresh clocks by read count
  - Docs · improvements — record the short-budget test setup failures
  - Fix · batch — apply `capture_ui_snapshot` checks to batched captures
  - Performance · graph — read only enabled rule bodies when analysis runs
  - Fix · batch — refuse reads whose replies the server validates and align snapshot checks
  - Docs · improvements — record FOLLOW-04 and FOLLOW-05 fixes
  - Fix · batch — refuse direct-only reads after authorization
- `931d82412` · Docs · review — record the December 11 audit and closure criteria
- `59e5f0099` · Docs · review — record verified fixes and remaining coverage
- `6601fa39d` · Docs · review — record the December 14 audit and same-cause coverage
- `caed99015` · Test · contracts — exercise bound job, script and capture responses through the SDK
- `cb64882e4` · Docs · review — record December 14 fixes and remaining verification
- `991073a8f` · Docs · review — record beta CI fixes and measure large catalog and shader costs
- `c13c0d20d` · Test · telemetry — preserve decorator identity across integration tests
- `74179b9e5` · Docs · review — record beta verification and catalog traversal measurements
- `7339e4383` · Docs · review — record snapshot limits, benchmarks and regression evidence
- `39be7e994` · Docs · review — record snapshot gains and Editor refresh races
- `d5d1467ad` · Docs · review — record Editor lifecycle fixes and recovery checks
- `6c9e0e328` · Docs · review — record source preflight timing and native CI limits
- `a8b557642` · Docs · review — record repository-wide failure cases and coverage boundaries
- `839dd0be3` · Docs · review — record beta fixes and local verification boundaries
- `44d23992d` · Docs · review — record memory, database and command lifecycle findings
- `469de9dde` · Fix · profiler — dispose counter samples on cancellation and editor shutdown
- `edc9824a4` · Docs · review — record measured performance and remaining verification gaps
- `74fca1d41` · Docs · review — record native lifetime, database and recovery findings
- `77cebea96` · Docs · review — record follow-up fixes, verification and measured tradeoffs
- `6c0c231e5` · Docs · review — record beta CI failures and local regression evidence
- `96d9beb35` · Docs · review — record beta lifetime, persistence and scaling findings
- `87461acb4` · Docs · review — record local fixes, scaling measurements and remaining checks
- `6f7202d81` · Docs · review — record ownership, recovery and graph scaling findings on beta
- `4f5e754a1` · Docs · review — record recovery checks and graph scaling results on beta
- `271f0513f` · Docs · review — record recovery and scaling findings on beta
- `75bfd4b7e` · Docs · review — record recovery fixes, scaling measurements and verification limits
- `2e609c4de` · Performance · docs — parse Unity reference pages outside the server event loop
- `dee37cae8` · Fix · benchmarks — report the limits of warm latency comparisons
- `12b741c0f` · Fix · profiler — reject occupied snapshot and session destinations
- `fb05dee88` · Docs · improvements — record local remediation and measured coverage on beta
- `b9ea1e3b6` · Docs · review — record data safety, admission and scaling findings on beta
- `505978540` · Fix · profiler — guard the effective binary capture path
- `c42eaafad` · Docs · reference — refresh tool parameters and physics CLI options
- `f81968f3c` · Docs · changelog — note project tool defaults and interrupted cleanup behavior
- `a9aabdae4` · Docs · improvements — record the December 16 re-review fixes and remaining verification
- `d61051f4f` · Docs · changelog — cover all beta changes since 2.7.0 by workflow
- `74edf20f7` · Test · changelog — verify beta history and nested review entries
- `30fa36cb8` · Test · server — resolve child fixtures independently of the pytest launch directory
- `947699b70` · Test · tools — make isolated harness imports independent of collection order
- `c6dd82827` · Docs · improvements — record beta scaling results and hosted failure follow-up
- `c8671549b` · Docs · improvements — record large text import performance and digest coverage
- `c40a343f2` · Docs · changelog — cover beta performance, compatibility and verification changes
- `c1ae47760` · Docs · improvements — include the December 16 interim re-review on beta
- `14cbbfa42` · Docs · improvements — record restart recovery, search reuse and archive retirement checks
- `bc987c0cb` · Docs · changelog — cover graph recovery, search and model import changes on beta
- `570f50c8c` · Performance · console — reuse entry arguments and severity filters during native reads
- `d32cc30d8` · Docs · improvements — record native lifetime checks and large-project measurements
- `757617ab3` · Docs · changelog — cover editor fixes, import cleanup and performance on beta
- `c5dc0c139` · Performance · tools — verify workload fingerprints once per capture boundary
- `40e87d119` · Fix · tools — preserve owned Editor cleanup when evidence publication fails
- `b694584b0` · Fix · docs — rebase generated tool links when example groups move
- `9c86e5ffa` · Fix · tools — make conditional fingerprint inputs explicit for native captures
- `75216159f` · Fix · reports — distinguish Editor background traffic and verify unique test identities
- `3168929d2` · Fix · trials — avoid resubmitting uncertain turns and require a completed answer
- `65783bfe5` · Fix · benchmarks — bind reusable graph verification to the fixture and runtime
- `685c11545` · Fix · trials — require explicit approval of the reviewed answer
- `78ab65868` · Fix · tools — isolate server and tool test imports in the Windows regression runner
- `171633fde` · Docs · improvements — record the resumed code and developer tooling review
- `d6d3cbb9a` · Docs · changelog — cover graph, Editor and developer tooling fixes on beta
- `57f36909f` · Fix · probes — require observed proxy exits before crediting a reconnect
- `0166bfa75` · Fix · probes — bound control disconnect through data read cancellation
- `b18d2fc3c` · Fix · harness — preserve resident receipts and reap delayed warmup launches
- `c86a98b44` · Fix · reports — bind delivered trials to the initial actor tool listing
- `8f3cdeb27` · Docs · improvements — record SQLite costs and remaining lifecycle coverage
- `5e8be550e` · Docs · changelog — cover SQLite, asset ownership and developer tooling on beta
- `98c56a054` · Docs · improvements — record the beta archive and material CI repairs
- `de144bee8` · Docs · changelog — include the beta CI contract fixes
- `b58cb3486` · Docs · improvements — record CI timing and SDK release checks
- `78b366e22` · Docs · changelog — cover the 2.8.0 package and CI updates
- `2db3f1200` · Docs · improvements — trace SDK schema and analyzer CI failures
- `660049c14` · Docs · changelog — include SDK contract and diagnostics build fixes
- `2dd7d3199` · Docs · improvements — record post-release tool behavior and validation
- `438e5b602` · Docs · improvements — record transport, execution and test recovery evidence
- `5006a69b7` · Docs · changelog — cover post-release editor and transport improvements
- `434453513` · Docs · improvements — record background execution and delivery review evidence
- `09620b121` · Docs · changelog — cover background testing and response delivery updates
- `f0d327bbb` · Test · server — isolate SDK registrations and stabilize shared polling checks
- `41fb712a5` · Test · allocations — restore the compilation state cache boundary
- `01cc9341f` · Docs · improvements — record editor delivery fixes and beta CI evidence
- `d9d7b29f5` · Docs · changelog — cover editor focus, batch recovery and CI updates
- `7392c5396` · Docs · improvements — record editor delivery and test recovery evidence
- `34c19e451` · Docs · changelog — cover editor delivery and test result reliability
- `e3cd3a1bb` · Docs · improvements — record bulk test timings and recovery checks
- `9f87e2fdb` · Docs · changelog — cover bulk test startup and recoverable tool results
- `fb56c307a` · Docs · improvements — record live MCP timings and beta CI reproductions
- `0d8ce9836` · Docs · changelog — cover live test selection and CI regressions
- `d9c4e691e` · Docs · improvements — record repository-wide review findings and same-type criteria
- `bb119ef76` · Docs · improvements — record the beta follow-up and same-cause verification rules
- `c3bcafcfb` · Fix · experiments — reproduce pinned archive bytes across Git settings
- `5910af4d1` · Fix · reflection — preserve inherited members and by-reference signatures
- `4eed7b4a2` · Fix · diagnostics — preserve supported job identities and avoid redacting ordinary text
- `9f664fdcc` · Fix · docs — align tool limits and setup guidance with their runtime contracts
- `2e4503f68` · Fix · diagnostics — emit explicit nulls for invalid selected operations
- `6594ab1c0` · Test · regex — resolve probe modules from the server root
- `ccb697ed4` · Docs · improvements — record integrated fixes, timeout coverage and Editor validation
- `0c25be57f` · Build · docs — refresh website dependencies and guard search serialization
- `f42f78351` · Docs · improvements — record dependency qualification and hosted CI fixes
- `79307e401` · Docs · improvements — review test admission, recovery evidence and discovery cost
- `4ea3d4f87` · Docs · review — record reliability fixes and integrated regression evidence
- `ec38c352d` · Docs · review — record concurrent recovery and response integrity findings
- `9f26d5547` · Docs · review — record the sixteen fixes and integrated regression evidence
- `12b25d6ee` · Docs · review — record final dispatch and consumer decision gaps
- `f14fd1fbd` · Docs — describe job recovery, admission and report evidence contracts
- `e82a41a3c` · Docs · review — reconcile the fifteen fixes with integrated regression evidence
- `9af74982d` · Docs · review — record owner changes and conflicting results across nineteen defects
- `edf3e8bc9` · Fix · site — use the stable release for the homepage install command
- `1988d49f8` · Docs — explain project binding, uncertain reads and player evidence requirements
- `375aaa390` · Docs · review — reconcile nineteen fixes with integration and replay evidence
- `46e114005` · Docs · review — trace twenty-two defects through project selection, replay and recovery
- `3cbb6bb6a` · Docs · review — record twenty-two repairs and integration evidence
- `49063780d` · Docs · review — trace retry, deadline and evidence failures across consumers
- `8821b4881` · Docs · review — reconcile native regressions, repair commits and remaining evidence
- `73689ec15` · Docs · review — record 22 findings and extend same-cause verification guidance
- `4fa165554` · Docs · review — map the 22 fixes to regressions and remaining checks
- `a60d3d726` · Docs · review — record 20 beta findings and extend same-cause checks
- `04c0fbe01` · Automation · docs — include transitive schema and release inputs in publication checks
- `05cbd7bb3` · Docs · review — link the 20 beta repairs to commits and verification results
- `2e7c2fc59` · Docs · improvements — record the heartbeat race and additional CI callers

</details>

## [2.7.0 — Find the right Unity action and verify saved edits](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.7.0)

An assistant can now look up exactly which actions the connected Editor offers, check the inputs for the action it chose, and read back the result. This helps with small requests where a detail matters, such as changing a tooltip while keeping its visible label intact.

### Choose an action from the connected Editor

An assistant can use your original wording to find a tool family, compare its public actions, and inspect the arguments accepted by each one. If it already knows the tool name, `manage_tools` can describe the available choices directly. The same connection can open the guides and resources offered by that Editor. [Tool discovery and preparation](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.7.0/docs/task-tool-discovery.md)

### Apply the preview and check what was saved

Supported UI and prefab previews return the exact call for applying the reviewed change to the selected target. After a UI edit, the assistant can read the saved source and check the requested text, including punctuation. A scene edit can also be checked in the open Editor when the request calls for leaving the scene unsaved. [Reading an edit result](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.7.0/docs/tool-workflow-verification.md)

During development, agents received 13 original requests across 11 languages with no task-specific hints. In an isolated Windows Unity 6000.0.69f1 project, the default and full catalogs each completed all 13. All 351 tool calls and 50 skill reads succeeded. The report identifies the exact package and client used. [Multilingual evaluation](https://github.com/ykh09242/unity-mcp/blob/9707e70a62f3a929a29fa4bb7d8ac30ea9f3e3e4/tools/experiments/preflight_policy_confirmation.md)

## [2.6.0 — Share an Editor across chats and test save upgrades in built games](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.6.0)

A script reload could leave one chat holding the Editor while every other chat waited. Unity MCP 2.6.0 releases that slot when the reload interrupted a request before Unity started it. This release also takes verification into the built game. You can now open a previous build's save in a new Player, restart it, and check what survived.

### Keep working when another chat triggers a reload

Two chats reading the same Editor state can share one observation and keep separate timeouts. If one stops waiting, the other can still receive its result. For a refresh, use `get_compile_job` with the original job ID. The status `interrupted_before_native_dispatch` means Unity never received the compile request. If dispatch is uncertain, the original job remains the place to check before starting another refresh. [Editor readiness and recovery](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.6.0/docs/editor-readiness-and-previews.md)

### Test a save migration across three launches

With two registered standalone builds and a project-owned scenario that uses a disposable save slot, run `unity-mcp verification-candidate save-upgrade`. The previous Player writes the save, the new Player migrates it, and a fresh process opens it again. Check that the player's coin balance survives and a one-time migration runs exactly once. This check runs on prebuilt Players without launching Unity Editor. [Save-upgrade guide](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.6.0/docs/verification-save-upgrade.md)

### Trace a surprising value to its source

- **A lamp is too bright.** Use `prefab_overrides` with `action="trace_property"` on the Light component's `m_Intensity`. The result follows the scene instance through its prefab variants and identifies the layer that supplied the value. [Prefab example](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.6.0/docs/development/prefab-property-origins.md)
- **A loading screen opens the wrong scene.** `verification-candidate scene-index-diff` shows where a literal `LoadScene(1)` points before and after a Build Settings reorder, with the old and new scene GUIDs and paths. [Scene-index example](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.6.0/docs/verification-scene-index.md)
- **You need the cameras in a scene.** The assistant can use your question to compare the operations available to its connection and select the read-only camera inventory. The catalog needs no separate search model or API key. [Tool discovery](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.6.0/docs/task-tool-discovery.md)

After updating the package, regenerate existing stdio client configurations to select the pinned 2.6.0 server. [Client setup](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.6.0/website/docs/getting-started/clients.md)

## [2.5.0 — Discover tool actions and verify what Unity changed](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.5.0)

Run `unity-mcp tool catalog --tool manage_shader` to see the shader operations in the offline catalog. In a connected MCP client, call `manage_tools` with `action="describe"`, `tool="manage_shader"` and `operation="diagnostics"` for the exact operation schema. The same catalog powers multilingual tool search. [Tool discovery reference](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.5.0/website/docs/reference/tools/core/manage_tools.md)

- **Verify the source you edited.** `manage_verification` offers `script-check`, `editmode-check` and `playmode-check`. Capture a pre-edit baseline with `prepare`, run the check after editing, and inspect `report` for diagnostics, source freshness and gaps in test coverage. [Verification profiles](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.5.0/docs/verification-profiles.md)
- **Inspect the result of an edit.** Supported authoring tools attach scoped observations to `data.verification`, such as retained prefab overrides or values read back from a UI target.
- **Diagnose a shader in place.** Read its cached compiler messages with `diagnostics`, or use `compile_variant` in idle Edit Mode with a specific pass, platform and keyword set.

After upgrading, refresh the bundled client skills and reconnect.

## [2.4.1 — Preview UI prefabs at the scale of a scene Canvas](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.4.1)

Capture a popup at phone resolution using the Canvas it will live under. Resolve the intended parent with `find_gameobjects` in the same Editor, then pass its GameObject instance ID to `capture_prefab` as `ui_parent`. Use an active screen-space Canvas or a RectTransform under one, and replace `12345` with its live ID.

```json
{
  "prefab_path": "Assets/UI/ConfirmPopup.prefab",
  "width": 1080,
  "height": 1920,
  "ui_parent": 12345
}
```

- The preview recalculates the parent's CanvasScaler for the requested resolution and carries over the static parent layout, CanvasGroup alpha, rectangular clipping and nested Canvas boundaries. The capture leaves scene objects in place.
- `data.ui_context` reports the effective scale, its source and preview limits. Without a parent, the tool uses the prefab's authored Canvas or reports a 1× fallback.
- Compare static placement and clipping in the PNG. Use a running Game View for Safe Area scripts, sibling-dependent layout and interactions. [Capture parameters and examples](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.4.1/website/docs/reference/tools/prefabs/capture_prefab.md)

## [2.4.0 — Edit against a known script snapshot and recover partial work](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.4.0)

Read the lines you plan to edit with `unity-mcp --format json script read "Assets/Scripts/Player.cs" --start-line 10 --line-count 20`. Pass the returned `sha256` to `script edit --expected-sha` with your edits. Unity rejects the edit if the file changed since the read. Calls that omit the flag still fetch a hash at edit time.

- **Recover after a partial edit.** Mixed script edits, UI source changes and model imports report which files were already published if a later step fails or is canceled.
- **Target the right Editor.** A local HTTP launch that loses a listener race identifies the ownership conflict and the recovery action. On a local MCP server, set `UNITY_MCP_REQUIRE_EXPLICIT_TARGET=true` and restart the server to require an explicit Unity target for edits, code execution and tests. [Explicit target setup](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.4.0/docs/explicit-local-target-policy.md)
- **Search across loaded scenes.** Try `unity-mcp gameobject find "Player" --scene-scope all_loaded` and pass the returned cursor to continue. Component and material-slot selectors support precise edits when an object has multiple candidates.
- **Work with large reference graphs.** Capture and event pages are bounded by bytes, and collection can continue past an oversized asset.

## [2.3.4 — Speed up cached reference queries in large projects](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.3.4)

When you open a cached incoming or outgoing page of direct Unity asset references, Unity MCP can deliver it with two graph database connections on a supported Editor. The previous release used 11 with file watching and 15 without it. An older Editor without file watching now uses three.

- In a Windows fixture with 35,804 assets and an in-memory Editor response, median outgoing server time with file watching fell from 29.89 to 7.08 ms. The query returned two edges in both versions.
- Mixed pages still check manual, external and runtime references. Concurrent validation preserves newer exclusion observations made by another server.

## [2.3.3 — Prioritize the asset you’re inspecting in the reference graph](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.3.3)

To bring one prefab's dependencies forward while the graph is still collecting, call `manage_reference_graph` with `action="query"`, `node="asset:<guid>"` and `direction="outgoing"`. On a supported Editor, the collector can prioritize that pending asset and continues its regular work between requests. Incoming pages show their progress hint until collection finishes.

Warm queries spend less time verifying and delivering cached results. Median outgoing server time fell from 49.66 to 29.79 ms in a Windows fixture with 35,804 assets and an in-memory Editor response. For the incoming case without a file watcher on a supported Editor, verification went from four Editor requests to two.

## [2.3.2 — Reuse verified references after restarting Unity](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.3.2)

Reopen Unity and continue exploring references in the same project. The collector can reuse static evidence for the same user and project after checking current assets, dependencies and exclusions. Runtime captures, external grants and authored declarations stay scoped to the original Editor session.

- While collection runs, cached queries expose verified direct Unity dependencies after checking the inventory and exclusions. `graph_status.partial_static` marks the partial page.
- Saving the same collection policy preserves the active index. Use `rebuild` to request a fresh collection.
- Unreadable optional source files get a diagnostic while direct Unity dependencies remain queryable.

[Reference graph guide](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.3.2/docs/REFERENCE_GRAPH.md)

## [2.3.1 — Resume interrupted reference graph collection](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.3.1)

Inspect references while Unity MCP inventories a large project. Collection can continue beyond 128 pages and resume from the last committed page after a transient connection or database failure. An expired or inconsistent snapshot starts a fresh inventory.

- The Editor explorer and graph queries show when more references may appear, even on an empty page. The hint clears when collection finishes.
- Graph collection and reflection reads leave execution journal capacity available for commands that need duplicate-execution protection. If a full journal refuses a command before execution, the response identifies that refusal.

[Reference graph guide](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.3.1/docs/REFERENCE_GRAPH.md)

## [2.3.0 — Find Unity tools by task and trace URP routing](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.3.0)

When a camera renders with an unexpected URP feature, start with `unity-mcp tool search "URP renderer diagnostics"`. The offline CLI search shows matching tools, support status, and relevant official Unity skill links. [Task discovery guide](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.3.0/docs/task-tool-discovery.md)

- **Trace the camera's renderer.** The experimental `graphics pipeline-diagnostics --target MainCamera` shows the effective renderer, feature state, and observed Render Graph settings. Use a frame capture to confirm execution. [Graphics diagnostics guide](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.3.0/docs/GRAPHICS_DIAGNOSTICS.md)
- **Read more without rerunning the job.** Follow the cursor through a large prefab hierarchy. For an oversized MCP result with a retained handle, use `read_response` to retrieve the original output in pages. [Response delivery guide](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.3.0/docs/response-delivery.md)
- **Trace unexpected configuration.** Run `unity-mcp doctor --config` for redacted CLI configuration sources, or read `mcpforunity://doctor/config` for the serving process.
- **Preserve concurrent script edits.** Publishing detects source conflicts, and recovery checks that an existing script matches the requested contents before reporting a successful creation.
- **Inspect project issues.** Experimental Project Auditor reporting requires an already installed `com.unity.project-auditor` 1.0.1. Starting analysis requires edit and run permissions. [Project Auditor guide](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.3.0/docs/PROJECT_AUDITOR.md)

## [2.2.1 — Recover after interrupted Unity compilation](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.2.1)

If Unity cancels a compilation and omits its completion event, Unity MCP can now clear the recovery lock when it observes that the supported Bee task terminated and the Editor later settles.

- **Carry the evidence through reload.** The recorded cancellation or fault survives domain reload so the next independent compilation can proceed after the Editor settles.
- **Keep the interrupted job queryable.** It retains its `compile_id` and reports an unknown outcome with `compilation_canceled` or `compilation_faulted` when observed.
- **Check whether your Editor can use this path.** The fallback recognizes a specific Bee task shape, exercised on Unity 6000.0.69f1. Other task shapes still rely on Unity's completion events. [Native job coordination guide](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.2.1/docs/NATIVE_JOB_COORDINATION.md)

## [2.2.0 — Keep queued work moving through Editor reloads](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.2.0)

A script change can reload Unity while a test run or build is waiting in the queue. With both components on 2.2.0, eligible queued requests can continue after the same Editor reconnects, keeping the original request identity and deadline.

- **Keep an accepted job on track.** Queued builds retain their profiles and effective scene lists, and queued tests retain their filters. Look up an accepted job with its original ID.
- **Continue preparation when the inputs still match.** Queued navigation bakes recheck the saved scene and settings. Eligible asset generation jobs recheck authorization and inputs before making their first provider submission.
- **Recover the original outcome when possible.** A validated stdio or WebSocket reconnect can return a retained result. When started work has an uncertain outcome, inspect the job or the affected state before retrying. Package jobs distinguish the installed state from confirmation that a particular request succeeded.

Continuation requires the original Editor process and current permissions. An Editor or MCP server restart ends continuation for pending commands. [Reload continuation guide](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.2.0/docs/reload-continuation.md)

## [2.1.9 — Capture prefab previews in an isolated scene](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.1.9)

To review a UI prefab or model in Edit Mode, call `capture_prefab` for a PNG. With a graphics-capable Editor, it renders a root RectTransform UI or a front view of a model in a temporary preview scene. Edit-time callbacks may run. [Prefab capture reference](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.1.9/website/docs/reference/tools/prefabs/capture_prefab.md)

- **Keep prefab relationships when authoring.** Duplicating instances preserves their prefab connection, direct component edits record prefab overrides, and a prefab save protects an occupied destination.
- **Pick up a test investigation after reload.** Job status retains complete and partial results, and threaded Play Scenario messages stay with the iteration that produced them.
- **Keep client settings during setup.** Reconfiguration preserves owned startup options and tool profiles. Bulk setup skips manual-only clients, and the Editor surfaces disabled Codex stdio entries and configuration errors.
- **Check current reference results.** Reference analysis checks freshness before delivery and applies bounds to parsing and external source collection.

Remote callers need compiler authority for affected asset and build changes. Observing retained test jobs requires a current read grant.

## [2.1.8 — Identify the job blocking your next Editor command](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.1.8)

When a refresh has been acknowledged and your next tool call is still blocked, check Editor state or doctor for the native operation and recovery action.

- **See the same readiness decision across tools.** Editor state, capability discovery, and doctor reflect work Unity MCP is still tracking even when Unity's compiling and updating flags appear idle. The server and CLI refresh waits return `recovery_required` promptly when work needs inspection, retaining the refresh and compilation evidence they have.
- **Check the last completed test run at a glance.** Editor state retains the observed result and total, passed, failed, and skipped counts until a new run begins.
- **Inspect the current Play session.** The shorter startup guide links to focused instructions for live checks. If a dedicated tool lacks the action, Execute Code can help when it is exposed, enabled, and consented to. The guide covers how to scope changes and clean up temporary objects without restarting Play Mode. [Authoring and recovery guide](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.1.8/docs/UNITY_AUTHORING_RECOVERY.md)

## [2.1.7 — Keep watching test and compile jobs after reload](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.1.7)

If Unity reloads while you're waiting on a test run or checking a compilation, continue with the same job ID after the same project reconnects under the same credentials.

- **Keep your place in the results.** Status reads retain the requested detail flags and result cursor. Test waits follow the new connection within the original deadline. If observation expires, the last known status is marked stale or the job status is reported as unknown. Retry the status read with the original ID.
- **Give a busy Editor time to answer.** HTTP `editor/state` now waits up to 30 seconds by default. Use `UNITY_MCP_STATE_TIMEOUT` to adjust that budget up to 300 seconds. Heartbeats keep their short timeout.
- **Understand empty Console locations.** Structured entries and tail results provide diagnostics about source locations and stack traces Unity supplied, including whether a stack trace was requested. Omit `fields` to see these diagnostics. [Authoring and recovery guide](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.1.7/docs/UNITY_AUTHORING_RECOVERY.md)

## [2.1.6 — Preview serialized prefab edits before saving](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.1.6)

When adjusting a prefab's UI anchors, use `prefab_contents` with `action="modify_contents"` and `preview_only=true` to see the serialized diff before saving.

- **Edit a Vector2 in one call.** Fields such as `m_AnchorMin` and `m_AnchoredPosition` accept a pair of finite numeric `x` and `y` values. Invalid vectors are rejected before saving, and existing per-axis edits still work.
- **Review indirect changes.** The preview compares isolated contents with the imported prefab and shows observed layout changes alongside your requested edits. Check its coverage and truncation indicators, then review the final asset diff after saving. Edit-time callbacks can still have external effects.
- **Recover from a reconnect or Play Mode stop.** `operation_target_changed` distinguishes pre-dispatch refusal from an unknown outcome that needs inspection before retrying. If Console access is deferred during a Play transition, the response points you to `wait_for_editor_ready` within the original deadline. [Authoring and recovery guide](https://github.com/ykh09242/unity-mcp/blob/ykh09242-v2.1.6/docs/UNITY_AUTHORING_RECOVERY.md)

## [2.1.5 — See when the Editor is ready after a refresh](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.1.5)

When `refresh_unity` waits for a reload, its `resulting_state` now reflects the latest observed Editor phase. Once Unity reports readiness, the response updates its follow-up guidance while preserving the original dispatch details.

- **Read the compiler outcome directly.** `compilation_goal_satisfied` means Unity reported a pipeline cycle associated with the request. Check `compilation.outcome` and its diagnostics for success or failure. `source_revision_confirmed` requires evidence linking the source to the loaded assembly.
- **Keep readiness evidence when the final check times out.** A final coordination read uses the remaining budget and preserves known results, snapshot age, and any observation error. The original deadline still applies.

## [2.1.4 — See what is keeping Unity busy](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.1.4)

An idle Editor can now report itself ready while an external-file scan is still in progress. Scan coverage appears in `advice.warnings`. Compilation, imports, reloads, and test cleanup still hold readiness until Unity can accept work.

- **Keep compiler evidence when readiness takes longer.** `refresh_unity` observes compilation while it waits. A timeout returns the latest compiler snapshot and its age alongside the outstanding readiness blockers.
- **Wait until tests release native resources.** A positive `get_test_job.wait_timeout` also waits for cleanup when the package reports it. Immediate or expired polls keep their results and pages and report `native_cleanup_pending` so you can resume polling the same job.

## [2.1.3 — Follow the same compilation through a domain reload](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.1.3)

When `get_compile_job` receives the full `Name@hash` over HTTP, it can now wait for that Editor to reconnect through a reload. Polling stays with the same Editor and keeps the original request deadline. Idle stdio sockets also reconnect before capturing the identity of the next operation.

- **Assign component lists directly.** Pass integer Unity instance IDs in serialized arrays and lists, including custom component references. Invalid assignments preserve the prior values.
- **Follow tests before results are ready.** Paged test queries return progress while artifacts are being prepared and honor the requested wait timeout.
- **Refresh Inspectors after prefab edits.** Switching or closing Prefab Mode through MCP synchronizes pending Inspector rebuilds so stale targets clear while unrelated Inspector locks and selections are preserved. Older Editors may use a best-effort shared Inspector refresh.

## [2.1.2 — Keep ignored files out of the reference graph](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.1.2)

Generated and temporary files can now stay out of your reference graph automatically. Collection respects root and nested `.gitignore` rules by default, and **References > Rules & source configuration > Collection policy** accepts graph-only exclusions. The graph reconciles existing evidence when rules change and preserves authored declarations.

- **Keep long-running project evidence intact.** Graph snapshots share immutable evidence, and a fresh graph store can open safely from cooperating processes. Asset generation and capture check resource limits before admitting large jobs.
- **Use compatible Addressables 1.x through 4.x.** Inspection and editing check the installed package for the APIs and profile schema each action requires. Layout analysis checks the report against the installed package and refuses reports with Content Directory data.
- **Finish recording and test runs predictably.** Recording uses the default scope when callers omit it. Background tests release native ownership after cleanup and keep completed results available during the next run.
- **Protect shared assets and project settings.** Guarded prefab and graphics edits preserve borrowed assets. Package writes require both **EDIT** and **RUN**, and explicit Play-only Animator writes preserve controller defaults.

## [2.1.0 — Coordinate multiple agents in one Editor](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.1.0)

When two agents share a Unity Editor, they can now inspect compatible state concurrently while conflicting changes wait their turn. Unity enforces this across MCP connections and server processes, with independent coordination for each Editor.

- **Keep ownership until Unity finishes.** A build, compile, or test job can keep its native operation slot after the first response and through cancellation and cleanup. Status and cancellation have dedicated calls.
- **Retry only a command proven never to have started.** Request-bound receipts let the server distinguish admission refusals from uncertain outcomes. Retries stay within the original deadline and apply to the rejected command, preserving any earlier batch work.
- **Recover receipts across restarts.** Receipt timestamps remain consistent across coarse system-clock ticks. New private journals use schema 3. Earlier servers refuse to read that format.
- **Check fixed TMP layouts across device profiles.** Supported fixed rectangles now produce device-profile results. Diagnostics flag layouts that depend on metrics or custom providers as partial.

Update the Unity package, restart the MCP connection, and review any protected local skill changes before syncing the pinned skill.

## [2.0.2 — Record scenarios with legacy Input](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.0.2)

Projects using Old Input Handling can now observe legacy input and record it into scenario drafts without changing project settings. Recorded `UnityEngine.Input` events are observation-only. Use the target-based uGUI clicks to replay those flows with **Old**, **New**, or **Both**.

- **Use the Addressables version your project already has.** Compatible stable versions from 1.28 through 2.x are checked against the requested action and stored schema. Undo and Redo refresh stale Addressables 1.x entry lookups.
- **Diagnose what a UI control actually receives.** TMP caret and text graphics retain native raycast behavior. Device-profile diagnostics identify unsupported layout providers while still reporting available results.
- **Follow jobs through completion.** Package waits preserve job identity and failure results. Compilation reports an unknown outcome when Unity supplies no assembly events, and background tests keep reporting progress through native cleanup.
- **Preserve Editor state during automation.** Transient physics stepping preserves clean settings, and desktop focus recovery requires opt-in.

After updating the package, restart the affected MCP server and reconnect the client.

## [2.0.1 — Keep automation moving in an unfocused Editor](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.0.1)

A queued tool call or Play startup can now wake an unfocused Unity Editor on demand. External-change scans also advance in the background between client requests.

- **Wait for the actual job outcome.** HTTP waits follow native progress and finalization within one request budget and preserve failures, cancellations, and unknown outcomes.
- **Edit inactive objects and build TMP controls.** Delete inactive objects by ID, name, or hierarchy path with Undo. Toggle and TMP Input creation supports cached glyphs in compatible fonts and reports when a control would require new glyphs.
- **Start with the tools a fixed-inventory client needs.** Choose **Tools > Advanced connection options > Startup tools**. Select **Full** when needed, restart local HTTP or regenerate the stdio configuration, then reconnect the client. The server also accepts `--tool-profile full`.
- **Resolve Skill Sync conflicts with context.** A matching skill reports that it is already up to date. Protected conflicts show how to compare against the pinned source before reconciling local changes.

## [2.0.0 — Trace asset dependencies and replay gameplay checks](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v2.0.0)

Before changing a shared asset, trace what depends on it. After editing the scene, replay a saved gameplay check and compare the result. Unity MCP 2.0.0 adds both workflows to the Editor.

- **Investigate changes with reference evidence.** Follow Unity asset links, supported C# loading patterns, and authorized configuration sources in a persistent graph. Inspect where a link came from, save a snapshot, and compare it with a later revision.
- **Turn Play Mode checks into repeatable runs.** Review a recording before replay, save scenarios and suites, and run suites in supported standalone Players. Retain assertions, screenshots, and per-run results for comparison.
- **Preview supported edits before applying them.** Review scene, prefab, script, and batch changes, then check which steps applied or need attention. Long-running operations have job status and evidence you can inspect after a disconnect.
- **Find controls and evidence in the Editor.** Search settings, review skill changes, and open operation details on demand. The authoring tools cover workflows such as sprite-sheet animation and guarded Addressables edits.

When switching from upstream, remove `com.coplaydev.unity-mcp` before installing the fork because they share assembly names and asset GUIDs. Reconfigure clients to use the pinned server and enable the original tool IDs you need under **Compatibility**. [Migration guide](https://github.com/ykh09242/unity-mcp/blob/12de216410c854500985e8e6d25f5969844ed334/website/docs/getting-started/migrate.md)

## [1.2.1 — Refresh local HTTP tokens in Codex and Claude Code](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v1.2.1)

Connect Codex and Claude Code to local HTTP without copying a fresh token after every server restart. When the installed CLI supports it, **Configure** sets up Codex's `http_headers_helper` or Claude Code's `headersHelper` to read the current launch token on connection.

- Claude Code's automatic refresh baseline is **2.1.193**. For older or unrecognized CLIs, use stdio or update the client. Codex is checked for helper support when you configure it.
- **Configure** now handles transport switches and catches stale managed HTTP headers. OpenCode and OpenClaw configurations are read back after saving.
- Custom authentication helpers and Claude OAuth registrations require manual review.

After updating the Unity package, select your transport, click **Configure** once, then restart or reconnect the client. Clients using static headers still need **Configure** after token rotation. The Python server remains at 1.2.0.

## [1.2.0 — Preserve Unity edit order through reconnects](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v1.2.0)

Transport retries no longer replay a mutation whose outcome is uncertain. An in-flight edit must settle before a later mutation starts, including when the connection is replaced. Large WebSocket results can use bounded binary chunks when both peers support them.

- `manage_prefabs` accepts an instance ID, unique name, or full hierarchy path for `create_from_gameobject`. Use the returned `rootObjectName` or `rootObjectPath` for subsequent prefab edits.
- `read_console` can return selected `fields` in JSON or detailed output. Include `type` and `message`, and set `include_stacktrace=true` to request `stackTrace`.
- Blender Bridge operations require explicit `blender_bridge` consent in the Editor, including from batches and direct panel actions.

**Upgrade the Unity package and Python server together.** The internal stdio bridge uses an authenticated v2 handshake, so regenerate stdio client configurations and clear unintended server overrides. Custom tools should return bounded JSON-compatible data. Unsupported custom model serialization hooks can trigger `response_payload_limit`. Python 3.11 or newer is required.

## [1.1.4 — Select Python 3.11+ for server startup](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v1.1.4)

**Python 3.11 or newer is required.** Generated HTTP and stdio commands now explicitly select a supported interpreter. This prevents a dependency import failure that could surface during tool registration even after `--help` succeeded on Python 3.10.

- Server 1.1.4 updates FastMCP and MCP and uses the standard-library `tomllib` for version discovery.
- The Windows long-path fix continues to install the server from a commit-pinned GitHub archive, with uv caching it for later launches.

If needed, install Python with `uv python install 3.11`. Clear any unintended **Server Source Override**, regenerate your stdio client configuration, and update hand-written launch commands that select Python 3.10.

## [1.1.3 — Start the server on Windows without a long Git checkout](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v1.1.3)

Windows users who hit `Filename too long` during Python server setup can use the default install without changing Git or system settings. Unity now gives uv a GitHub source archive pinned to the same commit, so uv can build `Server` without checking out the repository. The Python server stays at 1.1.1.

After updating, clear any unintended **Server Source Override** and regenerate stdio client configurations that still point to the old Git source. The archive gets its own uv cache entry, so the first install may need network access. An intentional Git override still uses a checkout.

## [1.1.2 — Install client skills from a tagged Unity package](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v1.1.2)

**Install Skills** now uses the same branch selection as package update checks. Tagged and commit-pinned installs use the fork's `beta` branch, fixing the HTTP 404 caused by looking for the missing `main` branch. Explicit `main` installs still request `main`.

The **Script Validation** dropdown returns to a compact height, and the MCP windows follow Unity's light and dark theme colors.

Update the Unity package's Git revision to get the fixes. The pinned Python server remains at 1.1.1.

## [1.1.1 — Keep connections running after closing the MCP window](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v1.1.1)

Set up Unity MCP when you need it, then close the redesigned window while the server and Editor bridge continue running. Open **Local Setup Window** from **Window > Unity MCP (ykh09242)**. **Start HTTP on Editor Startup** remains an optional background preference.

- Search the tool and resource catalogs without losing saved foldout state. Preferences keep unsaved edits while you search or save another setting.
- Unity Package Manager and frame waits that use Editor Coroutines can continue when their window closes. Unity Package Manager resolves the `com.unity.editorcoroutines` 1.0.1 dependency during import.
- Supported mutation tools reject malformed inputs before waiting for the Editor to become ready. Code execution also reuses recent successful compilations while running each invocation against the current Editor state.

Regenerate existing client configurations after installing to pick up the 1.1.1 server source. Unity 2021.3 remains the declared minimum, and the server requires Python 3.10 or newer.

## [1.1.0 — Build and diagnose Canvas UI](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v1.1.0)

Build a Canvas-based interface and check how it lays out across screen sizes with `manage_ugui` in the optional `ui` tool group.

- Inspect Canvas hierarchies and create canvases, panels, images, buttons, and TextMeshPro text. Edit layout or CanvasScaler settings by GameObject name, hierarchy path, or instance ID. Changes participate in Unity Undo.
- Run `diagnose` at up to eight resolutions. It uses a disposable preview to report possible clipping, overflow, overlap, and blocked interactions with the affected objects.
- Play-mode screenshots incorporate CoplayDev's asynchronous composited capture. When a camera fallback is needed, the result includes `captureSource="camera_fallback"` and explains why. Numeric parsing and built-in serialized property resolution also incorporate upstream fixes. [Upstream screenshot change](https://github.com/CoplayDev/unity-mcp/pull/1428)

After updating, regenerate the MCP client configuration so it uses the 1.1.0 server pin. Local HTTP clients need the current launch token after a server restart.

## [1.0.0 — Preview C# edits before applying them in Unity](https://github.com/ykh09242/unity-mcp/releases/tag/ykh09242-v1.0.0)

Review a proposed C# edit before it touches your Unity project. The first independently versioned release of the ykh09242 fork of [CoplayDev's Unity MCP](https://github.com/CoplayDev/unity-mcp) introduces its own Unity package and a Python server pinned to a source commit. The fork retains the original MIT license, authorship, assembly names, and asset GUIDs.

- Pass `options.preview=true` to `script_apply_edits` to get proposed contents and hashes without writing the file or scheduling a refresh.
- Play or stop an existing scene `AudioSource` in Play mode with `manage_audio`.
- Local HTTP and WebSocket control use a per-launch `X-Unity-MCP-Token`. The loopback CLI discovers the token automatically. High-impact tools such as `execute_code` and `manage_script` require explicit Editor consent.
- On MCP 2 sessionless connections, select the Editor for each call with `unity_instance` on tools or `_meta.unity_instance` on resources. Failed Unity commands now return a nonzero CLI exit status.

If you are moving from the upstream package, remove `com.coplaydev.unity-mcp` before installing `com.ykh09242.unity-mcp`, then regenerate your MCP client configuration. The declared Unity minimum is 2021.3 and the pinned server requires Python 3.10 or newer.

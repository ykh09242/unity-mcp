# Unity MCP improvement record

**Reviewed revision** `b27fe52b46851a6f68c83bf80fa0075638a49e23`, local `beta`, December 4, 2026 (Asia/Seoul). The checkout started clean. Its four commits beyond the locally recorded `origin/beta` at `4ed17b713` changed three animation writers and their tests. The comparison with the last broad review at `45b7f4424` spans 88 commits and 236 changed files. Use `git diff --stat 45b7f4424..b27fe52b4` to inspect that range. At the final check the remote beta ref was still `4ed17b713` and GitHub listed no push workflows for the reviewed SHA.

**Open work** comprises 27 confirmed defect families (9 P1, 17 P2 and 1 P3) and two optional improvements. Start with accidental persistence in **EDIT-01**, the editing and target-selection errors in **EDIT-02** through **EDIT-07**, and the conflicting verification evidence in **REPORT-01**. P1 identifies an unintended content change, a wrong target, or misleading verification that can direct a user to trust the wrong result. P2 covers other correctness, recovery and scalability defects. P3 covers lower-impact input or display behavior. Each ID names a cause to fix and retest across its callers.

## Previous decisions and starting evidence

| Earlier review or delivery | What it established | What this pass revisited |
| --- | --- | --- |
| The tracked November remediation and the December 1–3 local review series | The local reviews at `c296361f6`, `38f6957ed`, `089d5d0cf` and `45b7f4424` successively examined different revisions. The last three had implementation ledgers for 32, 41 and 41 items. | Used the earlier records to identify already-fixed entry points and their controls. This pass did not rerun every historical row. [Tracked remediation](development/project-review-remediation-2026-11-11.md) |
| The 41-item delivery from `45b7f4424` through `3658c3b02` | Covered build requests, UPM IDs, retained scenario children, Player JUnit, graph binding, exact-object traversal, CLI handles and release evidence. | Followed neighboring entry points, alternate representations, later retries and exports. References to earlier item numbers below name this review unless a different revision is given. |
| Single-target and single-file work through `9fd7f2675`, then selected-clip work through `4ed17b713` | The retained selector matrix passed 32/32. The file-save matrix passed 26/26. The paired selected-clip run passed 434/434. The later compatibility work restored all 21 hosted compile combinations. | Used distinct hosts, outside-file dirty objects and closed clip operations as controls. Checked same-host components, persistent prefab IDs and three writers identified in the subsequent controller handoff. |
| Existing-controller round, `4ed17b713` through the reviewed revision | The handoff still described a pending full run. The final source receipt and XML establish **625/625** at `b27fe52b4`, with the same 625 names as the **609/625** baseline and a normal post-fix exit. | The controller dirty guards and null blend-type fix retain their closed status. EDIT-02 and EDIT-03 concern contradictory caller inputs on clean assets. |
| Hosted installer history at `9fd7f2675` | The retry failed to establish installer evidence. Fresh fork tool runs succeeded later, including at `4ed17b713`. Its compile workflow passed seven Unity versions on three compile targets. Its qualification workflow recorded native qualification unavailable and skipped the final qualification gate. | CI-01 replays the failed attempt's original evidence. The hosted state observed for `4ed17b713` is distinct from the locally tested revision. [Installer retry](https://github.com/ykh09242/unity-mcp/actions/runs/47248750728) · [Later installer](https://github.com/ykh09242/unity-mcp/actions/runs/47265577524) · [Compile](https://github.com/ykh09242/unity-mcp/actions/runs/47265577401) · [Qualification jobs](https://github.com/ykh09242/unity-mcp/actions/runs/47265577609) |

The earlier reports live in a local evidence archive. In an original checkout, the relevant records are under `.work/reviews/`, including `implementation-2026-12-03-45b7f4424.md`, `single-target-stability-2026-12-04-3658c3b02.md`, `single-asset-save-2026-12-04-493a91541.md`, `compile-recovery-2026-12-04-9fd7f2675.md`, `animation-clip-save-2026-12-04-6d354d124.md` and `controller-save-2026-12-04-4ed17b713.md`. The final controller evidence is `controller-authoring-after.xml` and its source/invocation receipts under `.unity-ci/CS-20261203-deliver-45b7/`.

## Review coverage

Eight read-only reviewers covered the domains below. The primary review traced shared implementations, reconciled their results, exercised both public script edit adapters and the documentation lookup, and ran additional tests in a disposable Editor project built from the reviewed Git tree.

| Project area | Evidence examined or executed | Limits |
| --- | --- | --- |
| [Unity authoring](#unity-authoring-and-script-editing) | Animation controllers and curves, shared asset files, ScriptableObject overwrite, skybox, PanelSettings, prefab ownership, graphics, physics and audio. Native Editor probes compared bytes, reimported values, selection and Play Mode state. | Windows Unity 6000.0.69f1. Adjacent importer, SpriteAtlas and optional-package variants are listed under outstanding coverage. |
| [MCP transport and operations](#transport-operations-and-native-jobs) | Resource middleware, HTTP registry/session replacement, stdio connection contention, observation, handoff, Test Runner admission and verification children. Production Python paths used controlled sockets, readers or native replies. | No physical Editor reconnect, lost native Test Runner acknowledgment or cross-host transport run. |
| Build and package management | Public parameter forwarding, platform and settings actions, UPM registry comparison, stored build IDs and reload evidence. Production C# methods ran with Unity settings, switch or manifest boundaries substituted. | No platform reimport or registry modification. Six owner files matched the earlier native 231-case and single-reload fixtures. |
| [Reference Graph](#reference-graph) | C# facts, Roslyn binding controls, incremental invalidation, configuration import/export, SQLite publication and exact-object traversal through the production query path. | In-memory SQLite and bounded fixtures. Physical WAL recovery, full-project latency and remote graph transport were outside these checks. |
| [Scenario and Player evidence](#scenario-and-player-reports) | Retained real Editor/Windows Player reports, ordinary and streamed HTML, JUnit, offline regression and flakiness. A synthetic completed soak journal exercised chart export. | Report substitutions were controlled input changes. This pass did not launch a standalone Player or observe spontaneous corruption. |
| [Public clients](#public-cli-discovery-and-documentation-lookup) and [script editing](#unity-authoring-and-script-editing) | Real Click commands, in-process FastMCP clients in both protocol modes, PowerShell parsing, script span conversion and documentation lookup with an HTTP fixture. | CLI wire capture used a recording adapter. Unity documentation availability, installed-client UI and external searches were outside the probes. |
| [Delivery](#ci-and-release-evidence) and other surfaces | Installer attempt archives, Actions job metadata, publication cutoff and native/compile gate semantics. Read Setup path identity and the corresponding launcher fixture. | No publication or CI rerun. Full website, every generated tool, third-party integrations, visual layout, other OS Editors and every optional package were outside this pass. |

## Confirmed defects

### Implementation and verification

The findings below describe the review baseline. The following entries record later changes and the evidence used to assess each family.

| Family | Disposition and covered candidates | Verification and remaining scope |
| --- | --- | --- |
| REPORT-01 | Fixed embedded child identity checks in JUnit, ordinary HTML and streamed HTML. Readers compare every identity field present on both sides. Historical embedded rows may omit fields. Retained references still require their canonical path and complete identity. The ordinary Player profile uses the admitted run for analysis and HTML, including when the saved path becomes a different file or a directory. | Offline regression, JUnit and HTML tests exercise the normal exporters, four explicit contradictions, legacy inputs and conflicting saved evidence. Two independent reviews checked all three exporters. |
| REPORT-02 | Successful complete soak profiles render the full admitted journal. Budget and HTML share the same candidate observation, and direct baseline HTML reuses both chart inputs for its comparison. The launch result binds the client summary, the journal and a digest of the admitted final report. History checks the digest on the bytes it consumes. Failed or incomplete soaks retain their native exit and expose the unavailable full-history HTML gate. | Regression fixtures compare direct and profile HTML byte for byte, replace the whole candidate directory and change capture settings under the same job ID. Review identified both replacements. A further independent review accepted the digest check. Fresh native Player launch on this implementation is pending. |
| REPORT-03 | Both analysis paths require known compatibility before declaring a mixed history intermittent. Counts, denominator and individual outcomes remain available for an unknown environment. | Tests assert 99 passes and one failure with both known and unknown provenance. The reviewer checked both finalizers and their rendered HTML. |
| OPS-05 | Fixed platform and settings admission and routed explicit Standalone Server settings through the same named target on MCP, CLI and Editor entry points. Feature readiness and omitted subtargets retain their documented Player context. | Independent re-review accepted. Unity 6000.0.69f1 passed the 36-case Windows selection and the separate active-Android rejection. Public Server defines changed while a direct Player read stayed unchanged. Server backend, architecture and bundle ID were read through the public path. Writes to those three settings and a successful platform reimport remain unverified. |
| OPS-06 | Registry addition and removal share URL identity. Scheme and host ignore case. Path, query, fragment and trailing slash retain their significance. CLI removal by name retains its existing contract. | The native test created two manifest entries differing only by path case, preserved bytes on a slash-only mismatch and removed exactly one entry using uppercase host spelling. Independent re-review accepted. |
| CI-01 | Settled installer snapshots require the same attempt, job, runner, SHA and numbered step history. Historical summary advancement requires independent job evidence. Duplicate stages, backward status changes, conflicting completed steps, impossible partial summaries and unfinished install steps fail verification. A timeout leaves a usable failure report. | Replayed GitHub run 47248750728 with its two original archive ZIPs. Both verified and seven jobs carried forward. The 121-test delivery selection includes historical contradictions, detail timeouts, unchanged post steps and exhausted refresh. No installer or release was published by this check. |
| CI-02 | Publication evidence selects a successful exact-SHA gate completed by the cutoff, including its own or eligible earlier dependencies. A current check still uses the latest successful run state. Duplicate gates or qualifying dependency rows refuse proof. | Independent reviewers exercised later success and failure, earlier carried work, missing or ambiguous gates and dependencies completed after the gate. Regressions call the release verifier with real-shaped paginated API fixtures. An affected historical release was not established. |
| EDIT-07 | Both script edit tools validate every LSP endpoint and coordinate before loading the document, including a text edit inside an ordered mixed batch. Index and line/column edits keep their existing conversions. | The public-adapter matrix covers missing coordinates, explicit zero, CRLF and supplementary Unicode. Invalid inputs caused zero reads and zero writes. Valid ranges preserved the surrounding text. |
| CLIENT-01 | Table output retains cursors, revisions and exact Editor selectors in list, status, scene and sprite geometry commands. Selection and mutation follow-ups consume the same values. | Tested through Click across text, table and JSON, including a terminal geometry page with a signed file ID and no cursor. Empty and last pages preserve their meaning. |
| CLIENT-02 | Sprite frame output displays the backend frame index and file ID on every page. An absent identity is shown as unavailable. | Tested pages with a nonzero cursor, nonconsecutive indices and absent IDs. The values needed by setup-clips can be copied directly. |
| CLIENT-03 | Windows follow-ups quote all five single-quote characters accepted by PowerShell. POSIX retains its original shell quoting. | Real PowerShell parsing preserved the selector, smart quotes and adjacent metacharacters as one argument. CLI fixture coverage also exercises the POSIX path. |
| CLIENT-04 | Catalog inspection retrieves the registered input schema for hidden tools within the authorized tool inventory. Minimal and full discovery retain their respective visibility and grant rules. | In-process FastMCP clients exercised both protocol modes and all reviewed profiles. Inspection preserved required fields, enums and nested constraints. An unauthorized tool remained inaccessible. |
| CLIENT-05 | Documentation lookup rejects blank queries at each public search entry before making an HTTP request. | Blank and whitespace inputs caused zero requests. Valid queries continued through the controlled documentation service. |
| OPS-01 | GameObject, children and component resource callbacks borrow the selected HTTP session or authenticated stdio socket for the read. Identity checks cover warm and cold sockets, a previous legacy endpoint, changed listener metadata and indexed components. | Same-generation reads succeeded. Changing generation, port or project endpoint refused before reading the replacement. Controlled sockets and a real registry supplied the replacement events. A two-Editor physical reconnect remains unverified. |
| OPS-02 | Read-only waits normalize pre-send refusal, lost status replies and disconnects into bounded evidence of the original operation. Each result retains its kind, owned ID, dispatch state and safe observation command. | Tests exercised compilation, build, package, verification and other registered wait kinds at both boundaries. The observers never started new work. Independent review followed direct and wait-tool callers. |
| OPS-03 | Active-instance handoff passes one monotonic deadline through stdio generation capture, lock contention and the state observation. The direct capture API retains its optional default. | Production socket and handoff tests cover available, briefly busy, expired and replaced connections. A replacement received zero handoff reads. |
| OPS-04 | Capable Editors accept a session-bound job ID before admission and store its request digest and replay/eviction evidence. MCP, verification, CLI, REST and the local harness retain that ID on an uncertain start. Receipt ownership is negotiated after fingerprint admission. Legacy uncertainty and explicit pre-start refusals keep their original meaning. | Native handler/manager tests cover matching replay, conflicting reuse, foreign busy jobs, session state restoration and eviction. Both REST routes preserved the dispatched ID at their outer deadline. Click's HTTP path and the harness covered dropped replies, synchronous failure, legacy and keyed recovery. Independent re-review accepted the keyed and unkeyed paths. Physical packet loss during a native run spanning an actual Editor reload remains unverified. |
| EDIT-02 | Native normalization and public animation adapters validate nested object identity and revision aliases before mutation. Raw, receipt and batch inputs retain duplicate-key evidence until animation validation. Non-animation batch members keep their prior JSON behavior. | Unity ran both orders of conflicting clip and controller revisions, nested motion file IDs, duplicate properties containers and exact-reference controls. All 82 controller/clip cases passed. Refusals preserved controller bytes, motion, dirty state and Undo group. Click tests also exercise literal JSON duplicates. |
| EDIT-03 | Layer removal and weight writes resolve every supplied name and index against the original layers. Renderer-feature mutation also checks both selectors where supported. Single selectors keep working. | Unity exercised matching and conflicting selectors on both layer actions, reloaded the file and checked preserved siblings, order, weight and dirty state. The optional URP renderer-feature mutation was traced in code and still needs native package coverage. |

### Unity authoring and script editing

#### EDIT-01 · P1 · A narrow asset edit saves unrelated changes in the same file

**Cause and reach.** Three callers mutate or dirty an object and then save its whole asset file. A skybox call does this even for an empty property map. The ordinary ScriptableObject modify path and the previously repaired clip/controller writers protect different operations. [Skybox setter](../MCPForUnity/Editor/Tools/Graphics/SkyboxOps.cs#L135) · [Panel settings](../MCPForUnity/Editor/Tools/ManageUI.cs#L659) · [Same-type overwrite](../MCPForUnity/Editor/Tools/ManageScriptableObject.cs#L273) · [File-wide dirty check](../MCPForUnity/Editor/Helpers/AssetPathUtility.cs#L76)

| Native request | Unrequested value observed in a separately imported copy | Clean control |
| --- | --- | --- |
| `manage_render_environment.skybox_set_properties` with `properties={}` | Pending render queue 2451 replaced saved 2000. The dirty flag cleared. | Setting exposure to 0.75 retained queue 2000. |
| `manage_ui.update_panel_settings` changing reference DPI to 125 | Pending sorting order 37 replaced saved 11. The dirty flag cleared. | DPI 125 and saved order 11. |
| `manage_scriptable_object.create` overwriting the existing main object of the same type | Pending frame rate 47 replaced saved 30 on an embedded clip. The clip kept its identity and lost its dirty flag. | The main object reset and the clip retained 30. |

**Fix and close.** Compute effective changes before marking an asset or scene dirty. Guard the target file before setters or `CopySerialized`. Keep the three already-observed cases open until each preserves pending live values and saved bytes, the external dirty control survives, and an explicitly requested clean edit still round-trips. Exercise a dirty selected object and a dirty sibling where the file supports both.

#### EDIT-02 · P1 · Animation alias order decides whether a stale edit proceeds

Python validates some identity aliases. The native normalizer recursively writes both spellings into one key. A clean clip's `clip_delete_curve` accepted conflicting `expected_revision` and `expectedRevision` when the fresh value came last. The curve disappeared and the file changed. Reversing the pair preserved the curve. Fresh-only and stale-only controls behaved correctly. The compiled normalizer also collapsed contradictory nested `file_id` and `fileId` motion selectors. The resulting nested write still needs native coverage. [Public validation](../Server/src/services/tools/manage_animation.py#L96) · [Native normalization](../MCPForUnity/Editor/Tools/Animation/ManageAnimation.cs#L50) · [Revision and asset resolution](../MCPForUnity/Editor/Tools/Animation/AnimationAssetAccess.cs#L110) · [Controller motion consumer](../MCPForUnity/Editor/Tools/Animation/ControllerRoundTrip.cs#L134)

**Fix and close.** Detect conflicting aliases recursively before dispatch or mutation. Test both insertion orders for clip revisions, graph revisions and nested motion/object-reference identities. Equal aliases and single spellings must keep working. On refusal compare disk bytes, bindings and Undo state.

#### EDIT-03 · P1 · Layer index silently overrides a different layer name

Both layer removal and weight editing replace a supplied name with the indexed layer's name. Click forwarded both selectors. With layers `Base Layer, Target, Other`, index 1 plus name `Other` removed `Target` and reopened as `Base Layer, Other`. The same index plus matching name `Target` correctly removed it. The weight setter shares the selection pattern. The prior layer-save repair guarded pending edits and still passes its controls. [CLI selectors](../Server/src/cli/commands/animation.py#L939) · [Remove](../MCPForUnity/Editor/Tools/Animation/ControllerLayers.cs#L86) · [Set weight](../MCPForUnity/Editor/Tools/Animation/ControllerLayers.cs#L160)

**Fix and close.** Resolve both supplied selectors against the original layer list and require agreement. Verify removal and weight changes with matching, mismatching and single selectors. A mismatch must preserve layer order, weights, file bytes and dirty state.

#### EDIT-04 · P1 · A scene-only light probe edit accepts a persistent prefab ID

Exact-ID resolution can return a persistent GameObject to a scene writer. In Unity, `bake_set_probe_positions` changed the prefab asset's live probe from `(1,2,3)` to `(5,6,7)` and marked it dirty. Its saved bytes and scene instance stayed unchanged. With the scene instance ID the requested instance changed. The previous 32-case suite tested exact IDs of loaded scene objects. Sun selection, reflection baking and joint target resolution also reach this helper and need eligibility tests for their individual contracts. [ID resolution](../MCPForUnity/Editor/Helpers/GameObjectLookup.cs#L182) · [Graphics caller](../MCPForUnity/Editor/Tools/Graphics/GraphicsHelpers.cs#L108) · [Probe write](../MCPForUnity/Editor/Tools/Graphics/LightBakingOps.cs#L459)

**Fix and close.** Enforce each scene writer's loaded-scene and stage rules after ID lookup and before Undo or mutation. Repeat with a persistent prefab, an ordinary instance, an additive scene and eligible or ineligible preview/stage objects. Verify dirty flags, scene state and prefab bytes across each participating writer.

#### EDIT-05 · P1 · Playback selects the first AudioSource on a shared host

`manage_audio.play` and `stop` resolve a GameObject and take one component. Routing and diagnosis require exactly one AudioSource. With two stopped sources on one host, play succeeded and only the first started. With both playing, stop succeeded and only the first stopped. Routing rejected that same host. The four earlier controls, each with one source per host, passed again. [Playback dispatch](../MCPForUnity/Editor/Tools/ManageAudio.cs#L84) · [Routing selection](../MCPForUnity/Editor/Tools/AudioInspection.cs#L75) · [Earlier host controls](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/SingleObjectAudioSelectorTests.cs#L45)

**Fix and close.** Require an unambiguous source or support an explicit component selector consistently. Exercise play, play with clip assignment, stop, diagnosis and routing on one- and two-source hosts. Compare both clips and both playback states. Preserve the existing exact-host behavior.

#### EDIT-06 · P1 · An unknown physics search method becomes a name lookup

The public rigidbody adapter forwards a free string. The shared C# parser maps an unknown explicit method to `ByName`. With a uniquely named body at mass 2, `configure_rigidbody` with `by_tga` changed the mass to 7. The valid `by_name` control also changed it to 7. Valid tag, path and ID inputs selected their documented parser modes. Force and joint mutation paths also consume the shared resolver. [Public input](../Server/src/services/tools/manage_physics.py#L91) · [Method parser](../MCPForUnity/Editor/Helpers/GameObjectLookup.cs#L48) · [Rigidbody writer](../MCPForUnity/Editor/Tools/Physics/PhysicsRigidbodyOps.cs#L189)

**Fix and close.** Reject an unrecognized explicit method at mutation admission while retaining the documented omitted-method default. Run the typo, each valid method and an omitted selector through the physics family. An invalid selector must leave every candidate's state unchanged.

#### EDIT-07 · P1 · Missing LSP coordinates turn into an edit at the start of the script

Both public edit adapters synthesize zero for missing LSP fields. On `FIRST\nSECOND\nTHIRD`, replacing through line 1, character 1 with `X` while omitting the start produced a write span yielding `XECOND\nTHIRD`. Giving the intended start at line 1, character 0 yielded `FIRST\nXECOND\nTHIRD`. An empty range inserted at the beginning. A negative coordinate produced `invalid_range` with zero writes. These were real normalization and dispatch paths with a recording writer and the production span preview. [Shared normalization](../Server/src/services/tools/manage_script.py#L109) · [Structured input](../Server/src/services/script_edit_normalization.py#L47) · [Text and mixed routing](../Server/src/services/tools/script_apply_edits.py#L1691) · [Existing coordinate controls](../Server/tests/test_script_edit_contracts.py#L196)

**Fix and close.** Require both endpoints and both integer fields for an LSP range before reading the document. Test `apply_text_edits`, `script_apply_edits` and ordered/mixed batches with every missing field, explicit zeros, CRLF and UTF-16 offsets. Every incomplete range must cause zero writes and leave the original contents intact.

### Transport, operations and native jobs

#### OPS-01 · P1 · A GameObject resource can return a different Editor generation's object

Resource middleware selects an Editor session, then the resource callback resolves the project again. In a real middleware/registry test, two simulated Editor generations of the same project both had object ID 42. Replacing the first session before callback dispatch returned the second generation's named object, even for an indexed component read. Replacement during a liveness check also affected the object, children, component list and bare component read. A stable session returned the original object. The registered indexed removal refused the switch and sent zero frames. [Selection](../Server/src/transport/unity_instance_middleware.py#L1347) · [Resource readers](../Server/src/services/resources/gameobject.py#L174) · [Indexed component](../Server/src/services/resources/gameobject.py#L425) · [HTTP recovery](../Server/src/transport/plugin_hub.py#L4933)

**Fix and close.** Carry the selected session and generation through resource dispatch when the URI contains a live identity. Replace the Editor both before callback entry and during liveness checking. Every reader must request rediscovery and send zero reads to the replacement. Cover stable reads and generation-bound handles. The probe established server behavior with simulated ID reuse.

#### OPS-02 · P2 · Disconnect timing changes a read-only job observation into an unstructured failure

All six `wait_for_operation` job kinds share an identity check and a separate send. A real registry with a simulated recording job returned a terminal result on a stable connection. Disconnecting before the check returned `native_job_unchanged=true`. Disconnecting just after it raised `CommandNotDispatchedError` with zero frames. Disconnecting after the status frame returned `outcome_unknown` without the job ID. No start command was sent. Earlier receipt and stdio contention fixes covered different boundaries. [Observation send](../Server/src/services/tools/wait_for_operation.py#L150) · [Job status read](../Server/src/services/tools/wait_for_operation.py#L143) · [Missing session](../Server/src/transport/plugin_hub.py#L2078)

**Fix and close.** Convert both transport failure shapes into a bounded observation result with the original kind, job ID and a safe next read. Preserve whether a status frame was sent. Check every kind at both disconnect points and confirm that polling never starts or replays native work.

#### OPS-03 · P2 · A stdio handoff drops its observation deadline

The sessionless `set_active_instance(include_context=true)` path computes a three-second deadline and omits it from generation capture. Holding the actual connection I/O lock for 300 ms returned `selected_editor_identity_unavailable` in 104 ms with no state read. Idle and post-release controls each read the same generation once. Earlier `089d5d0cf` item 20 repaired the timed wait path. Its handoff caller still falls back to a single 100 ms attempt. [Handoff capture](../Server/src/services/tools/set_active_instance.py#L115) · [Handoff reader](../Server/src/utils/editor_handoff.py#L49) · [Generation probe](../Server/src/transport/legacy/unity_connection.py#L2389)

**Fix and close.** Pass the existing deadline through capture and observation. Verify that brief contention allows one read of the original generation, expiration is bounded, and a replacement receives zero reads. Exercise both the direct call and its handoff consumer.

#### OPS-04 · P2 · A lost Test Runner start reply leaves no owned job ID

The native Test Runner allocates its GUID after dispatch. The public response and the verification child depend on receiving it. With the same post-dispatch reply loss, build and UPM returned preallocated IDs and status actions, while `run_tests` returned the transport failure. Verification kept `job_id=null`, `settled=false`, `dispatch=unknown`. Normal acknowledgment returned the native ID. Earlier item 22 closed build and UPM admission. [Public dispatch](../Server/src/services/tools/run_tests.py#L675) · [Native allocation](../MCPForUnity/Editor/Services/TestJobManager.cs#L907) · [Verification child](../Server/src/services/verification/runner.py#L444)

**Fix and close.** On supported Editors, bind a client-allocated ID to the normalized request before launching it. Preserve that ID in observation and cancellation decisions. Verify matching replay, conflicting reuse, a lost acknowledgment among two callers, reload and history eviction. Legacy Editors must report when ownership cannot be established. A foreign busy job must survive the full sequence.

#### OPS-05 · P2 · Platform switching and settings use different build-target rules

The public tool forwards the requested subtarget. The platform-switch handler can write the global desktop preference before validating the platform/subtarget combination. Settings reads and writes derive a named build target from the group alone. With Unity boundaries substituted, `android/server` switched once and changed the desktop preference from Player to Server. Ordinary build validation rejected that pair. A Windows `defines` write for `server` selected Standalone, while build-backend selection selected Server. Player and valid Windows/server controls behaved as intended. Previous item 21 covered starts, batches, profiles and plans. [Public forwarding](../Server/src/services/tools/manage_build.py#L372) · [Platform switch](../MCPForUnity/Editor/Tools/ManageBuild.cs#L455) · [Settings](../MCPForUnity/Editor/Tools/ManageBuild.cs#L511) · [Target mapping](../MCPForUnity/Editor/Tools/Build/BuildTargetMapping.cs#L91)

**Fix and close.** Share platform/subtarget validation and named-target selection across reads, switches and writes. Verify Android/server performs zero setters and zero switches, including when Android is already active. Verify Windows Server changes preserve Player defines. Include backend, architecture and bundle ID wherever the platform supports them.

#### OPS-06 · P2 · Registry matching folds the case of the URL path

Both duplicate detection and removal compare the entire URL case-insensitively. In the production removal method with in-memory publication, requesting `/team` removed a stored `https://registry.example/Team` and wrote once. A different path wrote zero times. A differently cased hostname with exact path `/Team` removed the intended row. Earlier item 6 addressed unique, conjunctive selectors. The comparison still conflates different paths. [Add](../MCPForUnity/Editor/Tools/ManagePackages.cs#L705) · [Remove](../MCPForUnity/Editor/Tools/ManagePackages.cs#L764)

**Fix and close.** Use one component-aware registry URL comparison on add and remove. Fold scheme and hostname case and preserve path case. Include trailing-slash compatibility as a separate comparison. Verify two distinct named registries can coexist at the two paths and a single removal changes only the matching manifest row.

### Reference Graph

#### GRAPH-01 · P2 · Generic constraint applicability can select the wrong loader wrapper

With two generic overloads, Roslyn selected `Get<T>(object) where T : class` for `Get<string>("x")`. The analyzer published the asset of `Get<T>(T) where T : struct` without a diagnostic. Both selected the struct overload for `Get<int>(1)`. The stored method facts and applicability filters cannot establish this combination of constraints and conversions. Earlier item 29 corrected generic arity and proven exact ties. [Method facts](../Server/src/services/reference_graph/analysis.py#L413) · [Applicability](../Server/src/services/reference_graph/analysis.py#L2428) · [Final binding](../Server/src/services/reference_graph/analysis.py#L2697)

**Fix and close.** Preserve the needed constraints in stored facts, or report unresolved applicability until it is known. Version the persisted representation. Compare direct and wrapper results with Roslyn for both inputs, including an existing index after migration and a fresh rebuild.

#### GRAPH-02 · P2 · Inherited instance receivers can be mistaken for global wrappers

A derived script called `Api.Fetch("one")` through an inherited instance field and `global::Api.Fetch("three")` through the static wrapper. Compiled C# loaded only `three`. Inferred and configured graph wrappers recorded both keys. The analyzer correctly withheld a competing built-in `Api.Load` edge. Adding the field incrementally also failed to requeue the custom-wrapper caller. Earlier item 28 corrected inherited-member precedence in built-in loader analysis. Receiver dependencies are still recorded selectively by method name. [Fact capture](../Server/src/services/reference_graph/analysis.py#L1281) · [Receiver resolution](../Server/src/services/reference_graph/analysis.py#L2614) · [Wrapper selection](../Server/src/services/reference_graph/analysis.py#L2656)

**Fix and close.** Track receiver shadowing and its dependencies for qualified user wrappers. Add and remove the inherited field in an existing index, then rebuild from scratch. Both indexes must agree with the compiler for configured and inferred wrappers and continue to resolve the explicit global qualification.

#### GRAPH-03 · P2 · Direct configuration accepts fields that import rejects and export drops

Separate validators interpret misspelled nested fields differently. For `Loader.Choose("one","two")`, direct registration accepted `argumnt=1` and produced edge `one`. Correct `argument=1` produced `two`. An external mapping accepted `valuez` and emitted the original key, while `values` applied the requested remap. Import rejected both typos and export discarded them. Likewise, `enabld=false` activated a rule. Prior item 30 corrected the type of the correctly spelled `enabled` field. [Rule admission](../Server/src/services/reference_graph/analysis.py#L1952) · [External mappings](../Server/src/services/reference_graph/external.py#L148) · [Import and export](../Server/src/services/reference_graph/operations.py#L49) · [Saved rules](../Server/src/services/reference_graph/store.py#L1177)

**Fix and close.** Use the same field contract before direct save and import. Reject an unknown nested name before changing the revision or publishing edges. Verify persistence, graph output and export/import round trips for both adapter families, including already-saved malformed configurations.

#### GRAPH-04 · P2 · Exact-object traversal rescans every edge in the containing asset

Each visited object starts an asset-wide seek, then filters local file IDs in Python. With a missing endpoint and page limit 100, a 64-edge chain read 64 hops in one page when distributed among assets. Inside one asset it read **4,160 hops in 42 pages** for the same 65 visited objects. Single-asset lengths 16 and 32 took 272 and 1,056 decoded hops. A reachable 16-edge control found its endpoint. Prior item 41 delivered correct signed-ID paths, and this comparison measures their cost. [Seek](../Server/src/services/reference_graph/queries.py#L446) · [Object filter](../Server/src/services/reference_graph/queries.py#L487) · [Index definitions](../Server/src/services/reference_graph/store.py#L513)

**Fix and close.** Index both object coordinates for each traversal direction and separately track coarse asset-level evidence where needed. On old and new databases, measure examined rows for both layouts, directions and terminal outcomes. Require linear work on these chains, identical paths, and stable continuation replay across pages.

### Scenario and Player reports

#### REPORT-01 · P1 · Report consumers attach a child or Player result without proving its identity

Two offline paths accept a second copy of an execution result. Earlier items 26 and 27 protected retained suite children and single-Player JUnit publication. Those controls still passed.

| Path | Reproduction and impact | Passing control |
| --- | --- | --- |
| Suite JUnit, ordinary HTML and streamed HTML | Replacing the first embedded passing Editor report in a real three-child suite with a failed report from a different job produced three JUnit tests and **zero failures or errors**, alongside `iteration.failed=1` and `state_provider_error`. HTML showed a passing parent with the foreign failed child. Embedded reports skip the retained-child admission check. | The original suite had three passes. Changing just the retained child's summary job ID raised a validation error. The native writer already checks embedded identity. |
| Enclosing Player regression analysis and HTML | Pairing an admitted failed Windows Player with a saved successful report from another job correctly failed the execution gate. Both diagnostic gates still passed and published the foreign job. Swapping the pair reversed the discrepancy. These gates independently reopened `run.json`. | Matching pass/fail files retained their own identities and exit codes. The JUnit and visual paths already bind to admitted evidence. |

**Fix and close.** For suites, check all available job, definition, name and outcome fields for embedded and retained children before either exporter consumes them. Preserve documented legacy missing-field behavior. For ordinary Player regressions, pass the same admitted report or verify its digest for every derivative. Repeat matching, swapped and same-job changed-byte fixtures. All outputs must either describe the admitted job or identify unavailable evidence while retaining its original execution diagnosis. [Suite admission and JUnit](../Server/src/cli/utils/play_scenario_reports.py#L78) · [HTML](../Server/src/cli/utils/play_scenario_html.py#L322) · [Native writer](../MCPForUnity/Editor/Services/PlayScenarios/PlayScenarioSuiteStore.cs#L403) · [Regression gates](../Server/src/cli/utils/play_scenario_regression.py#L120) · [Analysis caller](../Server/src/cli/utils/play_scenario_regression.py#L246) · [HTML caller](../Server/src/cli/utils/play_scenario_regression.py#L257)

#### REPORT-02 · P2 · The soak profile charts only its final iteration

After a successful three-iteration soak the profile passes `run.json` to HTML export. That route has a single iteration. For the same completed journal the profile returned exit 0, analysis contained three outcomes, and each exported metric chart contained one sample. Exporting the directory directly yielded three samples in each chart. Earlier item 24 concerned capture-mode compatibility for soak budgets. [Regression export](../Server/src/cli/utils/play_scenario_regression.py#L257) · [Directory admission](../Server/src/cli/utils/play_scenario_html.py#L463) · [Export contract](play-scenario-regressions.md#L399)

**Fix and close.** Use the admitted soak directory for a completed profile and identify any deliberately selected single-iteration artifact. Compare all series with the journal in direct and profile exports. Include failed and incomplete soaks and preserve their execution outcomes.

#### REPORT-03 · P2 · Unknown capture provenance can produce an intermittent verdict

One finalizer checks for mixed outcomes without checking history compatibility. A retained Editor report with 99 passes and one failure returned `incomplete`, `compatible_history=false` and `intermittent=true`. The Editor all-pass control returned false for both flags. A Windows Player with known provenance and the same mixed counts correctly returned true for both. HTML displays this result. [Analyzer](../Server/src/cli/utils/play_scenario_flakiness.py#L311) · [History comparator](../Server/src/cli/utils/play_scenario_history.py#L74) · [Documented predicate](play-scenario-regressions.md#L316)

**Fix and close.** Gate the intermittent designation on compatible history and preserve observed within-run counts. Check both analyzers and the rendered result with mixed outcomes in one unknown-provenance file, matching known histories, and an all-pass control.

### Public CLI, discovery and documentation lookup

#### CLIENT-01 · P2 · Table rendering loses continuation cursors and exact Editor selectors

A general table formatter truncates nested data or identifier cells. Earlier item 33 fixed the GameObject and asset presentations. Their handle/snapshot controls still passed in text, table and JSON. Other public commands use the generic formatter. [Cell formatting](../Server/src/unity_mcp_evidence/formatting.py#L216) · [Profiler](../Server/src/cli/commands/profiler.py#L130) · [Hierarchy](../Server/src/cli/commands/scene.py#L31) · [Editor inventory](../Server/src/cli/commands/instance.py#L27) · [Status and aliases](../Server/src/cli/main.py#L232)

| Public entry | Observed table result | Working comparison |
| --- | --- | --- |
| `profiler memory-list` and `scene hierarchy`, limit 1 | The profiler's 32-character continuation disappeared. Hierarchy lost the root row and continuation `1`. | Text and JSON retained them. Feeding the full cursor back sent the expected string or integer. |
| `instance list`, `instance current`, `instances`, `status` | Two Editors named `ClientIntegrationValidationProject` with hashes sharing `01234` displayed the same partial selector. Full hashes remained in separate list columns. The nested alias/status tables lost the complete identifiers. | Text and JSON preserved the exact selectors. A short selector also fit the ordinary list table. |

**Fix and close.** Render reusable values outside truncated cells in each affected command. Copy each *displayed* cursor into a successful next-page request and each full selector into an exact Editor request. Check terminal pages, same-name Editors, aliases and all three output formats.

#### CLIENT-02 · P2 · Sprite pages display page-relative row numbers as frame identities

`sprite info` enumerates the returned slice for text display. At cursor 14, two sprites named `Actor` displayed as `[0] Actor` and `[1] Actor`. Their native frame indices were 14 and 15, with distinct signed file IDs. Table output stopped inside the first row. JSON retained the identities and the recorded `setup-clips` and `resolve-reference` follow-ups accepted them. The `089d5d0cf` item 15 fix exposed these identities in the native response. [CLI display](../Server/src/cli/commands/sprite.py#L130) · [Native slice](../MCPForUnity/Editor/Tools/Sprite2D/SpriteImportSetup.cs#L64)

**Fix and close.** Print the native frame index and full file ID for each displayed row and disclose any display cap. Verify a nonzero page containing duplicate names and a negative file ID. The values copied from each output format must address the same frame and sprite.

#### CLIENT-03 · P2 · A typographic apostrophe breaks Windows follow-up commands

The shared PowerShell formatter doubles ASCII apostrophes only. Real Click output for a paged search containing `Hero’s health` generated a continuation that PowerShell's parser rejected as unterminated. U+2018 gave the same result. A straight apostrophe and typographic double quotes round-tripped correctly. The shared formatter also serves scene and target-bound commands. [Continuation](../Server/src/cli/commands/tool.py#L213) · [Windows literal quoting](../Server/src/cli/utils/followup.py#L32)

**Fix and close.** Preserve every PowerShell single-quote delimiter as literal input. Doubling the two tested typographic characters preserved their original code points in the parsed argument. Verify exact argument round trips for U+2018, U+2019, ASCII apostrophes and Unicode paths, then use the displayed continuation to request the next page.

#### CLIENT-04 · P2 · Catalog inspection drops input constraints for hidden registered tools

Under the minimal profile, `manage_tools catalog` with tool `manage_scene` showed zero input variants for `load`. In the same client, `describe` showed six. The two other affected operations tested, `close_scene` and `set_active_scene`, showed zero versus three. Both protocol modes reproduced it. The full profile, offline CLI and successful legacy activation restored the variants. Hidden tools remained absent from `tools/list` and unavailable to `prepare`. Earlier `089d5d0cf` item 28 fixed the offline projection. The online catalog attaches a schema only to currently visible rows. [Catalog inventory](../Server/src/services/tools/manage_tools.py#L1587) · [Registered description](../Server/src/services/tools/manage_tools.py#L1134) · [Variant projection](../Server/src/services/registry/action_catalog.py#L1378)

**Fix and close.** Use the registered declaration for inspectable hidden built-ins and preserve visibility and invocation checks independently. Compare catalog, describe and listing before and after activation, for both protocols and all three operations. An unavailable tool must stay unavailable to prepare or execute.

#### CLIENT-05 · P3 · Empty lookup input can report a successful documentation search

The batch form splits and discards blank tokens after checking only whether the raw string is nonempty. The singular form preserves whitespace. With version 6000.0 and a recording HTTP adapter returning 404, missing input failed with zero fetches. A comma-and-space-only batch succeeded with total zero. A whitespace-only singular query succeeded as one miss after four fetch attempts. A real term produced a single result row. [Public lookup](../Server/src/services/tools/unity_docs.py#L1121) · [Batch aggregation](../Server/src/services/tools/unity_docs.py#L958) · [Tool contract](../website/docs/reference/tools/docs/unity_docs.md#L23)

**Fix and close.** Normalize single and batch input consistently and require at least one nonblank query before fetching. Test empty, whitespace, delimiter-only, duplicate and valid mixed batches. Empty requests must fail without network or Editor calls, and valid unique terms must each keep their result row.

### CI and release evidence

#### CI-01 · P2 · Settling Actions job metadata can invalidate an original installer report

The attempt-history checker compares a stored snapshot with a later view of those same jobs. Replaying the actual first-attempt archive from run `47248750728` verified against its original seven rows, then failed with `Retained installer attempts differ from Actions jobs` against the retry's view. Six unchanged job IDs gained later `last_started` or `last_succeeded` steps. Later API reads showed successful install steps for the four jobs with missing retry detail. The available projection did not prove full runner/timestamp identity. Subsequent fresh runs passed. [History validator](../tools/ci_archive_attempts.py#L188) · [Carry-forward proof](../tools/ci_archive_attempts.py#L285) · [Retained hosted attempts](https://github.com/ykh09242/unity-mcp/actions/runs/47248750728)

**Fix and close.** Preserve the original snapshot and allow independently corroborated, forward-only step completion on the same execution. Refresh incomplete terminal observations within a bounded window. Replay both snapshots through installer/bootstrap and publication-canary consumers. Different execution identity, contradictory results and absent artifacts from a newly executed job must still fail.

#### CI-02 · P2 · A later rerun can erase previously valid publication-time qualification

Historical lookup restricts gate jobs to the current attempt of a run. With production verification and synthetic Actions responses, a complete December 2 attempt qualified a December 3 publication. Adding a successful December 4 attempt to the same run invalidated the historical result even though the original jobs remained. Current-state checking correctly accepted the later attempt. Earlier item 35 anchored checks to the published SHA and time. It did not preserve selection of an earlier qualifying attempt. [Gate selection](../tools/check_published_upm_tag.py#L176) · [Publication cutoff](../tools/check_published_upm_tag.py#L328) · [Workflow caller](../.github/workflows/published-upm-tag.yml#L110)

**Fix and close.** For publication-time lookup, choose a successful exact-SHA gate that completed by the cutoff and prove its UPM/compile jobs through that attempt. Verify later successful and failed reruns, carried jobs, ambiguous duplicates and no successful prepublication gate. Preserve current-state checking. No affected real publication was established.

## Optional improvements

#### OPT-01 · Avoid work proportional to disabled graph rules during idle checks

The reconciler reads saved rule bodies before testing whether analysis is idle. Registration also scans other rule payloads for active-call conflicts. With 0, 100 and 1,000 disabled drafts, each operation decoded 0, 100 and 1,000 payloads in a real in-memory store. The graph result was correct. [Idle cycle](../Server/src/services/reference_graph/reconcile.py#L1309) · [Registration](../Server/src/services/reference_graph/store.py#L1172) · [Saved rule read](../Server/src/services/reference_graph/store.py#L1249)

**Proposal and acceptance.** Read the revision first and index the active-call conflict check. Measure decoded payloads with the same three fixture sizes. Idle checks and unrelated single registrations should stay flat while duplicate activation, migration and complete authored export retain their behavior.

#### OPT-02 · Show how much passed-step detail the exporter deliberately omitted

Earlier item 25 preserved outcome and identity for large runs. The exporter can also explain the evidence that the native writer deliberately trimmed. Two retained Editor reports recorded 9,852 and 9,853 passed-step details omitted. HTML rendered those same counts of `Unavailable` cells without displaying the reason. The retained Player reports kept 12,900 step identities and their JUnit output lacked an omission count. [Native counter](../MCPForUnity/Runtime/PlayScenarios/PlayScenarioPlayerFiles.cs#L81) · [JUnit evidence](../Server/src/cli/utils/play_scenario_reports.py#L26) · [HTML step rendering](../Server/src/cli/utils/play_scenario_html.py#L201) · [Suite summaries](../MCPForUnity/Editor/Services/PlayScenarios/PlayScenarioSuiteStore.cs#L23)

**Proposal and acceptance.** Carry the existing counter into HTML, JUnit and newly retained summaries. Check the two real captures, an ordinary missing observation and an older file without the counter. Preserve every step identity and the original result.

## Verification and outstanding coverage

The new Unity matrix ran on Windows with Unity 6000.0.69f1, D3D11 and a disposable project containing the unmodified package from the reviewed Git tree. Test code supplied the requests and observations. All 21 cases ran. Eight failed their intended safety assertions and the Editor exited with test-failure code 2. This counts failing cases, including three cases for EDIT-01.

| New native matrix | Passed | Failed | Evidence checked |
| --- | ---: | ---: | --- |
| Skybox, PanelSettings, same-type overwrite | 3 | 3 | Dirty object and external-only pair for each writer, live value, file bytes and independently imported value |
| Animation revisions and layer selectors | 4 | 2 | Fresh/stale singles and both alias orders, then matching/conflicting layer name and index |
| Scene probe eligibility and physics method parsing | 2 | 2 | Persistent prefab versus scene instance, unknown versus documented search method |
| Audio playback selection | 4 | 1 | Four original two-host controls plus play, stop and routing on a single two-source host |
| **Total** | **13** | **8** | **Zero skipped or inconclusive** |

For the native matrix, start with the existing file-save, animation and selector fixtures. The disposable tests supplied the dirty values, contradictory selectors and two-source host described in EDIT-01 through EDIT-06. The four two-host audio tests ran unchanged. The Editor wrote the per-case requests, state observations and assertions to NUnit XML. [File-save fixture](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/SameFileAssetSaveTests.cs#L18) · [Clip fixture](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/AnimationRoundTripTests.cs#L25) · [Layer fixture](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/ControllerLayerSaveTests.cs#L10) · [Scene selector fixture](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/SingleObjectSelectorTests.cs#L139)

The existing server documentation, script-coordinate and flakiness suites passed **194/194**. The installer-attempt and published-UPM verifier suites passed **71/71**. These 265 controls complement the new counterexamples. From `Server/`, the server selection is `python -m pytest tests/test_unity_docs.py tests/test_script_edit_contracts.py tests/test_play_scenario_flakiness.py`. From the repository root, the delivery selection is `python -m pytest tools/tests/test_ci_archive_attempts.py tools/tests/test_published_upm_tag.py`. Both used the repository's Python environment and fresh temporary directories.

| Related paths still requiring evidence | Current disposition and next check |
| --- | --- |
| Asset-file ownership | The pinned Editor tree has 67 matching lines for the direct `AssetDatabase.SaveAssetIfDirty(` spelling across 26 files. This inventory includes safe and differently owned writes. SpriteAtlas V1 configure/packable checks guard the main atlas. Exercise a writable, independently dirty embedded sibling. Blender-derived model clips and standalone material render-state have different ownership rules. Keep their current classification until supported assets show collateral persistence. [V1 writer](../MCPForUnity/Editor/Tools/SpriteAtlas/ManageSpriteAtlas.cs#L357) · [Blender caller](../MCPForUnity/Editor/Tools/Blender/BlenderBridgeTool.cs#L390) |
| Remaining selector consumers | Nine direct shared mutation-resolver call lines span six Editor files covering graphics, audio, joint, force, physics material and rigidbody. Three qualified graphics scene-resolver calls also reach the light-baking and skybox writers. The native matrix establishes the specific mutations above. Check the remaining owners with their actual scene/stage and component contracts. Typed physics first-component defaults, intentional bulk GameObject deletion and prefab duplicate-path refusal are existing controls. [Joint owner](../MCPForUnity/Editor/Tools/Physics/JointOps.cs#L53) · [Physics selector contract](../Server/src/services/tools/manage_physics.py#L173) · [Bulk deletion](../MCPForUnity/Editor/Tools/GameObjects/GameObjectDelete.cs#L19) · [Prefab path guard](../MCPForUnity/Editor/Tools/Prefabs/ManagePrefabs.cs#L1159) |
| Setup readiness after executable replacement | The launcher rechecks the verified executable. The open Setup dependencies page appears to reuse a cached result on focus and Next. Repeat the existing executable-replacement fixture with the window open and observe the indicator and actual transition. This UI outcome is unverified. [Window focus](../MCPForUnity/Editor/Windows/MCPSetupWindow.cs#L286) · [Launcher fixture](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Services/Server/ServerCommandBuilderTests.cs#L233) |
| Environment-dependent outcomes | Exercise OPS-01 across two real Editor sessions, OPS-04 through a dropped native acknowledgment, and OPS-05/06 in a disposable build/UPM project. Check GRAPH-04 on an upgraded on-disk database. Other-platform native runs, provider-version permutations, a full server suite and a published stable-tag rerun remain outside this review. |

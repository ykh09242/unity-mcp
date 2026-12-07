# Unity MCP improvement record

## Implementation of the December 7 review

**December 7, 2026 (Asia/Seoul).** Fixes for the 23 entries reviewed at `d940640a4`, FOLLOW-03 and the package refresh are on branch `claude/project-thread-8nt75d` (PR #359 to `beta`), from `8b8c162` to `d5cf385`. After each family of fixes an independent read-only reviewer checked correctness, side effects and unchanged callers sharing the same cause. Each confirmed omission was fixed in the same unit, and the table names the review follow-up commits.

**Disposition.** Python-only entries whose trigger and neighboring control passed at the public boundary are **closed**: SCRIPT-02, SCRIPT-08, INPUT-02, CLIENT-07, CLIENT-10, SETUP-04, SETUP-05 and FOLLOW-03. Every entry that changed C# is **fixed, awaiting native verification** and stays open: EDIT-10 to EDIT-14, SCRIPT-01, SCRIPT-03 to SCRIPT-07, INPUT-01, CLIENT-08, CLIENT-09, SETUP-02 and SETUP-03. Their EditMode tests were written but not run. The repository compile gate checks them on CI. MENU-01 remains unconfirmed. New follow-ups are INPUT-03, EDIT-15, SCRIPT-09, SETUP-06 and CLIENT-11.

**Environment and verification.** Linux container, Python 3.13, locked dev environment. No Unity Editor, .NET SDK, PowerShell or Docker daemon. Installing a .NET SDK to run CSharpier locally was not permitted in this session.

| Check | Result |
| --- | --- |
| Server suite `pytest tests/ -W error -n 4` on `d5cf385` | **Executed.** 18667 passed, 66 skipped. Seven errors in `test_large_result_gzip.py` need a local `dotnet`; they fail identically before these changes. |
| `tools/tests` | **Executed.** 129 failures and errors, identical before and after the dependency refresh. They need full Git history, release evidence or source pins that the shallow clone lacks. The changed suites (`test_mcp_source.py`, `test_distribution_inputs.py`, `test_bench_transport_diagnostic.py`) passed. |
| Generated references | **Executed.** `generate_docs_reference.py --check`, `generate_declared_action_contracts.py --check`, `generate_tool_capabilities.py --check` and `generate_sdk_compatibility.py` agree. |
| C# compile | **CI only.** "Compile Check (no license)" found UNT0007 (`??` on a Unity object) in `ParticleControl.cs`; fixed in `c9ec0d8`. |
| C# formatting | **CI only, failing on `c9ec0d8`.** CSharpier 1.4.1 reported nine changed C# files. It cannot run here and the job prints no diff. |
| Native EditMode and PlayMode | **Not run.** No licensed Editor. Every new C# test is unexecuted. |
| Installed-wheel SDK comparison | **Not run locally.** The `dependency-sdk-comparison` workflow runs it. `validate()` passed against synthetic arm results. |

### Fixes by family

| Item | Change and evidence | Status |
| --- | --- | --- |
| EDIT-10 / EDIT-11, first-match resolvers | VFX, ProBuilder, Animator control, clip/controller creation, component fallback, rigidbody/simulation reads and UI Toolkit attach, modify, tree and render now use `ResolveMutationTarget` or refuse unknown methods and ambiguity. `ManageVFX` refuses selector keys inside `properties`. Combine/merge refuse duplicate resolved targets. Review added simulation and reference targets and widened the scan. `test_editor_target_resolver_inventory.py` fails when an Editor file calls `FindByTarget`/`ResolveGameObject` without a classification. `69d909e`, `a167e45`, `c9ec0d8`. [Inventory](../Server/tests/test_editor_target_resolver_inventory.py) · [Particle tests](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/ParticleWriteIntegrityTests.cs) | Fixed; native unverified |
| EDIT-12, localization sibling saves | `set_string_entry` and `set_fallbacks` refuse while another object in the file is dirty, before applying and again before saving. `3ebfae0`, `5728406`. [Tests](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/LocalizationIntegrityTests.cs) | Fixed; native unverified |
| EDIT-13, shared PanelSettings render | An immediate render always restores the previous target and clears the dirty flag when the panel was clean before. The deferred warm-up path does the same. The path form renders through an unsaved `HideAndDontSave` copy of the first PanelSettings under `Assets` in ordinal order, and does not persist its target. `591f891`. [Render tests](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/UIRenderEvidenceTests.cs) | Fixed; native unverified |
| EDIT-14, re-attach defaults | Re-attach keeps the existing PanelSettings and `sort_order` unless supplied. A new component falls back deterministically to `Assets`. The response reports the actual order. `591f891`. [Attach test](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/ManageUITests.cs) | Fixed; native unverified |
| SCRIPT-01, line rule | Search, windowed reads, CLI `code search` and the brace lexer use CR, LF and CRLF only. Review extended the rule to structural inserts, overlap checks, warnings and diffs. `0b3bfcd`, `88a72a8`. [Python tests](../Server/tests/test_script_uri_identity.py) | Fixed; native unverified |
| SCRIPT-02, traversal | The shared locator refuses `..`, encoded dots, empty and non-`Assets` directories before normalizing. Zero sends for every listed form; ordinary paths still work. `8b8c162`. | Closed |
| SCRIPT-03 to SCRIPT-05 | The implicit `anchor_insert` duplicate skip was removed. Reversed ranges are refused in Python and C#. Same-position edits apply in request order. `feb2e95`, `88a72a8`. [C# contracts](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/ManageScriptTextEditContractTests.cs) | Fixed; native unverified |
| SCRIPT-06 | The brace lexer ends `//` comments at CR and LF. `0b3bfcd`. | Fixed; native unverified |
| SCRIPT-07 | Direct script writes refuse UTF-16/32 sources. Shader `update` accepts `expected_bytes_sha256` from the read. `7ef2157`. [Shader tests](../Server/tests/test_shader_boundary_regressions.py) | Fixed; native unverified |
| SCRIPT-08 | `precondition_sha256` is described as required by the Editor. `7ef2157`. | Closed |
| INPUT-01 | `name` used as the target alias is removed before planning. Conflicting `name` and `new_name` return `conflicting_rename` before target resolution. `8f6895f`, `9cc7335`. [Modify tests](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/ManageGameObjectModifyTests.cs) | Fixed; native unverified |
| INPUT-02 | Python adapters refuse every listed ignored input, plus the review's additions: component index/instance on add, `properties` on remove, the full set of duplicate-ignored fields, `offset` on modify and `name`/`path` on `get_hierarchy`. The `preview_structure` `undo_name` forwarding was reverted because the Editor ignores it there. `8f6895f`, `9cc7335`. [Outgoing-request tests](../Server/tests/test_ignored_inputs_refused.py) | Closed (other tools: INPUT-03) |
| CLIENT-07 | Text and table output render every row when a continuation is printed. Nested, offset and `has_more` continuations are detected up to three levels deep. The scene hierarchy no longer prints a second table. `6fbbe10`, `8498979`. [CLI tests](../Server/tests/test_cli_table_rendering.py) | Closed |
| CLIENT-08 | Counted reads keep the newest matches in chronological order; paged `total` is described as a lower bound. `e1a9e70`, `8498979`. [Projection test](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/ConsoleProjectionTests.cs) | Fixed; native unverified |
| CLIENT-09 | `LocalHttpAuth.EscapePowerShellSingleQuoted` doubles U+0027 and U+2018–U+201B and serves both builders. `test_powershell_quote_escaping_inventory.py` fails on a new builder that escapes only the ASCII quote. `db6ffc7`. | Fixed; native unverified |
| CLIENT-10 | `manage_profiler targets` allows 256 in the schema; the UI hash limit says 8 MiB. Tested through the FastMCP schema. `1d7dd61`. [Bounds test](../Server/tests/test_published_bounds_match_editor.py) | Closed |
| SETUP-02 | Codex Configure replaces only the owned entry, keeps comments, BOM and line endings, and skips unchanged writes. An inline entry is normalized instead of throwing. `313ae4f`, `d6a8622`. [Codex tests](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Helpers/CodexConfigHelperTests.cs) | Fixed; native unverified |
| SETUP-03 | JSON, Codex, OpenCode and Claude CLI status compare the generated startup profile and report a mismatch. `313ae4f`, `d6a8622`. | Fixed; native unverified |
| SETUP-04 | `mcp_source.py` reads `utf-8-sig`, writes atomically and keeps file permissions. `scene_edits.py` reads BOM files. `ef44aca`, `d6a8622`. [Tests](../tools/tests/test_mcp_source.py) | Closed |
| SETUP-05 | Compose publishes on `127.0.0.1` and mounts the token directory. A distribution test asserts the host address. `ef44aca`. Running the container was not possible. | Closed |
| FOLLOW-03 | HTTP auto-selection failures are logged as HTTP outcomes. `1d7dd61`. [Transport test](../Server/tests/test_transport_characterization.py) | Closed |

### Package refresh

The release notes of every updated Python package, FastMCP and the held Unity packages were reviewed. Details are in the [December 7 dependency review](development/dependency-refresh-2026-12-07.md).

- **Python lock.** 16 packages moved; floors rose for httpx, uvicorn, regex and pylint. `e295d69`.
- **FastMCP 4.2.7.** Adopted with the SDK manifest, the transport benchmark allow-list and the installed-wheel comparison (previous arm 4.2.6). The new `http_app(max_request_body_size=...)` argument is forwarded by the project override. A regression shows the outer ingress refuses a body over a smaller configured ceiling without reading it. `d5cf385`.
- **Held.** Unity Test Framework 1.5+ and Editor Coroutines 1.1.0 need a newer Editor than the 2021.3 floor. Advancing the launcher source pin needs a merged server commit.

### New follow-ups

- **INPUT-03 · P3.** Other tools still accept ignored inputs: texture modify/gradient/noise fields, `screenshot_multiview` batch and non-capture fields, asset search with both `asset_type` and `filter_type`, and physics `apply_force` explosion fields with a normal force. The INPUT-02 refusals live in Python adapters, so `batch_execute` and raw routes still accept the ignored keys.
- **EDIT-15 · P3.** `VfxGraphAssets.FindTemplate` uses `guids[0]` and unsorted files. Template selection depends on database order.
- **SCRIPT-09 · P3.** Structural `apply_structure` with a `preview_id` sends the default undo name instead of the preview's. The CLI shader command has no `expected_bytes_sha256`. `re.MULTILINE` anchors do not match after CR-only line ends.
- **SETUP-06 · P3.** `HttpEndpointUtility` does not handle `UnauthorizedAccessException` for a root-owned token from the container. `tools/unity_windows_ci.py` still escapes only the ASCII quote. `ManagePackages` drops a manifest BOM on rewrite. The Tommy dotted-key snapshot in `ClientConfigurationChangeService` is unchanged. A global client config shared by projects using different profiles reports a mismatch in one of them.
- **CLIENT-11 · P3.** A render's cached RenderTexture asset under `Assets/UI` stays for up to 60 idle seconds after a deferred render, and an immediate render can return stale pixels before the panel repaints.

### Deliberate differences and behavior changes

- Direct edits keep dropping a UTF-8 BOM; they now refuse UTF-16/32 instead of converting.
- The Roslyn line rule and the CLI non-`Assets` locator keep their separate contracts.
- `by_tag`, `by_layer` and `by_component` mutation targets now refuse ambiguity. A Prefab Stage refuses main-scene `by_id` targets. DontDestroyOnLoad targets are not verified.
- A hand-written JSON entry with `args` but no `command` now reports a profile mismatch.

## Review at `d940640a4`

**December 7, 2026 (Asia/Seoul).** Reviewed revision `d940640a43086fb61fc1377b83744f59517c4bd8` on branch `claude/project-thread-8nt75d`, identical in content to `origin/beta`. The previous record entry was written at this same revision, so no product code changed since the December 4 implementation. This pass therefore started from the items that record left open (FOLLOW-03, the coverage gaps and OPT-01/OPT-02) and then reviewed areas that no earlier pass had named: HTTP security, UI tooling, optional-package authoring writers, script and file tools, Python/C# parameter parity and paging, client configuration and packaging, and asset generation, Blender, profiler and menu execution.

**Disposition.** FOLLOW-03 is still open and reproduced. Seven read-only reviewers reported 26 candidate defects. After reconciliation by cause there are 23 new confirmed entries (5 P1, 10 P2, 8 P3), one unconfirmed entry needing a native check and eight new optional proposals. No authentication, authorization or download-security gap was found. The largest family is one already recorded: writers that resolve their target with the legacy first-match resolver instead of the shared mutation resolver introduced for EDIT-04/EDIT-06.

### Scope and evidence

| Area | What this review exercised | Limits |
| --- | --- | --- |
| HTTP security and routing | Real `create_mcp_server(...)`/`http_app()` under Starlette's TestClient: 16 method/path pairs without and with a wrong token, Origin and `Sec-Fetch-Site`, duplicate token header, foreign Host, `text/plain` POST and four WebSocket handshakes. Production auto-selection with recording backends. Existing auth, admission and hosted-scoping suites **599 passed, 4 skipped**. | No new multi-user hosted probe; hosted isolation rests on code reading and those suites. Legacy stdio bridge authentication was only skimmed. |
| UI tooling | Fake-send capture of `manage_ui`, `manage_ugui` and `capture_ui_snapshot` requests. UI suites **628 passed, 14 skipped**. Static trace of `ManageUI.cs`, `ManageUGUI.cs`, `UISourcePatch`, `CaptureUISnapshot`. | UI inventory paging internals, UGUI diagnostic actions and compound-control transactions were not traced natively. |
| Optional-package authoring | Save-call inventory of 91 sites across terrain, navigation, timeline, VFX, ProBuilder, localization, input, input actions, netcode, addressables, sprite, texture, shader and ScriptableObject. Fake-send `manage_vfx` probe and a Python-to-C# key scan. 14 suites **288/288**. | Static C# trace only. Prefab-asset `activeInHierarchy` on the by-ID route and ProBuilder `CombineMeshes` with duplicate input are unverified. |
| Script and file tools | Real `_split_uri`, `apply_text_edits`, `script_apply_edits`, `delete_script`, `find_in_file`, `_script_lines_and_starts` and `_preview_text_spans` with recording sends. 8 suites **307/307**. | CLI script edit path, change-set apply/recover and `manage_script_quality` internals were not traced in depth. |
| Parity and paging | Fake-send capture for 15 core tools and the real Click CLI with 120-row fake sources. 18 suites **435/435**. Static trace of every pagination implementation for these tools. | Not every `manage_editor`/`manage_camera` C# reader; scoped `find_gameobjects` cursor resume. |
| Client configuration and packaging | `mcp_source.py` against temporary manifests; simulated PowerShell single-quote scanning of the C# command builders; packaging suites **335 passed, 8 skipped**. 29 failures and 25 errors were all `Required local Git object/path unavailable` from the shallow clone, not product behavior. | No .NET, PowerShell or Docker daemon. `SkillSyncService` and the Roslyn installer were only skimmed. |
| Asset generation, Blender, profiler, menu | FastMCP schema and call probe for `manage_profiler`; 432/432 related tests. Static trace of the download policy, transport, provider host pinning, recording paths and snapshot paging. | No native snapshot parsing, Mono TLS, glTF/ZIP extraction or Blender socket. |

**Environment.** Linux container, Python 3.13 with the locked dev environment. No Unity Editor, .NET SDK, PowerShell or Docker daemon. Every C# observation in this section is a static trace unless an entry states otherwise. Python observations come from production functions called with controlled inputs. The probe scripts are kept outside the repository under `/tmp/review/<area>/` in the review session.

### Selection: legacy first-match resolvers on write paths

#### EDIT-10 · P1 · VFX, ProBuilder, Animation control, component and rigidbody paths still use the first-match resolver

- **Cause.** `ObjectResolver.ResolveGameObject` and `GameObjectLookup.FindByTarget` map an unknown search method to `by_name`, take the first of `SearchGameObjects(..., maxResults: 1)` and, for an object target such as `{"find": "Assets/..."}`, load a persistent asset. The EDIT-04/EDIT-06 fix added `ResolveMutationTarget`, which refuses unknown methods, ambiguity and persistent or preview objects, but these callers never adopted it.
- **Trigger.** Two scene objects named `Cube`; `manage_probuilder delete_faces target="Cube"` edits whichever is found first. `combine_meshes`/`merge_objects` with `["Wall","Wall"]` resolves both entries to the same object and still reports two. `manage_vfx` flattens `properties` into top-level parameters, so `properties={"target":{"find":"Assets/Prefabs/Fx.prefab"}}` reaches the persistent prefab and `properties={"search_method":"by_tga"}` becomes a name lookup, bypassing the typed Python parameters. The fake-send probe showed both payloads forwarded unchanged.
- **Impact.** Unintended edits to a different scene object or to a prefab asset that is later saved with the project.
- **Locations.** [ManageVfxCommon.cs](../MCPForUnity/Editor/Tools/Vfx/ManageVfxCommon.cs#L37) (every particle, line, trail and VisualEffect writer) · [ManageVFX.cs normalization](../MCPForUnity/Editor/Tools/Vfx/ManageVFX.cs#L136) · [ManageProBuilder.cs](../MCPForUnity/Editor/Tools/ProBuilder/ManageProBuilder.cs#L376) plus lines 1668 and 1881 · [AnimatorControl.cs](../MCPForUnity/Editor/Tools/Animation/AnimatorControl.cs#L52) (five writers) · `ClipCreate.cs:354`, `ControllerCreate.cs:513`, `ClipPresets.cs:64`, `ClipRoundTrip.cs:56` · [ManageComponents.cs fallback `FindTarget`](../MCPForUnity/Editor/Tools/ManageComponents.cs#L661) · [PhysicsRigidbodyOps.cs read `FindTarget`](../MCPForUnity/Editor/Tools/Physics/PhysicsRigidbodyOps.cs#L215) · `PhysicsSimulationOps.cs:199`.
- **Different contracts.** Terrain restricts the method, requires a string target and a loaded scene, and binds writes to a revision containing the object IDs. Navigation, Input, Timeline and SpriteFullSetup use exact IDs or refuse ambiguity. `AnimatorRead`, `PhysicsValidationOps` and the rigidbody/simulation read paths are reads; their first-match result can still report a different object than a later write and must at least refuse unknown methods.
- **Fix.** Route every writer listed above through `ResolveMutationTarget`. Make the reads refuse unknown methods and ambiguity. In `ManageVFX`, refuse selector keys inside `properties`. Refuse duplicate resolved targets in combine/merge.
- **Verification.** Native EditMode matrix: two same-name objects, an unknown method, an object-form prefab target and a selector inside `properties` refuse with no changed candidate and unchanged prefab bytes; unique-name and exact-ID controls still succeed. Python tests for the selector-in-properties refusal.
- **Done when.** No remaining Editor write path calls `FindByTarget`/`ResolveGameObject` without an ambiguity and eligibility check, checked by a repository scan that is part of the tests.

#### EDIT-11 · P2 · UI Toolkit attach and element edits pick the first GameObject with the requested name

- **Cause.** `attach_ui_document` resolves `{"find": target}` through `ObjectResolver`, while `detach_ui_document` uses `ResolveMutationTarget`. `modify_visual_element`, `get_visual_tree` and `render_ui` share the first-match lookup.
- **Trigger.** Two GameObjects named `HUD`; attach by name adds a UIDocument to the first, while detach with the same input is refused as ambiguous.
- **Locations.** [ManageUI.cs](../MCPForUnity/Editor/Tools/ManageUI.cs#L511) and lines 1015, 1946, 2524.
- **Fix, verification, done.** Same cause and closure as EDIT-10. Duplicate-name attach is refused, attach by instance ID succeeds and the other object is unchanged.

### Persistence: writes that change or save state the caller did not select

#### EDIT-12 · P1 · Localization string and fallback edits save dirty sibling subassets

- **Cause.** `Persist` calls `SetDirty(asset)` then `SaveAssetIfDirty(asset)`, which serializes the whole file. The pre-checks only inspect the table/locale and its shared table, and the revision hashes the main object. `set_asset_entry` in the same tool already refuses dirty siblings through `HasDirtySibling`.
- **Trigger.** A StringTable or Locale file containing a subasset with unsaved edits; `set_string_entry` or `set_fallbacks` with a fresh revision writes the sibling's pending edit too. This is the EDIT-01 shape in a writer that review did not reach.
- **Locations.** [ManageLocalization.cs Persist](../MCPForUnity/Editor/Tools/Localization/ManageLocalization.cs#L891) and its rollback save · [Guarded sibling action](../MCPForUnity/Editor/Tools/Localization/LocalizationAssetEdits.cs#L75).
- **Fix.** Refuse before `apply()` when any object at the path other than the target is dirty, using `AssetPathUtility.PendingAssetEdits`; recheck before the save and in the rollback save.
- **Verification and done.** Mirror the existing asset-entry sibling tests for both actions: refusal with unchanged bytes and a still-dirty sibling, then success after an explicit save, and a clean control.

#### EDIT-13 · P1 · Edit-mode `render_ui` retargets a shared PanelSettings asset and creates a project RenderTexture

- **Cause.** The render path creates `Assets/UI/RT_MCP_UI_Render_<id>.renderTexture` and assigns it to the panel's real PanelSettings asset. On success the binding is kept as a warm cache and only restored after 60 idle seconds, on detach or on domain reload. The path-only form borrows `FindAssets("t:PanelSettings")[0]` rather than a temporary PanelSettings.
- **Trigger and impact.** During that window every document using the PanelSettings draws off-screen, any save including the one in `BuildRunner.SaveBeforeBuild` persists the RenderTexture reference, the dirty PanelSettings makes `update_panel_settings` refuse, and the path form can capture unrelated live UI in the verification image.
- **Locations.** [ManageUI.cs render binding](../MCPForUnity/Editor/Tools/ManageUI.cs#L2090), keep-warm decision at lines 2246 and 2257, path form at 2019.
- **Fix.** In Edit mode use a non-persistent RenderTexture and restore the previous `targetTexture` and dirty state immediately after readback; never borrow a project PanelSettings for the path form.
- **Verification and done.** Native test with a second document on the same PanelSettings: after the call `targetTexture` is restored, the asset is not dirty, no `.renderTexture` exists under `Assets/UI` and saving leaves the file bytes unchanged.

#### EDIT-14 · P2 · Re-attaching a UIDocument replaces its PanelSettings and resets its sort order

- **Cause.** `sort_order` defaults to 0 and an omitted `panel_settings` becomes the first PanelSettings found in the project, and `Configure` writes both onto an existing UIDocument.
- **Trigger.** A document with PanelSettings `GamePanel` and order 5 is re-attached with only a new `source_asset`; both values change and are saved with the scene. The parameter description says a default is created when omitted, which does not match.
- **Locations.** [ManageUI.cs](../MCPForUnity/Editor/Tools/ManageUI.cs#L528) lines 528–568 · [UIComponentAdapter.cs](../MCPForUnity/Editor/Helpers/UIComponentAdapter.cs#L83) · [Python description](../Server/src/services/tools/manage_ui.py#L226).
- **Fix.** Keep the current values on an existing component unless supplied; choose a fallback only for a new component, deterministically from `Assets/`.
- **Verification and done.** Native re-attach test with two PanelSettings assets preserves both values; a new component still receives a PanelSettings.

### Script coordinates and locators

#### SCRIPT-01 · P1 · Search and read windows count lines differently from edits

- **Cause.** Edits count only CR, LF and CRLF. `find_in_file`, CLI `code search` and windowed reads use Python `splitlines` breaks (`\v`, `\f`, `\x1c`–`\x1e`, U+0085, U+2028, U+2029). The brace lexer counts only LF.
- **Trigger.** A form feed and a U+2028 before the target. `find_in_file` reported line 7 for `int target = 2;`; replacing line 7 overwrote `int keepB = 8;`. The precondition hash still matched because the file had not changed.
- **Locations.** [source_lines.py](../Server/src/utils/source_lines.py#L23) · [ManageScript.cs ReadScriptWindow](../MCPForUnity/Editor/Tools/ManageScript.cs#L584) · edit side `ManageScript.cs:1560` and [manage_script.py](../Server/src/services/tools/manage_script.py#L58).
- **Fix.** One public line rule, CR/LF/CRLF, for search, windows, edits and hints.
- **Verification and done.** A fixture per separator shows the reported line and the edited text agree in search, windowed read and edit, with no change to other lines.

#### SCRIPT-02 · P1 · `..` in a script URI is normalized away and the edit is re-rooted

- **Cause.** `_split_uri` applies `posixpath.normpath` before any containment check. `Assets/Scripts/../../Foo.cs` becomes an empty directory, which the Editor maps to `Assets/Scripts`; `Assets/Editor/../../ProjectSettings/Foo.cs` becomes `Assets/ProjectSettings/Foo.cs`.
- **Evidence.** `apply_text_edits` and `script_apply_edits` sent preview and mutation for both inputs; `delete_script` refused with `path_outside_assets`. `get_sha` and `find_in_file` share the locator.
- **Locations.** [manage_script.py `_split_uri`](../Server/src/services/tools/manage_script.py#L202) and callers at lines 278, 1126 · [script_apply_edits.py](../Server/src/services/tools/script_apply_edits.py#L874) · [find_in_file.py](../Server/src/services/tools/find_in_file.py#L70).
- **Fix.** Refuse `..`, empty and non-`Assets` relative directories in the shared locator before normalization.
- **Verification and done.** All script locator tools make zero sends for `Assets/../X.cs`, `Assets/A/../../PS/X.cs` and `%2e%2e` forms; ordinary `Assets/` paths still work.

#### SCRIPT-03 · P2 · `anchor_insert` silently skips text that already occurs in the class

- **Cause.** The insert is skipped when its text appears anywhere in the class, with no report; a lone skip returns success with "No-op". [ManageScript.cs](../MCPForUnity/Editor/Tools/ManageScript.cs#L2700).
- **Fix and done.** Remove the implicit skip so the insert is applied as requested; a test inserting a line identical to a sibling method's line shows it inserted.

#### SCRIPT-04 · P2 · A reversed range is swapped on direct paths but refused on preview and ordered paths

- **Cause.** C# `ApplyTextEdits` swaps an end before start; Python's direct paths forward it, while `_preview_text_spans` and ordered preparation refuse it. Probe: `5:1`–`3:1` reached the writer with success.
- **Fix and done.** Refuse reversed ranges in Python before reading and in C#; zero writes on both tools with and without preview.

#### SCRIPT-05 · P2 · Inserts at the same position are applied in reverse request order

- **Cause.** Spans are sorted by start descending with a stable sort, so later equal-start inserts land first; two `append` edits `first`, `second` produce `second\nfirst\n`. `[insert, replace]` at the same start is refused while `[replace, insert]` succeeds.
- **Locations.** `ManageScript.cs:853`, [script_apply_edits.py](../Server/src/services/tools/script_apply_edits.py#L711).
- **Fix and done.** Break ties by descending request index so the final text follows request order; tests for append, prepend and same-point ranges on both tools.

#### SCRIPT-06 · P3 · The brace lexer ends `//` comments only at LF

- **Cause.** In a CR-only file a `}` after a comment is treated as commented out, so valid edits are refused as `unbalanced_braces`. `ManageScript.cs:1671`.
- **Fix and done.** Treat CR and the C# line terminators as line ends; a CR-only fixture edits successfully.

#### SCRIPT-07 · P3 · Direct writes change encoding without saying so, and shader `update` has no caller precondition

- **Cause.** `WriteScriptFile` writes UTF-8 without BOM, converting UTF-16/32 sources; ordered and change-set edits refuse UTF-16. `ManageShader.UpdateShader` replaces the file using only a digest taken inside the call.
- **Fix and done.** Refuse non-UTF-8 sources on direct script writes as the ordered path does, and accept an optional caller digest for shader `update`; tests cover both refusals and the unchanged UTF-8 control.

#### SCRIPT-08 · P3 · `apply_text_edits` presents `precondition_sha256` as optional

- **Cause.** The Editor refuses every call without it (`ManageScript.cs:757`). The Python annotation and description should state that it is required and obtained with `get_sha`.

### Inputs accepted but not applied

#### INPUT-01 · P2 · `manage_gameobject modify` ignores `new_name` when `name` is the target alias

- **Cause.** `name` is copied into `target`, and the rename then uses `name ?? new_name`, so `name="Player", new_name="Hero"` renames nothing and reports success. [GameObjectModify.cs](../MCPForUnity/Editor/Tools/GameObjects/GameObjectModify.cs#L62) · [ManageGameObject.cs](../MCPForUnity/Editor/Tools/GameObjects/ManageGameObject.cs#L85).
- **Fix and done.** When `name` served as the target alias it is not a rename; conflicting `name` and `new_name` with an explicit target are refused. Native and Python tests for both shapes.

#### INPUT-02 · P3 · Several actions forward inputs that the Editor ignores

- **Cases.** `manage_components add` drops `property`/`value`; `manage_material set_renderer_color` ignores `property`; legacy `duplicate` ignores `space`, `rotation`, `scale` and `sibling_index`; `manage_scene get_hierarchy` ignores `scene_name`/`scene_path`; `manage_scene_edits preview_structure` never sends `undo_name`.
- **Fix and done.** Each Python adapter refuses inputs the action does not consume, or maps them where the Editor has a field; outgoing-request tests per case.

### Public client output

#### CLIENT-07 · P2 · Human-readable CLI pages print a cursor past rows they did not display

- **Cause.** The shared text renderer shows the first and last five list rows and table cells are truncated, while `gameobject find`, `scene hierarchy` text mode, `prefab hierarchy` and `asset search` still print the native continuation. Following it skipped IDs 5–44 in text and 4–49 in table for a 50-row page.
- **Earlier passing case.** CLIENT-01's hierarchy control exercised the table loop in `scene.py`, which prints every row. Text mode and the other commands were not exercised; JSON is unaffected.
- **Fix and done.** Render every row identifier when a continuation is printed; a real Click client following the displayed cursor visits every row in text and table.

#### CLIENT-08 · P2 · `read_console` returns the oldest matches while documenting the most recent

- **Cause.** The scan walks oldest first and stops at `count`; the description says "10 most recent entries". Paging `total` stops counting one row past the page. [ReadConsole.cs](../MCPForUnity/Editor/Tools/ReadConsole.cs#L407).
- **Fix and done.** Return the last `count` matches in chronological order for non-paged reads and describe `total` as a lower bound; native test logging more than `count` entries includes the newest.

#### CLIENT-09 · P2 · The C# PowerShell builders escape only the ASCII apostrophe

- **Cause.** CLIENT-03 fixed Python follow-up commands. `LocalHttpAuth.BuildCommand` and `UvInstaller.BuildInstallCommand` still double only `'`, while PowerShell also closes single quotes at U+2018–U+201B. A profile path such as `C:\Users\O’Brien` breaks the generated token helper on every connection, and status still shows Configured.
- **Locations.** [LocalHttpAuth.cs](../MCPForUnity/Editor/Helpers/LocalHttpAuth.cs#L29) · [UvInstaller.cs](../MCPForUnity/Editor/Dependencies/UvInstaller.cs#L46) · [Python fix](../Server/src/cli/utils/followup.py#L11).
- **Fix and done.** One C# helper doubling all five quote characters, used by both builders; EditMode tests with each character.

#### CLIENT-10 · P3 · Published bounds and descriptions disagree with the Editor

- **Cases.** `manage_profiler targets` has `maxItems: 32` in the MCP schema while the validator and Editor accept 256; 33 and 256 targets were refused by schema with nothing sent. The existing test called the coroutine directly, bypassing the schema. `manage_ui expected_source_hash` says 1 MiB; the Editor limit is 8 MiB.
- **Fix and done.** Align to the Editor bounds and test through the FastMCP schema.

### Setup and packaging

#### SETUP-02 · P2 · Codex Configure rewrites the whole `config.toml` and drops comments

- **Cause.** Configure and automatic refresh parse the file with Tommy and write the whole tree, losing inline, array and trailing comments and reformatting other entries; the Preview and Unregister paths already replace only the owned entry. [CodexConfigHelper.cs](../MCPForUnity/Editor/Helpers/CodexConfigHelper.cs#L93) · [McpConfigurationHelper.cs](../MCPForUnity/Editor/Helpers/McpConfigurationHelper.cs#L186).
- **Fix and done.** Build the new text with `ReplaceOwnedEntry` and skip unchanged writes; an EditMode fixture with comments, CRLF and BOM keeps the bytes outside the owned entry and a second Configure is byte-identical.

#### SETUP-03 · P3 · Stdio status ignores the startup tool profile

- **Cause.** JSON and Codex status compare only the `--from` source, so a changed tool profile still shows Configured. `JsonFileMcpConfigurator.cs:155`, `CodexMcpConfigurator.cs:118`.
- **Fix and done.** Compare the generated profile arguments as well and report a mismatch.

#### SETUP-04 · P3 · `mcp_source.py` fails on a manifest with a UTF-8 BOM

- **Cause.** The manifest is read with `utf-8` while `package.json` uses `utf-8-sig`; a BOM manifest raises an uncaught `JSONDecodeError`. [mcp_source.py](../mcp_source.py#L91).
- **Fix and done.** Read with `utf-8-sig` and write atomically; BOM case in `tools/tests/test_mcp_source.py`.

#### SETUP-05 · P3 · Local `docker-compose.yml` publishes on all host interfaces and cannot share its token

- **Cause.** `"8080:8080"` binds every host interface and the per-launch token stays inside the container, contradicting the Dockerfile guidance to publish only to `127.0.0.1` and supply the token.
- **Fix and done.** Publish `127.0.0.1:8080:8080` and mount the token directory; a test asserts the host address.

### Carried-forward and unconfirmed

- **FOLLOW-03 remains open.** Production `_maybe_autoselect_instance` with a recording hub and stdio pool logged "falling back to stdio" for both `ConnectionError` and `RuntimeError` with one HTTP read and zero stdio reads. Successful HTTP selection and the genuine stdio error were correct controls.
- **MENU-01 · unconfirmed.** `ExecuteMenuItem` blocks only `File/Quit`. If the Windows Editor exposes quit as `File/Exit`, it bypasses the documented block. Needs an inspect call on a Windows Editor; consent is already required.
- **Earlier open coverage.** The physical and platform rows in [verification and coverage left open](#verification-and-coverage-left-open) are unchanged by this pass.

### Optional proposals

- **OPT-03 · dead code.** `ImportModelFile.StageUnderAssets` and its sanitizer, the test-only `_apply_edits_locally` (which defaults missing range fields), and the unused `TerminalLauncher` wrapper have no production callers.
- **OPT-04 · snapshot diagnostics.** `capture_ui_snapshot` replaces native ambiguity and not-found messages with a generic failure.
- **OPT-05 · UGUI hierarchy paging.** `get_hierarchy` reports `truncated` without a cursor.
- **OPT-06 · model catalog paging.** `ListModels` pages by offset while a refresh can replace the catalog.
- **OPT-07 · C# regex budget.** Structural anchors have a per-call 2 s timeout but no total budget.
- **OPT-08 · local token discovery.** The Python reader skips the token for bind-all hosts while the Editor reads it; the existing auth directory's mode is not tightened.
- **OPT-09 · VFX create on an inactive namesake.** `particle_create` creates a duplicate root when an inactive object has the name.
- **OPT-10 · unreachable recording budget.** `MAX_PIXEL_FRAMES` cannot be reached under the other limits.
- **OPT-01, OPT-02 and the GRAPH-04 timing proposal** remain as recorded below.

### Candidates rejected in this pass

Every local route returns 401 without a valid token and the plugin WebSocket closes with 1008; comparisons use `compare_digest`; Origin and `Sec-Fetch-Site` are refused; hosted sessions, catalogs and graph facades are scoped by the authenticated lease; no selection is keyed by `client_id`; Editor consent is checked on all three dispatch paths and for batch members. Asset downloads enforce HTTPS host allowlists, per-hop redirect validation, private-address blocking, DNS pinning and size limits. UXML/USS writes are atomic and contained. Timeline, ScriptableObject, Addressables, sprite and texture saves are guarded. Python and C# parameter keys match for every tool examined. Script writes cannot escape `Assets/` and stale edits are refused by digest. The pagination implementations for legacy find, scene and prefab hierarchy, overrides, serialized inspection, components, snapshots and frame debugger are consistent.

## Implementation of the December 4 review

The 25 entries reviewed at `32b8eb581` have fixes on `beta`. The entries below cover the reproduced triggers and corrections found by independent reviewers who inspected both the fixes and related unchanged callers. Each row identifies the evidence for its tested variants. The coverage limits at the end remain open. The original findings and earlier passing controls are retained under [review at `32b8eb581`](#review-at-32b8eb581).

### Unity authoring, build and Setup

| Entry | Corrected paths and acceptance evidence |
| --- | --- |
| EDIT-02 / EDIT-03, action and target selection | Compare flat, nested and explicit action, target object, search method, layer index/name, paths and revisions before applying defaults. CLI raw, receipt, batch, SDK and native handlers preserve consistent values, including case-equivalent actions and integer-equivalent layer selectors. Runtime setters keep the guarded action when an equal nested action is present. Conflicting layer requests keep controller bytes and dirty flags. Both orders of a conflicting scene assignment left both Animators untouched and the preceding Undo entry on top. `fcbde293f`, `2ddc166c3`. [Controller regression](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/ControllerLayerSaveTests.cs) |
| EDIT-02, competing command lists | Preserve duplicate-key evidence until the command and its members are identified. CLI raw and receipt, both REST decoders, native stdio and WebSocket execution inspect animation-bearing requests. A competing list containing an animation first, last or in both positions is refused. The one-list and unrelated-member contracts have passing controls. `fcbde293f`. [Wire tests](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Services/TransportJsonTests.cs) · [CLI tests](../Server/tests/test_cli_animation_nested_properties.py) |
| EDIT-09, URP feature identity | Remove, configure and toggle prefer a unique display name across the whole list. Type fallback requires a unique candidate and any index must agree. Tests reverse feature order and check persisted values/references. Re-review also found that configure/toggle could dirty a feature stored by a different renderer and save the referring asset. Both now save the feature's actual owner, checked by reimport. `5088b4d56`. [URP regression](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/RendererFeatureCreationIntegrityTests.cs) |
| EDIT-01, URP no-write configuration | Determine whether any serialized property will be applied before invoking the dirty-file guard. Clean and dirty files return the existing empty/unsupported-property results. Real writes still require an eligible file and respect sibling dirty objects. Structural add/remove owns the list in the renderer asset. `5088b4d56`. [Feature operations](../MCPForUnity/Editor/Tools/Graphics/RendererFeatureOps.cs) |
| EDIT-08, physics material combine mode | Create and configure validate both combine modes before creating folders or applying mixed property changes. Named and defined numeric inputs, including integral JSON floats, retain their Unity values. Undefined numbers, compound names and invalid values leave the destination or the existing bytes intact. The corrected create can reuse the same path. Two-dimensional materials retain their own contract. `aaf86a7aa`. [Material regression](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/PhysicsMaterialIntegrityTests.cs) |
| FOLLOW-01, physics scalar refusals | Explosion force/radius/modifier, both simulation dimensions and nested material setters return field errors for invalid input before simulation, setters or saves. Re-review extended the same check to malformed step counts. Native numeric strings, omitted optional values, the step-count clamp and stricter typed SDK inputs retain their existing behavior. The native suites check positions, modes, material bytes and unexpected Unity logs. `aaf86a7aa`. [Simulation tests](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/PhysicsSettingsSimulationIntegrityTests.cs) · [Force tests](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/PhysicsForceContractTests.cs) |
| OPS-05, guarded build plan | Capture the subtarget for the active target group. An Android plan survived changing the inactive Standalone preference and was accepted by the scheduling boundary exactly once. Changing its actual output made the original hash stale. Plan capture stayed read-only. The test scheduler records admission without starting a build. `870e9b576`. [Build plan tests](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/BuildPlanIntegrityTests.cs) |
| SETUP-01, dependency readiness | The detector records the identity of the executable it checked. Setup compares it on handoff, focus and Next, shares an ongoing recheck and handles an unproven handoff. An unchanged executable advances. A replaced or deleted executable keeps the user on Dependencies until a fresh result arrives. Tests use real UI Toolkit controls, a file-backed identity and a controlled dependency probe. `664e5bc1f`. [Setup tests](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Windows/SetupAndProviderRecoveryTests.cs) |

### Editor selection, deadlines and Test Runner ownership

| Entry | Corrected paths and acceptance evidence |
| --- | --- |
| OPS-01 / OPS-03, first read | Request-local discovery retains the HTTP session or stdio endpoint, project and generation. GameObject resources, the active-instance handoff and direct operation waits use that selection. Controlled replacement tests checked that the old selection failed closed, the replacement received zero reads and mixed stdio discovery skipped HTTP-only rows. Stable controls read the selected Editor. `07c7f458e`. [Middleware](../Server/src/transport/unity_instance_middleware.py) · [Resource binding](../Server/src/transport/protocol.py) |
| OPS-02 / OPS-03, shared budget | One absolute deadline covers preparation, permission checks, connection acquisition, polling and the optional package source read. Short lock contention can recover within that budget. Expiry stops further polling and preserves the start receipt. Optional completion keeps the last known observation when the next status reply is lost. `07c7f458e`. [Completion tests](../Server/tests/test_job_completion.py) |
| OPS-02, status reply loss | Propagate status dispatch evidence into the blocking worker. Both timeout paths retain the six operation kinds, original job ID, last observation when available and a status-only next read. Capture expiry reports an unsent frame. Reply expiry after dispatch reports the sent frame. Optional start responses also preserve these fields. `07c7f458e`. [Operation wait tests](../Server/tests/test_operation_wait.py) |
| OPS-04, capability evidence | Typed MCP, both REST routes, CLI explicit-source and receipt callers, and the standalone harness distinguish failed, busy and pending observations from successful legacy replies. Capable peers receive request-bound IDs. Tokenless REST starts also negotiate. Only an empty legacy reply or a terminal ledger matching the queried compile ID permits a legacy start. A running or foreign ledger, conflicting transport and native results, malformed status fields and an interrupted probe all refuse before the start. An actual disconnect preserves the guarded route's project-change diagnostic. Cleanup skips negotiation. The normal CLI compile read retains its pending result. `cb9b8d1c6`, `2148dc91e`. [REST tests](../Server/tests/http/test_rest_command_input.py) · [Harness tests](../tools/tests/test_local_harness.py) |
| OPS-04, start reply loss | A start can report success after a matching bound ID or a real legacy native ID. Empty acknowledgments, including one carrying a completed execution receipt, preserve uncertainty and a safe lookup. Keyed clients can inspect their receipt, bound clients can observe their original job, and definitive refusals keep their native diagnostics. Both REST deadlines distinguish expiry during the capability read from expiry after the native start. A bound start retains its exact next read. A legacy start with a lost result identifies its target and reports unavailable ownership. Recovery never resubmits the start. `cb9b8d1c6`, `2148dc91e`. [Receipt tests](../Server/tests/test_cli_execution_receipts.py) · [Source and identity tests](../Server/tests/test_cli_source_freshness.py) |

### Reference Graph

| Entry | Corrected paths and acceptance evidence |
| --- | --- |
| GRAPH-01, type spelling and visibility | Resolve parameters in the declaring file and arguments in the calling file. Normalize CLR aliases, namespace-qualified aliases and generic types before ranking. Visible user types shadow framework spellings, and a locally declared type hides a homonym in a referenced assembly before member and base lookup. Existing v37 documents are reparsed into v38 on disk reopen. `1f33dbab3`. [Binding and scope tests](../Server/tests/test_reference_graph_semantics.py) · [Store reopen](../Server/tests/test_reference_graph_reconcile.py) |
| GRAPH-01, instance overload | Track lexical instance access in methods, local functions, lambdas and accessors. Reject instance overloads at static boundaries. Partial declarations in the same assembly and inherited public instance methods preserve valid implicit and explicit `this` calls. With two compiled assemblies, Roslyn selected the same base method in eight calls. Adding/removing a foreign homonym preserved the expected edge through twelve incremental/fresh states. `1f33dbab3`. [Analyzer](../Server/src/services/reference_graph/analysis.py) |
| GRAPH-02, escaped inherited receiver | Use the C# identifier grammar when storing and resolving receiver dependencies. Ordinary and escaped inherited fields invalidate affected inferred and configured callers on add/remove. Explicit global qualification still resolves. Controls included `@object`, `@this` and `@base` and serialized facts. `1f33dbab3`. [Reference Graph tests](../Server/tests/test_reference_graph_semantics.py) |

### Scenario and Player reports

| Entry | Corrected paths and acceptance evidence |
| --- | --- |
| REPORT-01 / REPORT-02, mismatched profile inputs | The session writer hashes the successful journal writes. History and JUnit consume verified journal bytes. Policies are parsed, hashed and copied from one read. Registered baselines return the admitted snapshot and file digests to CLI comparison and budget flows. The Editor compares its imported data against the registered hashes. Tests cover same-row/different-byte journals, strict and loose policy swaps restored before the final check, persistent baseline changes and valid evidence. A real two-iteration Windows Player session also passed the profile gates. `11579c4a5`. [Profile tests](../Server/tests/test_play_scenario_regression_gates.py) |
| REPORT-03, version provenance | Missing, blank and sentinel versions retain raw counts and cannot establish intermittence, a passing budget or an eligible pin. Reject malformed control characters for comparison. Ordinary history treats them as unverified. Different known versions keep their incompatibility result. The Editor viewer preserves measured samples for a blank version and identifies the unknown comparison field. `11579c4a5`. [Budget tests](../Server/tests/test_play_scenario_soak_budget.py) · [Native viewer tests](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Windows/PlayScenarioSoakComparisonEditorTests.cs) |
| REPORT-04, contradictory session outcome | Schema-2 success rows require consistent process identity, request/report evidence and natural exit. Recovery, history and Editor import keep a genuine client/export failure after native success as a failed parent with its native pass and diagnostic. A mismatched exit or missing required digest cannot count as a successful session. `11579c4a5`. [History tests](../Server/tests/test_play_scenario_history.py) |
| REPORT-05, missing saved fields | Validate field presence in persisted client soak summaries before applying model defaults. Direct history, profile analysis and comparison share admission. A complete failed soak remains observable, and intact supported older evidence keeps its own schema rules. `11579c4a5`. [Saved summary reader](../Server/src/cli/utils/play_scenario_soak_reports.py) |

### Public clients, documentation lookup and CI

| Entry | Corrected paths and acceptance evidence |
| --- | --- |
| CLIENT-01, copyable results | Human-readable geometry reads expose exact signed file IDs and sprite IDs. Writes print the new revision in full. Test result pages expose the detailed result cursor through the terminal page. A real Click client reused the displayed values for two consecutive writes and for the next result page in all three formats. `8a7b3a348`. [CLI output tests](../Server/tests/test_cli_table_rendering.py) |
| CLIENT-02, sprite paging | Request at most 64 rows per human-readable page and render every received row with its native index/ID. JSON retains the full native page. Following the displayed cursor from 14 with default, 64 and 65 requested frames visited each frame in order including duplicate names and signed IDs. Two workflows on `6bc2d054e` found that the generated CLI page still described the old default. Regenerating the reference changed just that option. The generator check, both native catalog checks and 14 resource URI checks then passed locally. The production docs build also passed its 34 prebuild checks and three published-route checks. The regenerated page subsequently passed both hosted [reference drift](https://github.com/ykh09242/unity-mcp/actions/runs/47313064147) and [Pages build and deployment](https://github.com/ykh09242/unity-mcp/actions/runs/47313064100). `8a7b3a348`. [Generated CLI reference](../website/docs/reference/cli-commands.md#unity-mcp-sprite-info) [Sprite command](../Server/src/cli/commands/sprite.py) |
| CLIENT-06, asset fallback | The docs lookup and `manage_asset` share the native parameter mapping. Explicit type terms take priority over name hints, and all requested name terms must match a result. The native asset test includes a wrong-type namesake, partial-name distractors and a miss. SDK and lookup tests cover type-only, name-and-type and non-asset controls. `be8e96360`. [Search tests](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/ManageAssetSearchTests.cs) · [Lookup tests](../Server/tests/test_unity_docs.py) |
| CI-01, settling job detail | Retry transient reads within the two-observation bound. Require consistent execution and monotonically advancing step evidence across retained, listed and corroborated views. Replayed candidate, bootstrap and published fixtures with timeouts, exhaustion, a new Compare step, reversed steps and a changed first failure. Settling history retained its ZIP. Contradictions failed verification. `a883318c9`. [Archive evidence tests](../tools/tests/test_ci_archive_evidence.py) |
| CI-02, rerun during inventory reads | Read the workflow and paginated jobs again when attempts or totals disagree. Historical verification can still select a proven exact-SHA gate before publication, including when a new attempt has no jobs yet. Current verification requires the successful receiving attempt. Both orderings passed and no-prepublication and failed-current controls refused. `a883318c9`. [Publication tests](../tools/tests/test_published_upm_tag.py) |

### Regressions found by the full beta workflows

The full server matrix at `6bc2d054e` exposed assertions that the earlier focused runs did not exercise. Python 3.11 reported 35 failures. Versions 3.12 through 3.15 each reported 34. The nested HTTP wrapper surfaced the same REST fixture failure as its child. Separately, a Python 3.11 tools job captured an empty worker PID. The product compile matrix passed all nine jobs. [Original Python matrix](https://github.com/ykh09242/unity-mcp/actions/runs/47312411316) · [Compile matrix](https://github.com/ykh09242/unity-mcp/actions/runs/47312410955)

| Entry | What failed and what now verifies the original contract |
| --- | --- |
| EDIT-02 / EDIT-03 | The raw CLI fixture supplied two different targets and then inspected the previous request. It now checks one send for each sole scalar or structured target, and exit 2 with zero extra sends for conflicts. Guarded batch preview and apply verify the root action, removal of the redundant nested action, untouched caller input and refusal of a stale receipt. The direct Hub permission fixture still proves socket admission with an inert peer. Native animation validation owns the conflicting-action decision. `8c53d4f32`. [CLI wire](../Server/tests/test_animator_control_read_contracts.py) · [Batch](../Server/tests/test_batch_target_preview.py) · [Hub permission fixture](../Server/tests/http/test_package_animation_authority.py) |
| OPS-01 / OPS-03 | The stdio context double stored request-local endpoint evidence as persistent session state. The corrected fixture checks both stores and the thread that updates them. HTTP and stdio auto-selection cases select their intended protocol. Independent review found two additional error cases which passed through the wrong branch. Each now requires its failing backend function to be awaited. The stdio handoff also verifies the original selected endpoint and its deadline. `498e3d41f`. [Stdio selection](../Server/tests/test_stdio_discovery_async.py) · [HTTP errors](../Server/tests/test_transport_characterization.py) · [Stdio errors](../Server/tests/integration/test_instance_autoselect.py) · [Handoff](../Server/tests/test_workflow_discovery.py) |
| OPS-02 / OPS-04 | Envelope tests now verify the same absolute deadline, command, job and generation on both status reads. The in-flight timeout test fixes the pre-fetch clock and still waits for actual cancellation and cleanup. A separate test covers expiry before any send. At ordinary queue capacity, a bound REST start emits zero frames. An unbound start completes one capability read on the reserved lane. Both return the retry diagnostic without sending a native start. `9ce73471d`. [Deadline](../Server/tests/test_operation_wait_envelopes.py) · [Cancellation](../Server/tests/test_test_job_wait_budget.py) · [REST admission](../Server/tests/http/test_plugin_command_admission.py) |

#### FOLLOW-02 · CI worker PID publication · corrected

The process stopping test treated file existence as evidence that the worker had finished writing its PID. The Linux 3.11 runner read an empty string during session finalization. Both pytest marker writers now publish a closed temporary file by same-directory replacement. The HTTP child-process fixture and the Windows Player interruption fixture used the same handoff and received the same correction. The competing-launch integration already polls for equality with the expected PID. The diagnostic lease and publication lock fixtures only use file existence. The six pytest phases, the HTTP controller/worker/grandchild cases and the Windows Player interruption case ran locally. Commit `e424a35a8`. [Hosted failure](https://github.com/ykh09242/unity-mcp/actions/runs/47312411316/job/144970943455) · [Pytest worker](../tools/tests/test_ci_worker_timing.py) · [HTTP child processes](../Server/tests/test_http_security_wrapper.py) · [Windows Player](../tools/tests/test_play_scenario_player_e2e.py)

#### FOLLOW-03 · HTTP auto-selection debug message · open

When the HTTP registry read raised either `ConnectionError` or `RuntimeError`, the debug message announced a fallback to stdio. Direct calls to the production middleware recorded one HTTP read and zero stdio reads in each case. The HTTP branch correctly returned no selection. The inaccurate message can send an operator investigating a missing Editor to the wrong transport. Update both exception messages to describe the HTTP result. Close this item after capturing both failure messages and confirming zero stdio reads, with successful HTTP selection and genuine stdio error handling as controls. [Middleware](../Server/src/transport/unity_instance_middleware.py) · [HTTP characterization](../Server/tests/test_transport_characterization.py) · [Stdio control](../Server/tests/integration/test_instance_autoselect.py)

### Verification and coverage left open

| Environment | Result and limits |
| --- | --- |
| Native authoring, Editor UI and build admission | Windows Unity 6000.0.69f1, D3D11, disposable projects. Android-target EditMode **223/223**, Windows-target EditMode **314/314**, additional native asset searches **38/38** and assignment/Undo **2/2**. Each selection completed without skips. The two projects share some fixtures. These runs exercised URP 17.0.4 and actual Editor persistence. |
| Player and offline evidence | A Windows standalone Player ran two iterations through the current CLI's session regression profile. Its execution and analysis gates passed with exit 0 and the profile wrote HTML and JUnit. The retained Player executable is from the prior build. The changed code is in the Editor and Python consumers. The first scenario run passed **1,928** with two skips. A follow-up native EditMode test exported its actual exponent-bearing suite manifest. With that file supplied to the Python consumer, the same 44 scenario files passed **1,929**, with only the POSIX execute-bit test skipped on Windows. [Native exporter](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/PlayScenarios/PlayScenarioPlayerSuiteTests.cs) · [Python reader](../Server/tests/test_play_scenario_player_suite.py) |
| Reference Graph | Final binding/reconcile selection **383/383**, including v37 migration into a newly opened SQLite store. Roslyn and incremental/fresh checks are described above. The full Reference Graph selection passed **1,593** with four POSIX FIFO checks skipped on Windows. |
| Public boundaries and tooling | CLI/physics/animation selection **739/739**, docs/SDK **115/115**, operation wait, completion and receipts **106/106**, and both REST routes, GameObject resources, wire and receipt integration **170/170**. Installer, publication and local harness selection **250/250**. These selections overlap. The Python correctness lint passed, along with scoped formatting for 62 Python and 30 C# files. The source-pin and release-manifest test selection passed **93/93** on the final pin. The strict pin-drift check at `7db95e4e9` found zero differing server inputs. |
| Final test-start and recovery checks | On the final test admission changes, the REST, native-job, receipt and normalization selection passed **849/849**, the CLI selection **237/237**, and the standalone harness **109/109**. The adjacent compile and verification suites passed **403/403**. An independent reviewer also exercised 69 cases using the actual CLI, typed MCP, standalone harness and ASGI app with two in-process WebSocket peers. Both valid legacy replies passed. Malformed replies sent only a capability read. A lost start preserved the original target and any reserved job ID. |
| Hosted full-suite rerun on `e424a35a8` | All ten server and tools jobs for Python 3.11 through 3.15 passed. The previously failing 3.11 server job reported **18,620 passed and 54 skipped**. The 3.11 tools job reported **5,335 passed and 67 skipped**, plus 383 passing subtests. Python 3.14 and 3.15 server jobs each reported **18,623 passed and 51 skipped**. [Beta tool matrix](https://github.com/ykh09242/unity-mcp/actions/runs/47316463599) · [3.11 server](https://github.com/ykh09242/unity-mcp/actions/runs/47316463599/job/144984826070) · [3.11 tools](https://github.com/ykh09242/unity-mcp/actions/runs/47316463599/job/144984826002) |
| Full-suite regression follow-up | Eight server test files passed **300/300** locally. The public HTTP wrapper also passed, with **3,167 passed and two skipped** inside its child process. The skipped Windows cases require native POSIX file ownership and mode enforcement. The final transport/error and process-control selections passed **98/98** and **105/105**. These selections overlap. Removing only the two error tests' protocol settings made each fail its new await assertion under the opposite transport. |
| Physical and platform coverage still open | Exercise disconnection between two physical Editors and loss during a real Test Runner domain reload. Run native physics and URP on older supported Unity versions and other OSes. Check real OS focus and installed-client launch with a replaced executable. The build test observed admission through an injected scheduler. A live platform switch and Server backend, architecture and bundle-ID setters remain open. |
| Earlier carry-forward and optional work | Addressables group saves, URP volume persistence, Prefab Stage, DontDestroyOnLoad, non-Windows Players and full-project graph latency still require dedicated evidence. OPT-01 (disabled graph rule scans), OPT-02 (exporter omission counts) and a representative cold-start measurement for GRAPH-04 remain optional. CI races used controlled Actions inventories. A production publication affected by these races has not been established. |

The source fixtures linked from each entry reproduce its acceptance checks. The original 25 entries retain their review IDs. The later CI investigation recorded FOLLOW-02 and FOLLOW-03 separately. Findings from re-review extended the original entries, including physics step counts, foreign URP feature assets, inherited cross-assembly methods and legacy test-job admission. Local receipts for this pass use the `v5-android`, `v5-windows`, `v7-native-search`, `v7-scenarios`, `v7-graph-semantics`, `v10-graph`, `v9-waits`, `v10-rest`, `v13-coordination`, `v14-ops`, `v14-harness`, `v15-cli` and `v15-pins` names under the ignored `.work/handoffs/` directory. The real Player receipt is `v5-player-proof/regression.json`. The cross-runtime manifest and paired Unity/Python results use the `v19-native-exponent`, `v19-python-exponent` and `v19-scenarios` names. The public package and client launchers pin server source `2148dc91e`. Git history preserves the implementation and test sources.

## Review at `32b8eb581`

**December 4, 2026 (Asia/Seoul).** The clean local `beta` checkout and its local `origin/beta` ref both pointed to `32b8eb5812e9cf54659934297b1106e972baccd0` (tree `22d2c1b02a2da90ef8438d7bdb568d793d53c0c3`). The previous broad review was at `b27fe52b4`. The intervening 26 commits changed 141 files. We started with the 27 earlier families, their implementation and receiving-workflow records, the open native coverage and FOLLOW-01. Eight read-only reviewers investigated separate areas. The findings below reconcile their reports with public calls, native execution and the earlier controls.

**Review priorities at this revision.** A resource read could return another Editor's object, a contradictory animation or URP selector could change the wrong saved object, and a Player profile could pass using a different session, policy or baseline. The 25 entries identified at this revision included seven P1 and 18 P2 findings. [Authoring and Setup](#authoring-build-and-setup-findings) · [Transport](#transport-and-operation-findings) · [Reference Graph](#reference-graph-findings) · [Scenario and Player](#scenario-and-player-evidence-findings) · [Public clients](#public-client-and-documentation-findings) · [CI and release](#ci-and-release-evidence-findings)

Seventeen of the original 27 families have an additional affected variant. FOLLOW-01 remains open. The six new IDs are EDIT-08, EDIT-09, SETUP-01, REPORT-04, REPORT-05 and CLIENT-06. Earlier fixes and their passing cases remain recorded in the [original review](#original-review-at-b27fe52b4).

### Scope and evidence

| Area | What this review exercised | Limits and earlier decisions |
| --- | --- | --- |
| Unity authoring and Setup | Windows Unity 6000.0.69f1, URP 17.0.4, the reviewed package in a disposable project. Ran controller remove/weight, URP configure/remove/toggle, physics material creation and force admission, native asset search and the Setup window callbacks. Reimported independent copies of the affected controller and renderer assets. | Prior V1 Atlas dirty-main/dirty-sibling tests and physics search-method controls remain evidence for their original inputs. V2 formats, Addressables group saves, URP volume assets, Prefab Stage/DontDestroyOnLoad, other Editor versions and OSes were outside this run. Setup used real UI Toolkit controls with a file-backed test dependency probe. |
| Build and packages | Exercised Android plan and guarded admission in a native Editor. Read retained 36/36 Windows and 1/1 active-Android results. OPS-06's manifest case added two path-case variants, kept bytes on a trailing-slash mismatch and removed one by its exact path. | The new plan test scheduled no build. Server backend, architecture and bundle-ID setters and a successful user-initiated platform switch still need their own native evidence. |
| Transport and native jobs | HTTP used production middleware, registry, Hub, REST routes and two in-process WebSocket peers. Stdio used the real connection pool and admission with controlled discovery and a recording command peer. Exercised all five GameObject resource forms and all six operation kinds. | No physical two-Editor reconnect or lost Test Runner packet spanning an actual domain reload. Verification's retained child and keyed CLI receipt have separate recovery controls. |
| Reference Graph | Compared production parsing/binding and serialized facts with Roslyn. Exercised inferred/configured rules, field and assembly changes, direct/imported JSON and CSV mappings, signed-ID traversal, snapshot migration and page replay in SQLite. | GRAPH-03 and GRAPH-04 controls passed. Disk reopen/WAL evidence belongs to the earlier run. This pass did not measure full-project wall-clock latency or remote graph transport. |
| Scenario and Player evidence | Exercised production profile, history, comparison, budget and aggregate writers with controlled inputs. Independently checked retained Windows ordinary and two-iteration soak reports. Both runs had exit 0 and three passing gates. Direct and profile HTML matched at 286,980 bytes with a 145,396-byte definition. | The new counterexamples change data or timing at named boundaries. No new Player launch, spontaneous capture corruption or execution on another Player OS was observed. |
| Public clients, scripts and docs | Real Click/HTTP client with 47 recorded requests for the identifier/continuation matrix, FastMCP clients under both protocols, actual PowerShell parsing and native asset filtering. EDIT-07 refused 42 malformed ranges across three entry points before any selection, read or write. Valid CRLF, UTF-16 and BOM cases passed. | CLIENT-03 quote/argument round trips and CLIENT-04 catalog/describe/visibility controls passed. The docs lookup used a controlled HTTP 404. Third-party client UIs, external documentation availability, full website presentation and every generated tool were outside scope. |
| CI and release | Replayed installer and publication verifiers with retained run `47248750728` and controlled attempt/job pages, including timeouts and later retries. Checked neighboring predecessor and current-state decisions. | No hosted workflow or publication was triggered. The new sequences establish verifier behavior on fixtures. The earlier hosted incident and later passing workflows are identified separately below. |

**Native execution.** The parent ran two EditMode matrices from the reviewed package. The first completed 49 cases (34 passed, 15 failed), the Android/URP follow-up seven (three passed, four failed). All 56 ran. The 19 failed assertions include seven manifestations of the already-open FOLLOW-01. Several failed cases share the same cause.

| Native cases | Passed / failed | Decisive observation |
| --- | ---: | --- |
| Existing `PhysicsForceContractTests` | 24 / 7 | Seven invalid explosion scalars raised unexpected Unity error logs. Valid force and selector controls passed. |
| Existing URP no-write fixture | 2 / 2 | Empty and unsupported properties succeeded on clean assets and failed on dirty assets. |
| Controller layer requests | 4 / 2 | Both cross-container conflicts changed saved bytes. Matching and original same-container conflict controls behaved as expected. |
| 3D physics material create | 3 / 2 | Two malformed combine names produced a saved default. Explicit `Maximum` and omission produced expected values. |
| Docs asset filter | 0 / 1 | The docs request's filter spelling included an unrelated text file in the native result. |
| Setup | 1 / 1 | An unchanged dependency stayed ready. A replaced one still displayed ready and advanced to Clients. |
| URP feature selection | 3 / 3 | Name-based remove, toggle and configure changed the first feature. Index 1 addressed the intended second feature in each control. |
| Android guarded plan | 0 / 1 | Changing only the inactive desktop preference changed the Android plan hash. Restoring the preference restored the original hash. |

The local NUnit receipts are `native.xml` and `neighbors.xml` under the temporary directory `CS-20261204-unity-mcp-review-fwlhweru`. Their SHA-256 digests are `f5e7e5ca8bb229e8d56f045220ae1a1b1a2a091fb05391b8d19eeb6c95189f52` and `cff2787fac37353c8e81849b2f9ae70828b3f0f6af0e56de005c5030157058d0`. The disposable fixtures are under `project/Assets/ReviewTests/` in that same directory. The committed native fixtures and the inputs below identify the controls for another checkout. Four existing server suites passed **167/167** (`test_job_completion`, `test_cli_animation_nested_properties`, `test_unity_docs`, `test_unity_docs_sdk_contracts`). The existing installer and publication suites passed **73/73** (`test_ci_archive_attempts`, `test_published_upm_tag`). These controls exercised the unmodified product.

### Authoring, build and Setup findings

#### EDIT-02 / EDIT-03 · P1 · An animation selector can disappear before the writer sees it

The CLI, SDK and native parser preserve overlapping path and revision fields, but their comparisons do not cover every layer, action or target selector before merging objects. With layers `Base Layer, Target, Other`, generic raw, receipt and batch dispatched flat `layer_index: 1` and nested `properties.layerIndex: 2`. Native remove returned success and a reimported copy contained only Base Layer and Other. Native set-weight saved Target at 0.75 and Other at zero. Domain `animation raw` instead sent only nested index 2. Matching aliases succeeded, conflicting revisions produced zero mutation requests, and the previously tested name/index conflict in one container refused with identical bytes. [CLI merge](../Server/src/cli/commands/animation.py#L63) · [Python overlap check](../Server/src/services/animator_actions.py#L100) · [Native normalization](../MCPForUnity/Editor/Tools/Animation/ManageAnimation.cs#L69) · [Layer writers](../MCPForUnity/Editor/Tools/Animation/ControllerLayers.cs#L86)

The same unchecked merge lets `animation raw controller_get_info` with a conflicting `--params` action send `controller_remove_layer`. An explicit `controller_assign ActorA` with JSON target `ActorB` sent ActorB. Matching targets dispatched to ActorA and contradictory clip paths already refused. These two results were observed at the outgoing request. [Raw command](../Server/src/cli/commands/animation.py#L1196) · [Assignment writer](../MCPForUnity/Editor/Tools/Animation/ControllerCreate.cs#L507)

**Fix and close.** Compare all supplied action, object, search-method and layer selectors before flattening or applying defaults. Preserve the established precedence for ordinary authoring options. Exercise domain, raw, receipt, batch, SDK and native calls in both field orders. Require zero dispatch for an adapter refusal and unchanged reimported controller, scene assignment, dirty state and Undo for a native refusal. Include equal aliases, either selector alone and explicit empty values.

#### EDIT-02 · P1 · Duplicate batch envelopes discard an entire command list

Raw and receipt execution of `batch_execute` accepted literal JSON with two `commands` keys containing different animation removals. Only the second array reached dispatch. The decoder checks duplicate evidence inside the surviving array after selecting it. The previous correction rejects a duplicate index inside an animation member, and the single-envelope control dispatched normally. [JSON admission](../Server/src/cli/utils/parsers.py#L249) · [Raw entry](../Server/src/cli/main.py#L332) · [Receipt entry](../Server/src/cli/commands/receipt.py#L79)

**Fix and close.** Check for competing command lists before discarding either one. Replay both orders with an animation write in the first, last or both lists. Require zero dispatch for a contradictory animation-bearing envelope and preserve valid single arrays and documented non-animation member behavior.

#### EDIT-09 · P1 · A feature's type can shadow another URP feature's display name

Create two `FullScreenPassRendererFeature` entries, name the first `FirstCustom` and leave the second at its default display name. The shared resolver accepts the first matching display name **or type**. Requesting the second by its exact display name removed FirstCustom. Toggle and configure of `m_Active` set FirstCustom false while the named feature stayed true. Independent reimports confirmed all three results. Index 1 correctly selected the second entry in all three controls. EDIT-03's prior index/name consistency check did not exercise an earlier feature's type colliding with a later exact name. [Feature creation](../MCPForUnity/Editor/Tools/Graphics/RendererFeatureOps.cs#L164) · [Shared resolver](../MCPForUnity/Editor/Tools/Graphics/RendererFeatureOps.cs#L678) · [CLI name contract](../Server/src/cli/commands/graphics.py#L502)

**Fix and close.** Resolve a unique exact display name across the whole list before considering a type fallback. Require an unambiguous fallback and agreement with any supplied index. Repeat remove, toggle and configure with the order reversed, duplicate names, type-only input and explicit indices. Check persisted references and values of both features after every call.

#### EDIT-01 · P2 · The URP dirty-file guard also refuses a no-write configuration

`feature_configure` checks a dirty renderer and feature before establishing whether the request has an applicable change. With the owner and feature both dirty, the existing no-write fixture got an error for both `properties={}` and `{missing_setting:true}`. Both clean cases returned the expected `changed` and `failed` lists. The contract was present at `6dfb7119c`. The later file-protection change `91abea58a` covered writes to a shared asset, and this run exercised the optional URP path previously left open. [Guard and property application](../MCPForUnity/Editor/Tools/Graphics/RendererFeatureOps.cs#L436) · [Native fixture](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/RendererFeatureCreationIntegrityTests.cs#L263)

**Fix and close.** Determine which properties can produce a write before invoking the persistence guard. Return the existing empty/failed-field result on a no-write request. Run all four fixture variants plus an accepted mutation on a dirty file and on a clean file. Compare the returned lists, dirty counters, names and independently imported bytes.

#### EDIT-08 · P2 · An invalid physics-material combine mode creates a persistent asset

On the typed `manage_physics_materials` entry point, `friction_combine="typo"` and `bounce_combine="typo"` reached the 3D native create writer. Failed enum parsing skips the setter and falls through to create/save. Both native calls returned success, reimported as `Average/Average`, and rejected a corrected same-name retry because the asset already existed. `Maximum` changed only the specified field and omission retained both defaults. The existing configure tests already refuse both spelling errors. [Typed forwarding](../Server/src/services/tools/manage_physics.py#L279) · [Create writer](../MCPForUnity/Editor/Tools/Physics/PhysicsMaterialOps.cs#L214) · [Configure controls](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/PhysicsMaterialIntegrityTests.cs#L221)

**Fix and close.** Validate defined combine values before creating folders or assets. Share the enum contract with configure and preserve omissions. For each field verify that invalid names and undefined numeric enum inputs leave no folder, asset or metadata. A corrected same-name retry must then succeed and retain its value after reimport. Check supported older Unity material types as well as Unity 6.

#### FOLLOW-01 · P2 · Strict scalar conversion logs ordinary input refusals

The current native force suite reproduced all seven previously recorded explosion failures. The throwing reader reaches the outer Unity error logger before the field-specific refusal. The typed MCP adapters for `apply_physics_force` and `manage_physics` rejected those seven values and numeric string `"4.5"` before any send. Numeric 4.5, zero radius and omitted/null upwards modifier were good controls. Native callers retain the numeric-string compatibility case. [Force handler](../MCPForUnity/Editor/Tools/Physics/PhysicsForceOps.cs#L243) · [Outer handler](../MCPForUnity/Editor/Tools/Physics/ManagePhysics.cs#L105) · [Typed schema](../Server/src/services/tools/manage_physics.py#L164)

Two neighboring paths use the same throwing conversion. For 2D and 3D `simulate_step.step_size`, a retained native run logged 12 errors for malformed values. Its later green fixture explicitly expected the logs and checked positions and simulation modes. For material configuration the typed tool's nested `properties` passes the bad scalar to Unity. Six native configure cases expected the logs and retained the material state. Misspelled combine enums on configure already return ordinary refusals. These are additional reachable paths of the existing item. [Simulation reader](../MCPForUnity/Editor/Tools/Physics/PhysicsSimulationOps.cs#L19) · [Simulation assertions](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/PhysicsSettingsSimulationIntegrityTests.cs#L154) · [Material conversion](../MCPForUnity/Editor/Tools/Physics/PhysicsMaterialOps.cs#L376) · [Native material assertions](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/PhysicsMaterialIntegrityTests.cs#L232)

**Fix and close.** Return a field-specific refusal during conversion, before force accumulation, stepping or the first material setter. Exercise the raw native command, generated alias and each reachable typed path. Require zero unexpected error logs, unchanged force/torque, positions, modes and material bytes. Retain the existing valid inputs at each boundary.

#### OPS-05 · P2 · An inactive desktop preference invalidates a guarded Android build plan

On an active Android Editor, preview an Android plan for a saved scene. Changing only `standaloneBuildSubtarget` from Player to Server changed the plan's reported active subtarget and SHA-256. The platform command still reported Android/Player and the plan still declared `platform_default`. Applying the first hash returned `build_plan_stale` before scheduling. Changing the preference back restored the first hash. Earlier Android tests exercised invalid platform/settings combinations. They did not replay a valid plan. [Snapshot and hash](../MCPForUnity/Editor/Tools/Build/BuildPlan.cs#L34) · [Observed field](../MCPForUnity/Editor/Tools/Build/BuildPlan.cs#L216) · [Guarded admission](../MCPForUnity/Editor/Tools/ManageBuild.cs#L195) · [Platform reader](../MCPForUnity/Editor/Tools/ManageBuild.cs#L469)

**Fix and close.** Derive the observed subtarget from the active target group in both readers. Verify identical Android hashes across the inactive preference change and admission exactly once with a recording scheduler. Verify an active Standalone Server still reports Server and a genuine effective setting change still makes an old hash stale.

#### SETUP-01 · P2 · Setup advances with a stale dependency result after executable replacement

The dependencies page holds a successful result through focus and Next. In a native UI Toolkit window, a controlled dependency probe read a temporary stand-in for the verified executable. After replacing its contents, invoking focus still showed a green uv indicator, `System requirements met` and the Next button. Next opened Clients with only the original probe read. Explicit refresh performed a second read and displayed `Required dependencies missing`. The unchanged-file control stayed ready and advanced normally. The earlier launcher fixture independently refused a replaced executable. The previous review had no observation of the window transition. [Focus and Next](../MCPForUnity/Editor/Windows/MCPSetupWindow.cs#L286) · [Dependency refresh](../MCPForUnity/Editor/Windows/MCPSetupWindow.cs#L221) · [Launcher replacement fixture](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Services/Server/ServerCommandBuilderTests.cs#L276)

**Fix and close.** Revalidate the selected executable's identity before advancing and invalidate the indicator if the evidence changed. Preserve the unchanged fast path and concurrent probe handling. Exercise focus, Next and explicit refresh for an unchanged, replaced and removed executable. Require the indicator, page transition and launch builder to agree. The review invoked window callbacks in batch mode. It did not exercise OS-level focus or an installed client.

### Transport and operation findings

#### OPS-01 / OPS-03 · P1 · The first resource read can bind to the replacement Editor

Discovery selects a physical HTTP session or stdio endpoint, then passes only the logical project selector to a later lookup. If an Editor reconnects under the same project hash between those steps, even an explicit instance selector can read from the new generation. With object ID 42 present in both peers, the GameObject, children, component list, bare component and indexed component resources all returned the replacement's object on both transports. Each stable control read the original once. A stdio context handoff likewise reported success after reading the replacement during initial lock contention. HTTP handoff correctly refused that change with zero reads. Earlier warm/cold and changed-port checks replaced the endpoint **after** a generation had been pinned. [Discovery and routing](../Server/src/transport/unity_instance_middleware.py#L348) · [Resource binding](../Server/src/transport/protocol.py#L43) · [Stdio capture](../Server/src/transport/legacy/unity_connection.py#L2392) · [Handoff](../Server/src/services/tools/set_active_instance.py#L119)

**Fix and close.** Carry the discovered HTTP session ID or stdio endpoint, project path and listener generation through the first binding. Exercise each resource and handoff with replacement before binding, during lock acquisition and after binding. The replacement must receive zero frames. A stable endpoint must receive exactly one read of the intended object. Keep physical reconnection as a separate verification step.

#### OPS-02 / OPS-03 · P2 · Optional completion and lock acquisition use different time budgets

In `manage_recording(start, wait_timeout=1)`, real elapsed times were 1.012 s with immediate authorization, 1.409 s after a 0.4 s authorization delay and 2.117 s after a 1.1 s delay. In the last case the first status read was sent at 1.106 s. The shared completion helper establishes a deadline, then grants polling the full original duration again. Build, package/resolve, auditor, recording, test start and cancellation use this path. Package can perform another authorization before a final source-state read. Conversely, a stdio pool lock held for 250 ms caused an identity refusal after 111 ms with three seconds available. Holding the I/O lock for 250 ms succeeded in 253 ms. The earlier tests covered the I/O lock and package snapshot deadline, with an immediate or substituted waiter. [Completion](../Server/src/services/job_completion.py#L51) · [Wait budget](../Server/src/services/tools/wait_for_operation.py#L464) · [Pool and I/O locks](../Server/src/transport/legacy/unity_connection.py#L2454)

**Fix and close.** Pass one monotonic deadline through authorization, identification, both locks, polling and the optional final read. Distinguish contention from an absent endpoint. Verify short contention succeeds, exhausted budgets send zero further status reads, the original receipt survives, and expiry never restarts a mutation.

#### OPS-02 · P2 · A delayed status reply drops the job identity or misstates dispatch

For build, package, scenario, recording, auditor and test waits, a registered peer accepted one status frame and withheld its reply. If the wire timeout fired first, the caller received generic `outcome_unknown` without the job ID or next read. If the operation deadline fired first, the result reported `observation_wait_expired_before_status` despite the observed frame. Immediate replies returned the correct terminal job for all six. Earlier disconnect and pre-send timeout cases exercised different phases. [Failure projection](../Server/src/services/tools/wait_for_operation.py#L148) · [Deadline handling](../Server/src/services/tools/wait_for_operation.py#L486)

**Fix and close.** Keep the operation kind, original ID, last observation, known dispatch phase and status-only recovery command through both timeout paths. Compare zero-frame capture expiry, expiry after dispatch and expiry after an earlier successful poll. Verify the next command observes only the original job.

#### OPS-04 · P2 · Unknown capability evidence permits a start without an owned ID

Both REST start routes requested identity capability before submitting `run_tests`. Rejecting only the capability reply for result capacity made the helper treat the capable Editor as legacy. The next frame started a job without `mode.job_id` or `job_session`. A lost acknowledgement then left ownership unavailable. A settled capability read bound the requested ID. A positively identified older Editor remains a valid unbound control. This differs from the earlier tests that successfully negotiated capability before losing the start reply. [Capability decision](../Server/src/services/test_selectors.py#L54) · [REST start](../Server/src/transport/http_routes.py#L474) · [CLI source admission](../Server/src/cli/utils/source_freshness.py#L12)

**Fix and close.** Distinguish a successful legacy observation from a missing, busy or failed capability observation. The latter must produce zero start frames. Exercise both REST routes, typed MCP, explicit-source CLI and receipted requests, with capable and known-legacy peers.

#### OPS-04 · P2 · Post-dispatch result failures can discard an already-owned test ID

For a correctly bound start, the Hub reported result-capacity failure with `dispatch=dispatched`, `observed=true` and `outcome=unknown`. Both REST routes returned a wire command UUID and lost the distinct native job ID that the peer had received. The local harness also lost the ID in this branch. Unreceipted CLI returned exit 0 for an empty HTTP 200 object and lost the ID on truncated JSON or HTTP 502. The disconnect control retained it, keyed CLI retained its receipt lookup, and verification keeps its initialized child separately. This extends the earlier disconnect and outer-timeout evidence. [Projection](../Server/src/services/test_selectors.py#L68) · [Result delivery](../Server/src/transport/plugin_hub.py#L2838) · [CLI](../Server/src/cli/utils/connection.py#L388) · [Harness](../tools/local_harness.py#L1717)

**Fix and close.** Project uncertainty from the recorded dispatch phase. Retain the submitted native ID, accepting project, safe observation and original transport diagnostic. An empty acknowledgement must not indicate success. Compare result refusal, disconnect, invalid response and a definitive pre-start refusal on the two routes, CLI variants and harness. Require one start at most and exact-ID recovery whenever ownership was established.

### Reference Graph findings

#### GRAPH-01 · P2 · Type spelling and declaration visibility can suppress real edges

For `Get(System.String)` called as `Get("x")`, the v36 resolver produced asset `one`. At v37 the same source returns `unsupported_call_binding` and no edge. Both `string` and `global::System.String` still yielded `one`. In the class/struct overload fixture, ordinary `System.String` as a type argument also lost the edge although Roslyn selected `Get<string>(object)`. Conversely, adding a project-defined `System.String` in an **unreferenced** assembly removed the valid globally qualified edge in the caller. Removing that assembly restored it. The earlier tests correctly protected a visible project shadow. The current canonicalizer handles only the globally qualified spelling and the shadow check is not scoped to the caller's visible assemblies. [Canonicalizer](../Server/src/services/reference_graph/analysis.py#L195) · [Type binding](../Server/src/services/reference_graph/analysis.py#L2528)

**Fix and close.** Resolve framework aliases in declaration/import and assembly scope. Compare all three spellings, parameter and generic argument positions, visible and invisible shadows, and shadow add/remove against Roslyn. Require matching fresh, incremental and reopened results, including migrated stored facts.

#### GRAPH-01 · P2 · An instance overload wins inside a static wrapper

Give a type an instance `Get(int)` loading `one` and a static `Get(object)` loading `two`. In static wrapper methods containing `Get(1)` or `Api.Get(1)`, the production resolver published only `one` to external callers without a diagnostic. A separate direct `Api.Get(1)` was ambiguous. Roslyn compiled both static forms and selected `Get(object)`. Its instance control `this.Get(1)` selected `Get(int)`. The same-owner exact-match rule ranks candidates before proving that an instance member is callable. This is independent of the earlier generic constraint fix. [Overload selection](../Server/src/services/reference_graph/analysis.py#L2622) · [Caller binding](../Server/src/services/reference_graph/analysis.py#L2850)

**Fix and close.** Exclude inadmissible receivers before conversion ranking. Return unresolved evidence if the receiver cannot be established. Compare actual keys and diagnostics for implicit, type-qualified and instance-qualified calls through same-file, partial-type and external callers. Confirm identical results after incremental edits and reopen.

#### GRAPH-02 · P2 · An escaped inherited receiver also escapes invalidation

A derived class with inherited `Provider @object` calls `@object.Fetch("one")` and `global::@object.Fetch("three")`. Roslyn bound the first to the instance provider, which loads nothing, and the second to the global loader. Both inferred and configured graph rules emitted `one,three`. Adding the field never requeued the caller. A clean rebuild also emitted both. Renaming the field/type to ordinary `Api` produced the expected `one,three → three → one,three` across field addition and removal. The prior fix tracked ordinary inherited names. The preserved escaped spelling fails an identifier predicate in fact capture and receiver lookup. [Fact capture](../Server/src/services/reference_graph/analysis.py#L1383) · [Receiver lookup](../Server/src/services/reference_graph/analysis.py#L2769)

**Fix and close.** Preserve the C# identifier's logical name and its explicit qualification in facts and lookups. Repeat the field add/remove sequence for escaped and ordinary names, with both rule sources and an explicit-global control. Verify the caller is invalidated and migrated/reopened facts publish the same keys as Roslyn.

### Scenario and Player evidence findings

#### REPORT-01 / REPORT-02 · P1 · A profile can make its decision from different evidence than it admitted

Three readers reopen mutable paths after admission. Existing fixes bound the ordinary run and final soak candidate, and detected a baseline that stayed changed. The following counterexamples leave those controls intact.

| Input that changed | What the production profile did | Working control |
| --- | --- | --- |
| Session directory after launch | The profile discarded its launched session summary and reread `session.json` and the journals. A launched two-pass session with exit 0 received a passed analysis gate for a different, internally coherent session with two failures. | With the original directory, the aggregate reported the launched session ID, two passes and zero failures. [Session launch result](../Server/src/cli/utils/play_scenario_player_session.py#L756) · [Profile analysis](../Server/src/cli/utils/play_scenario_regression.py#L272) |
| Frozen budget policy during launch | The runner parsed the selected policy but the budget reader reopened its output copy. Raising the two growth limits from zero to 1,000 changed the same three-sample comparison (net growth 80) from `budget_exceeded`, exit 1, to `within_budget`, exit 0. The original selected policy and native captures did not change. | The original frozen policy consistently failed the gate. [Policy selection](../Server/src/cli/utils/play_scenario_regression.py#L99) · [Budget evaluation](../Server/src/cli/utils/play_scenario_soak_budget.py#L127) · [Documented policy contract](play-scenario-workflows.md#L66) |
| Pinned baseline only during the comparison read | Both manifest checks saw the original baseline. The budget read saw another complete baseline between those checks. Reported growth fell from 80 to zero and the profile exited 0. The result carried the original manifest hash beside the other baseline's job ID. | The original baseline exceeded budget, and existing checks detect a replacement still present at revalidation. [Baseline reopens](../Server/src/cli/utils/play_scenario_soak_baselines.py#L137) · [Profile budget](../Server/src/cli/utils/play_scenario_regression.py#L182) |

**Fix and close.** Carry the admitted session identity and journal evidence, parsed policy/digest and validated baseline bytes or immutable projection into their consumers. Compare retained artifacts with the same evidence used for the decision. Exercise a permanently replaced file, a replacement restored before the final check, a stricter and a looser policy, and unchanged inputs. The report must agree on session, job, baseline hash, policy and verdict or mark that gate unavailable while preserving the real launch outcome.

#### REPORT-03 · P1 · Unknown software versions establish compatibility for verdicts

With a complete environment and one pass/one failure, an ordinary report with `package_version="unknown"` or `"unavailable"` was labeled compatible and intermittent. Two otherwise valid soaks with matching placeholders yielded an empty `environment_unverified` list and a passing budget verdict. Whitespace-only versions also passed the soak gate. Real version `1.0` passed the compatible control. The session reader already recognizes these sentinel values. Earlier REPORT-03 tests covered missing environment provenance. The ordinary and soak paths still use nonempty/equality checks for version evidence. [Ordinary history](../Server/src/cli/utils/play_scenario_flakiness.py#L202) · [Soak history](../Server/src/cli/utils/play_scenario_history_soak.py#L140) · [Comparison](../Server/src/cli/utils/play_scenario_soak_compare_evidence.py#L217) · [Session control](../Server/src/cli/utils/play_scenario_history_session.py#L214)

**Fix and close.** Share the known-version predicate across history, comparison, budget and baseline registration. Test missing, whitespace, sentinel, differing known versions and matching real versions. Retain individual counts under incomplete attribution. Only eligible comparisons may pass the budget, establish intermittence or pin a baseline. [Budget gate](../Server/src/cli/utils/play_scenario_soak_budget.py#L135) · [Baseline eligibility](../Server/src/cli/utils/play_scenario_soak_baselines.py#L94)

#### REPORT-04 · P1 · Session history counts contradictory process evidence as a success

In a two-pass schema-2 journal, changing one iteration's `actual_exit_code` from 0 to 42 left the native status, launcher exit and counters at success. `analyze_history` still reported a successful session and two passes, just as it did for the intact control. A missing request digest on a claimed successful completion was also accepted. The launcher and session writer check the relationship between native status and observed process exit. The saved-row validator checks exit presence and the process-ended flag without enforcing that relationship for clean success. This is reproducible inside one session with the original ID. [Launch check](../Server/src/cli/utils/play_scenario_player.py#L813) · [Session writer](../Server/src/cli/utils/play_scenario_player_session.py#L612) · [Recovery validator](../Server/src/cli/utils/play_scenario_session_recovery.py#L192) · [History projection](../Server/src/cli/utils/play_scenario_history_session.py#L239)

**Fix and close.** Validate successful persisted rows against their required receipt identity and observed exit before counting passes. Exercise the offline history and recovery consumers with valid success, a contradictory exit, a missing identity field and a genuine client-side failure after native success. Preserve that legitimate failure and its native evidence.

#### REPORT-05 · P2 · Soak history fills in required fields missing from disk

Removing only `schema_version`, `process_scope` or `journal_file` from the retained two-iteration Windows `client-soak.json` still gave `analyzed` and two passes. The model supplies defaults before comparison with the admitted client summary. On the same edited read buffer, the comparison reader rejected each missing field. The intact file was admitted by both. This is a presence check on a persisted document, distinct from contradictory session receipt values. [History reader](../Server/src/cli/utils/play_scenario_history_soak.py#L105) · [Comparison admission](../Server/src/cli/utils/play_scenario_soak_compare_evidence.py#L168)

**Fix and close.** Share the explicit persisted-field check before applying model defaults. Test each omission through direct history, the profile's expected-client check and comparison. Keep eligible failed-soak history, intact current evidence and any supported older schema's explicit contract.

### Public client and documentation findings

#### CLIENT-01 · P2 · Human-readable output drops values required for the next command

| Command and output | Missing evidence | Control and affected next action |
| --- | --- | --- |
| `sprite get-geometry`, text | The row omitted both full sprite ID and signed file ID. | Table and JSON exposed both. The write accepted those exact values. [Geometry read](../Server/src/cli/commands/sprite.py#L78) |
| `sprite set-geometry`, table | A successful write truncated the new 64-character revision to 39 characters. | Text and JSON retained the returned revision for the next guarded edit. [Table formatter](../Server/src/cli/utils/output.py#L32) · [Native receipt](../MCPForUnity/Editor/Tools/Sprite2D/SpriteGeometry.cs#L130) |
| `editor poll-test <job> --details --page-size 1`, table | The nested `data.result_page.next_cursor` was lost. | Text and JSON exposed the full token and the next request sent it unchanged. [Poll output](../Server/src/cli/commands/editor.py#L762) · [Native page](../MCPForUnity/Editor/Tools/GetTestJob.cs#L50) |

These paths use a summary or truncated cell for data needed as input. The prior terminal geometry table check and controls for same-name Editor selectors, profiler cursors and hierarchy passed. **Fix and close.** Render reusable identifiers outside truncated cells wherever the command expects a follow-up. Copy the displayed values through two successive geometry writes and a second and terminal test-result page, in text, table and JSON.

#### CLIENT-02 · P2 · Following the displayed sprite cursor skips undisplayed frames

At cursor 14 with page size 65, text and table displayed frames 14–77, capped at 64 rows, and advertised native `next_cursor=79`. Reusing it skipped frame 78 with signed file ID `-9007199254741078`. JSON included it on the first page, and a one-row request at cursor 78 returned it in all formats. The prior fix displayed correct native IDs on a short page. The renderer now caps rows independently of the request size (default 512) and forwards the cursor beyond the entire native page. [CLI page and cap](../Server/src/cli/commands/sprite.py#L178) · [Native cursor](../MCPForUnity/Editor/Tools/Sprite2D/SpriteImportSetup.cs#L64)

**Fix and close.** Bound the requested human-readable page to the display limit or publish a continuation at the first undisplayed frame. Repeatedly follow the displayed cursor on default, 64-row, 65-row, terminal and nonzero-start pages. Every native frame and signed file ID must appear once in order.

#### CLIENT-06 · P2 · Docs lookup can return unrelated project assets as hits

With a controlled HTTP 404 for every documentation page, a `unity_docs(lookup)` for `material` sent `filter_type=Material` directly to the native asset command. `Mesh2D shader` also sent `search_pattern=*mesh2d*`. The native command reads `filterType` and `searchPattern`. Ordinary `manage_asset(search)` built the expected camel-case request. Using the captured spelling on a native folder with `Amber.mat` and `Other.txt` returned **both** as assets. The direct spelling returned only the material. The docs aggregator accepts the returned rows as project hits. A non-asset query, `Physics.Raycast`, sent zero asset commands in the 404 control. CLIENT-05's blank-query fix passed. The older term-builder tests checked the Python dictionary without exercising its native consumer. [Term builder and send](../Server/src/services/tools/unity_docs.py#L788) · [Direct asset adapter](../Server/src/services/tools/manage_asset.py#L613) · [Native filters](../MCPForUnity/Editor/Tools/ManageAsset.cs#L775)

**Fix and close.** Share the native search parameter mapping. Exercise type-only, name-and-type, multi-term, no-match and non-asset lookups against a folder with distracting asset types and names. With official 404s, the lookup must list only matching project assets and report a miss when none qualify. Check any wildcard syntax against the native search before retaining the name filter.

### CI and release evidence findings

#### CI-01 · P2 · Installer history can fail while job detail is still settling

A completed job list still showed installation in progress. The first detail fetch timed out, while the next available detail had settled. `_refresh_terminal` broke out after one fetch. Candidate, bootstrap and published audits returned `install_unverified`. Supplying settled detail on the first fetch made each pass with zero issues. In a second sequence, the retained summary ended at checkpoint, the list and refreshes ended at successful raw upload, and an independent detail response added only the successful Compare step. Exact matching to the smaller list projection marked a valid retained ZIP invalid. Equal views ending at either stage verified. The earlier two-attempt hosted replay established advancing summaries, but did not exercise these two races in the current verifier. [Refresh loop](../tools/ci_archive_attempts.py#L213) · [History corroboration](../tools/ci_archive_attempts.py#L266) · [Shared workflow](../.github/workflows/archive-attempts.yml#L38)

**Fix and close.** Use the bounded detail retry after a transient failure and compare corroborating projections for forward-only progress on the same execution. Exercise candidate, bootstrap and publication readers with a recovered timeout, exhausted timeout and an extra successful step. Refuse changed identities, contradictory outcomes or backward steps.

#### CI-02 · P2 · A rerun between inventory reads hides an earlier qualifying attempt

A workflow list returned attempt 2. The paginated jobs read already contained in-progress attempt 3 as well as the complete attempt-2 Windows, compile and qualification evidence from before the publication cutoff. The verifier discarded the run because one job's attempt exceeded the list value. With the same jobs and an updated list value of 3, it accepted attempt 2. The earlier fix handled later successful or failed reruns when both inventories agreed. The fixture exercised the real verifier and local stable-tag resolution with controlled dates and Actions responses. It establishes no affected historical release. [Attempt validation](../tools/check_published_upm_tag.py#L216) · [Gate selection](../tools/check_published_upm_tag.py#L240) · [Publication caller](../.github/workflows/published-upm-tag.yml#L110)

**Fix and close.** Reconcile the two reads within a bounded retry or obtain a consistent attempt-scoped historical inventory. Keep the exact revision, prepublication cutoff, unique dependencies and current/latest rules. Replay both orders of a rerun starting between reads, missing pre-cutoff gates and a genuine current-state failure. The predecessor gate's current-success requirement remains a separate contract.

### Optional proposals and deferred verification

- **OPT-01 remains optional.** With 0, 100 and 1,000 disabled drafts, both a real idle reconcile pass and unrelated active-rule registration decoded 0, 100 and 1,000 payloads respectively. Duplicate activation was still refused. The original proposal and its output-preservation criteria apply. [OPT-01](#opt-01--avoid-work-proportional-to-disabled-graph-rules-during-idle-checks)
- **OPT-02 remains optional.** The retained exporters preserve step identity. Exposing the native omission counter would explain unavailable details. No new correctness failure was established. The earlier captures, affected exporters and completion criteria are retained below. [OPT-02](#opt-02--show-how-much-passed-step-detail-the-exporter-deliberately-omitted)
- **Optional GRAPH-04 measurement.** A first exact-object query with zero logical hops installed v8 indexes. At 0, 128 and 1,024 serialized local edges it took approximately 3,800, 41,600 and 305,000 SQLite VM instructions, measured in blocks of 100. Warm calls were about 200 each. The paths and snapshot comparisons were correct. If cold-start latency matters, time that same first query and a warm control on a representative on-disk Unity project before choosing a migration change. [Traversal and index installation](../Server/src/services/reference_graph/queries.py#L409)
- **Open verification.** Native URP evidence above covers the named renderer-feature writers. Addressables and URP volume persistence, general Prefab Stage and DontDestroyOnLoad ownership, the physical reconnect/reload cases, remaining Server settings setters, other OS Players/Editors and production-size graph timing remain open. The historical evidence and variant-specific next checks are retained in [outstanding coverage](#baseline-verification-and-outstanding-coverage).

## Original review at `b27fe52b4`

**Reviewed revision** `b27fe52b46851a6f68c83bf80fa0075638a49e23`, local `beta`, December 4, 2026 (Asia/Seoul). The checkout started clean. Its four commits beyond the locally recorded `origin/beta` at `4ed17b713` changed three animation writers and their tests. The comparison with the last broad review at `45b7f4424` spans 88 commits and 236 changed files. Use `git diff --stat 45b7f4424..b27fe52b4` to inspect that range. At the end of the baseline audit the remote beta ref was still `4ed17b713` and GitHub listed no push workflows for the reviewed SHA.

**Implementation status.** The baseline identified 27 confirmed families (9 P1, 17 P2, 1 P3). All 27 now have code changes, regression evidence and an independent review recorded below. Native or physical verification is still open for the particular paths listed under EDIT-01, EDIT-03, EDIT-04, OPS-01, OPS-04 and OPS-05. OPT-01 and OPT-02 remain optional. P1 denotes unintended edits, wrong targets or misleading verification. P2 covers other correctness, recovery and scalability defects. P3 covers lower-impact input or display behavior.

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
| EDIT-01 | Skybox, PanelSettings and same-type ScriptableObject overwrite check the complete destination file before saving. The same guard now covers traced asset/prefab components, Addressables group or prefab writes, SpriteAtlas and graphics asset writers. Scene-only operations retain their own persistence rules. | Paired dirty and clean native tests checked live values, unrelated dirty edits and bytes after reimport for the three original defects. In native V1 Atlas tests, configure, add and remove each refused an independently dirty embedded clip, retained the pending value and file bytes, and succeeded after explicit save. The original dirty-atlas diagnostic is preserved. Addressables group persistence and the optional URP renderer/volume combinations still require native package-specific verification. |
| EDIT-02 | Native normalization and public animation adapters validate nested object identity and revision aliases before mutation. Raw, receipt and batch inputs retain duplicate-key evidence until animation validation. Non-animation batch members keep their prior JSON behavior. | Unity ran both orders of conflicting clip and controller revisions, nested motion file IDs, duplicate properties containers and exact-reference controls. All 82 controller/clip cases passed. Refusals preserved controller bytes, motion, dirty state and Undo group. Click tests also exercise literal JSON duplicates. Integrated CLI and SDK tests cover mixed-case native aliases at each supported boundary, double-encoded objects and raw/batch calls without a properties container. Nested authoring options retain precedence over flat defaults. |
| EDIT-03 | Layer removal and weight writes resolve every supplied name and index against the original layers. Renderer-feature mutation also checks both selectors where supported. Single selectors keep working. | Unity exercised matching and conflicting selectors on both layer actions, reloaded the file and checked preserved siblings, order, weight and dirty state. The optional URP renderer-feature mutation was traced in code and still needs native package coverage. |
| EDIT-04 | Graphics, sun/probe and shared scene mutation resolvers check persistence, loaded scene and stage ownership after looking up a target. Inactive and cross-stage handling follow each caller's contract. | Unity accepted an ordinary scene instance and an additive-scene probe, refused the prefab asset and an unrelated preview-scene probe, and preserved prefab bytes. The 25 existing selection cases for probes, reflection, sun, force and connected bodies passed. Direct Prefab Stage transitions, DontDestroyOnLoad and every participating writer's persistent/stage cross-product remain unverified. |
| EDIT-05 | Playback, stop, diagnosis and routing use the same one-source requirement before inspecting or changing playback or the assigned clip. Existing one-source-per-host selection remains supported. | In Play Mode two sources retained their original clips, both stayed stopped after refused play and both stayed active after refused stop. The two-host positive controls and routing refusal passed. |
| EDIT-06 | The shared mutation resolver rejects an unrecognized explicit search method before choosing a scene object. Omitted methods retain the documented default, and bulk deletion and typed-component operations retain their own contracts. | A native matrix sent the typo, omission and all six declared methods through rigidbody, force, material assignment and joint add/configure/remove. It checked the selected and untouched bodies, colliders and joints. An absolute path distinguishes path and name. Separate 2D and 3D simulation calls rejected the typo before moving a body. A four-case control retained the numeric default and selected the intended host. |
| EDIT-07 | Both script edit tools validate every LSP endpoint and coordinate before loading the document, including a text edit inside an ordered mixed batch. Index and line/column edits keep their existing conversions. | The public-adapter matrix covers missing coordinates, explicit zero, CRLF and supplementary Unicode. Invalid inputs caused zero reads and zero writes. Valid ranges preserved the surrounding text. |
| OPS-01 | GameObject, children and component resource callbacks borrow the selected HTTP session or authenticated stdio socket for the read. Identity checks cover warm and cold sockets, a previous legacy endpoint, changed listener metadata and indexed components. | Same-generation reads succeeded. Changing generation, port or project endpoint refused before reading the replacement. Controlled sockets and a real registry supplied the replacement events. A two-Editor physical reconnect remains unverified. |
| OPS-02 | Read-only waits normalize pre-send refusal, lost status replies and disconnects into bounded evidence of the original operation. Each result retains its kind, owned ID, dispatch state and safe observation command. | Tests exercised compilation, build, package, verification and other registered wait kinds at both boundaries. The observers never started new work. Independent review followed direct and wait-tool callers. |
| OPS-03 | Active-instance handoff passes one monotonic deadline through stdio generation capture, lock contention and the state observation. The direct capture API retains its optional default. | Production socket and handoff tests cover available, briefly busy, expired and replaced connections. A replacement received zero handoff reads. |
| OPS-04 | Capable Editors accept a session-bound job ID before admission and store its request digest and replay/eviction evidence. MCP, verification, CLI, REST and the local harness retain that ID on an uncertain start. Receipt ownership is negotiated after fingerprint admission. Legacy uncertainty and explicit pre-start refusals keep their original meaning. | Native handler/manager tests cover matching replay, conflicting reuse, foreign busy jobs, session state restoration and eviction. Both REST routes preserved the dispatched ID at their outer deadline. Click's HTTP path and the harness covered dropped replies, synchronous failure, legacy and keyed recovery. Independent re-review accepted the keyed and unkeyed paths. Physical packet loss during a native run spanning an actual Editor reload remains unverified. |
| OPS-05 | Fixed platform and settings admission and routed explicit Standalone Server settings through the same named target on MCP, CLI and Editor entry points. Feature readiness and omitted subtargets retain their documented Player context. | Independent re-review accepted. The first beta push exposed a missing generated CLI reference for the new build settings option. Regeneration added the player/server subtarget row and the repository freshness check passed. Unity 6000.0.69f1 passed the 36-case Windows selection and the separate active-Android rejection. Public Server defines changed while a direct Player read stayed unchanged. Server backend, architecture and bundle ID were read through the public path. Writes to those three settings and a successful platform reimport remain unverified. |
| OPS-06 | Registry addition and removal share URL identity. Scheme and host ignore case. Path, query, fragment and trailing slash retain their significance. CLI removal by name retains its existing contract. | The native test created two manifest entries differing only by path case, preserved bytes on a slash-only mismatch and removed exactly one entry using uppercase host spelling. Independent re-review accepted. |
| GRAPH-01 | C# fact version 37 retains constraint and declaration evidence. Generic loader wrappers bind only when the supported argument and overload rules establish applicability. Escaped identifiers and project-defined names avoid accidental built-in conversion. | Exercised Roslyn controls and the production resolver with class/struct overloads, shadowed System.String and foreign types with the same short name. A reopened disk index containing v36 facts and an incorrect edge reparsed the unchanged source and recovered the same result as a fresh index. String-to-object now records a real dependency. An inapplicable int overload separately exercises the prior lookup-only fallback. |
| GRAPH-02 | Inherited instance receiver checks record declaration, accessibility and hierarchy lookups, including missing symbols, before treating a qualified call as a static wrapper. Explicit global qualification remains available. | Configured and inferred wrappers, base-field add/remove, ancestry changes, global controls, warm caches and cold reopen were exercised. Failed partial declarations block truly dependent callers while an inapplicable member permits the imported wrapper to reappear. The supported parser leaves unresolved cases without speculative edges. |
| GRAPH-03 | Direct configuration, imports, durable storage and exports use the same rule, adapter and mapping field allowlists. Old malformed records are retired, their derived evidence is removed and concurrent older writers cannot reintroduce unknown fields. Both built-in and external providers retain their distinct configuration contracts. | Tested unknown top-level and nested keys, valid round trips, legacy rows and old SQL writers. Rejections preserve revision and published edges. Retiring a legacy source fences the old worker and removes its tracked evidence. |
| GRAPH-04 | Exact-object traversal uses direction-specific two-ended indexes and visits coarse evidence once per asset and job. The first object-qualified query installs v8 within its transaction. Ordinary snapshots and asset-only cursors can stay at v7 within a 256 KiB allowance. Expiry and explicit release reclaim the same installed scratch tables. | Fresh and reopened disk stores returned the 64-edge path in both directions, examining 64 distinct rows per chain with replayable pages. The previous schema, snapshot, WAL and retention regressions passed. Separate release tests run cleanup with a one-row budget until both the queue and scratch are empty. Full-project latency remains unmeasured. |
| REPORT-01 | Fixed embedded child identity checks in JUnit, ordinary HTML and streamed HTML. Readers compare every identity field present on both sides. Historical embedded rows may omit fields. Retained references still require their canonical path and complete identity. The ordinary Player profile uses the admitted run for analysis and HTML, including when the saved path becomes a different file or a directory. | Offline regression, JUnit and HTML tests exercise the normal exporters, four explicit contradictions, legacy inputs and conflicting saved evidence. Two independent reviews checked all three exporters. |
| REPORT-02 | Successful complete soak profiles render the full admitted journal. Budget and HTML share the same candidate observation, and direct baseline HTML reuses both chart inputs for its comparison. The launch result binds the client summary, the journal and a digest of the admitted final report. History checks the digest on the bytes it consumes. Failed or incomplete soaks retain their native exit and expose the unavailable full-history HTML gate. | Regression fixtures compare direct and profile HTML byte for byte, replace the whole candidate directory and change capture settings under the same job ID. Review identified both replacements. A further independent review accepted the digest check. A new Windows Player run and two-iteration soak passed with a 145,396-byte frozen definition. The first real soak exposed a 64 KiB summary limit in both definition readers. History, comparison and loader verification now use the 1 MiB definition contract, preserve hash checks and allow one platform newline. The final profile HTML matched direct export byte for byte (286,980 bytes). |
| REPORT-03 | Both analysis paths require known compatibility before declaring a mixed history intermittent. Counts, denominator and individual outcomes remain available for an unknown environment. | Tests assert 99 passes and one failure with both known and unknown provenance. The reviewer checked both finalizers and their rendered HTML. |
| CLIENT-01 | Table output retains cursors, revisions and exact Editor selectors in list, status, scene and sprite geometry commands. Selection and mutation follow-ups consume the same values. | Tested through Click across text, table and JSON, including a terminal geometry page with a signed file ID and no cursor. Empty and last pages preserve their meaning. |
| CLIENT-02 | Sprite frame output displays the backend frame index and file ID on every page. An absent identity is shown as unavailable. | Tested pages with a nonzero cursor, nonconsecutive indices and absent IDs. The values needed by setup-clips can be copied directly. |
| CLIENT-03 | Windows follow-ups quote all five single-quote characters accepted by PowerShell. POSIX retains its original shell quoting. | Real PowerShell parsing preserved the selector, smart quotes and adjacent metacharacters as one argument. CLI fixture coverage also exercises the POSIX path. |
| CLIENT-04 | Catalog inspection retrieves the registered input schema for hidden tools within the authorized tool inventory. Minimal and full discovery retain their respective visibility and grant rules. | In-process FastMCP clients exercised both protocol modes and all reviewed profiles. Inspection preserved required fields, enums and nested constraints. An unauthorized tool remained inaccessible. |
| CLIENT-05 | Documentation lookup rejects blank queries at each public search entry before making an HTTP request. | Blank and whitespace inputs caused zero requests. Valid queries continued through the controlled documentation service. |
| CI-01 | Settled installer snapshots require the same attempt, job, runner, SHA and numbered step history. Historical summary advancement requires independent job evidence. Duplicate stages, backward status changes, conflicting completed steps, impossible partial summaries and unfinished install steps fail verification. A timeout leaves a usable failure report. | Replayed GitHub run 47248750728 with its two original archive ZIPs. Both verified and seven jobs carried forward. The 121-test delivery selection includes historical contradictions, detail timeouts, unchanged post steps and exhausted refresh. No installer or release was published by this check. |
| CI-02 | Publication evidence selects a successful exact-SHA gate completed by the cutoff, including its own or eligible earlier dependencies. A current check still uses the latest successful run state. Duplicate gates or qualifying dependency rows refuse proof. | Independent reviewers exercised later success and failure, earlier carried work, missing or ambiguous gates and dependencies completed after the gate. Regressions call the release verifier with real-shaped paginated API fixtures. An affected historical release was not established. |

#### Implementation checks and remaining work

| Scope | Executed evidence | Open scope or recorded exception |
| --- | --- | --- |
| Unity Editor and Test Runner | Windows Unity 6000.0.69f1 passed a 283-case focused run. Additional runs passed all 82 controller/clip tests, all 15 scene/selector tests and the active-Android refusal. The native job manager ran with a controlled runner to compare owned, foreign and replayed jobs. | A broader run passed 366 of 367. Its explicit UPM observation required an owned `.unity-ci` project and a nonce. With both supplied the same test passed 1/1. Native package variants, Prefab Stage, a physical reconnect/reload and certain build-target setters remain open in their family rows. |
| Graph persistence and analysis | The final graph suite passed 1,564 cases and skipped four POSIX FIFO cases on Windows. Regressions covered parser facts, persisted v36 data, schema migration, bounded reads and physical WAL recovery. The 256 KiB storage fixture retained pre-existing evidence. Explicit release and expiry exercise one bounded cleanup transaction at a time. | The full graph was not timed against a production-size Unity project. |
| CLI, transport, verification and delivery | The combined CLI, script and observation selection passed 392 cases. The first job/route/animation selection passed 136, the final harness passed 96, and the installer/publication evidence selection passed 121. Receipt recovery and newly discovered callers have targeted regressions. | These are overlapping selections. Wire peers, disconnections and release cutoffs are controlled in these tests. Hosted workflow state belongs to the actual receiving revision. |
| Standalone Player reporting | The production CLI ran the retained Windows Player binary with a new ordinary profile and a two-iteration soak. Both exits were zero. Analysis and native-report gates passed. Direct and profile soak HTML matched across both journal rows. | The retained build exercises the current Python report paths. It does not exercise other target OS Players. |
| Follow-up candidates | The previous Setup window dependency indicator after executable replacement still needs its own UI observation. Disabled-rule idle cost (OPT-01) and exporter omission counts (OPT-02) retain their original optional status. The additional native physics run surfaced seven scalar-input error logs, tracked in FOLLOW-01. | Setup UI, the two optional proposals and FOLLOW-01 remain open. |

The implementation commits are `67c110cf9` and `c2ea736a6` for reports, `cba700a5d` for build and UPM, `93df349ad` and `0f785fdec` for CI, `a22d2cc86` for scripting, `4cc9c8f66` for the public clients, `449761018` and `1506f26d9` for operations, `64ec6ad48` and `91abea58a` for Editor authoring, and `8c5722792` and `8a6a93f71` for the Reference Graph. `c7fb526de` preserves the original review and repository closure rules.

#### Regressions found by the receiving workflows

The first beta push exposed a missing generated CLI entry and failures in the complete server suite. The generated reference now includes the build settings subtarget. Reference drift and the documentation build passed on the next push. [Initial server suite](https://github.com/ykh09242/unity-mcp/actions/runs/47285165761) · [Reference correction](https://github.com/ykh09242/unity-mcp/commit/8731ae5a246560912fad1653933814cbba496945)

| Family and correction | Evidence from the corrected revision |
| --- | --- |
| REPORT-01 · The shared corpus used the test case label as the wrapper's scenario name. `56ecaf377` uses the admitted scenario identity as both production writers do. | An independent check ran all 37 entries. Ten were accepted. All 27 negative cases still failed for the intended iteration constraints. The report corpus and HTML suites passed 102 tests. |
| EDIT-02 · `bb3cdfa24` preserves the nested preference for ordinary authoring properties and compares path, ID and revision selectors before merging. It handles all 25 case-insensitive native aliases at their supported boundaries. The SDK decodes a properties string once. | The CLI and SDK selection passed 68 tests, including registered tool and subprocess checks. A reviewer exercised 13 domain, raw and batch combinations through Click and a recording HTTP transport. Conflicting paths made zero requests. |
| OPS-02, OPS-03 and OPS-04 · `dd09dc82d` checks the original deadline after contention or authorization and observes every waiter joining the authenticated generation. `274e4e17b` restores the transport error category on ordinary CLI calls while retaining the job or receipt for a lost test start. | Job completion, stdio sharing and operation envelopes passed 83 tests. Connection failures, source freshness and public UI/shader calls passed 160 tests. Both reviews checked guarded and ordinary calls, distinct socket generations and the gaps between operations. |


The receiving revision `1448bf05b` passed the full server suite on Python 3.11 through 3.15. Python 3.11 reported 18,512 passed and 54 skipped. Each of 3.12, 3.13, 3.14 and 3.15 reported 18,515 passed and 51 skipped. The 3.14 run included coverage instrumentation. The repository reference check and documentation build also passed on that revision. [Server matrix](https://github.com/ykh09242/unity-mcp/actions/runs/47289353230) · [Reference check](https://github.com/ykh09242/unity-mcp/actions/runs/47289352915) · [Documentation build](https://github.com/ykh09242/unity-mcp/actions/runs/47289352822)

#### Additional native evidence

Windows Unity 6000.0.69f1 exercised the V1 dirty-atlas and dirty-sibling regressions after `f9c482616`. All four V1 cases passed. The four V2 instances skipped the V1-only test. The broader run surfaced a diagnostic-text regression in the old dirty-atlas test before the fix, and the new tests checked file bytes, live state, clean retry and reimport. [Atlas regression](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/SpriteAtlasAuthoringTests.cs#L634)

The final native physics selection for `1ea1d635f` passed 14/14, with no skipped cases. Eight selector cases exercised six mutation commands, two cases checked simulation refusal before a 2D or 3D step, and four pre-existing controls checked numeric IDs and names. The integrated atlas, physics, scene and renderer run passed 132 of 156. Seventeen atlas cases skipped for format, preview or provider requirements. The other seven failed on the independent input diagnostic recorded below. Both new regression groups passed their independent reviews. [Physics matrix](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/SceneMutationAdmissionTests.cs#L147)

#### FOLLOW-01 · Invalid explosion scalars generate a Unity error log

**Open follow-up.** Seven public physics requests supplied a non-finite string, a malformed string or a Boolean for `explosion_force`, `explosion_radius` or `upwards_modifier`. The strict scalar reader throws before the handler can return its field-specific refusal. The outer handler logs the exception as a Unity error. The Unity Test Runner fails these cases on that unexpected log. The requests selected a valid body by ID with no search method and reached scalar conversion. The sole `AddExplosionForce` call follows all three reads. The selector and joint controls passed in the same run. [Force gate](../MCPForUnity/Editor/Tools/Physics/PhysicsForceOps.cs#L243) · [Outer error handling](../MCPForUnity/Editor/Tools/Physics/ManagePhysics.cs#L105) · [Original native cases](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/PhysicsForceContractTests.cs#L149)

**Recommended fix and completion.** Use the force handler's existing finite-float reader for these inputs. Run the seven invalid cases through `apply_physics_force` and the underlying command. Require a field-specific refusal, zero accumulated force and torque, and no unexpected log. Retain the valid numeric string, zero radius and omitted or null upwards modifier controls. [Typed entry point](../MCPForUnity/Editor/Tools/ToolCapabilities.generated.cs#L112) · [Default controls](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/PhysicsForceContractTests.cs#L180)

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

## Baseline verification and outstanding coverage

These counts and candidate inventories describe the original audit at `b27fe52b4`. The implementation table above records later results for each family.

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
| Asset-file ownership | The pinned Editor tree has 67 matching lines for the direct `AssetDatabase.SaveAssetIfDirty(` spelling across 26 files. This inventory includes safe and differently owned writes. The later V1 configure/add/remove matrix covered both main and independently dirty sibling cases. Addressables and URP remain open in EDIT-01. Blender-derived model clips and standalone material render-state have different ownership rules. Keep their current classification until supported assets show collateral persistence. [V1 writer](../MCPForUnity/Editor/Tools/SpriteAtlas/ManageSpriteAtlas.cs#L357) · [Blender caller](../MCPForUnity/Editor/Tools/Blender/BlenderBridgeTool.cs#L390) |
| Remaining selector consumers | Nine direct shared mutation-resolver call lines span six Editor files covering graphics, audio, joint, force, physics material and rigidbody. Three qualified graphics scene-resolver calls also reach the light-baking and skybox writers. The later native matrix covered the physics search methods and both simulation dimensions. Continue native stage/scene testing for the graphics and joint owners listed under EDIT-04. Typed physics first-component defaults, intentional bulk GameObject deletion and prefab duplicate-path refusal are existing controls. [Joint owner](../MCPForUnity/Editor/Tools/Physics/JointOps.cs#L53) · [Physics selector contract](../Server/src/services/tools/manage_physics.py#L173) · [Bulk deletion](../MCPForUnity/Editor/Tools/GameObjects/GameObjectDelete.cs#L19) · [Prefab path guard](../MCPForUnity/Editor/Tools/Prefabs/ManagePrefabs.cs#L1159) |
| Setup readiness after executable replacement | The launcher rechecks the verified executable. The open Setup dependencies page appears to reuse a cached result on focus and Next. Repeat the existing executable-replacement fixture with the window open and observe the indicator and actual transition. This UI outcome is unverified. [Window focus](../MCPForUnity/Editor/Windows/MCPSetupWindow.cs#L286) · [Launcher fixture](../TestProjects/UnityMCPTests/Assets/Tests/EditMode/Services/Server/ServerCommandBuilderTests.cs#L233) |
| Environment-dependent outcomes | The implementation exercised a disposable build/UPM project, a real standalone Player and fresh and migrated on-disk graphs. Open cases include a physical two-Editor reconnect, lost test acknowledgment during a real reload, a successful platform switch, package-specific authoring and other OS Editors. The release verifier used retained data and controlled publication cutoffs. |

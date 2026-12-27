# Action catalog and task discovery

For agent selection, call `search_unity_tools` with `{"selection": "agent", "limit": 20}`.
With `manage_tools`, include `"action": "search"`. Use a smaller explicit limit
when the host needs shorter pages. An omitted limit still returns up to five rows.
Keep the complete user request in the agent's context. Read the directory through its final
`next_offset`. Choose the families whose declared purpose fits the requested outcome.
Use each returned `family` ID and follow every operation page. Both the directory
and exact family pages accept an optional verbatim `query` of up to 512 characters.
Omit `query` for longer requests.
Compare the bindings' results, required inputs and effects before choosing an action.
Tool bindings carry their exact tool name and selector. Resource bindings identify a
readable URI or template. This path enumerates the live scope without loading search
weights or calling Unity. Preserve `route_surfaces`, host inventory constraints and
any explicit `unity_instance` across pages. The offline CLI provides the same pages with
`tool search --selection agent`, `--family ID`, `--limit` and `--offset`.

MCP returns `next_call` for the next page. Add the chosen ID as `family` in
`open_family.arguments`. Inspect a selected row through its `describe_call`.
When only a tool name is known, call `manage_tools(action="describe", tool=name)`
on the same connection. Its paged `operation_choices` contain exact calls for
that tool's public actions or uniquely selectable input values. Follow `next_call`
for more choices. If none fits the outcome, browse the related families. Read
`operation.input_fields` for selected field types, nesting and declared usage.
`input_variants` describes alternative input shapes when present, including selectors
for loading and choosing a scene. Variants with the same parent `schema_path`
belong to one `anyOf` or `oneOf` group. Use the listed required fields and the
constraints in that branch to fill the prepare draft. Names in
`other_tool_parameters` have no confirmed membership in the selected operation.
The full tool schema remains available for constraints and referenced definitions. Concrete
resources have a complete `read_call`. When the tool
directory is unrestricted, `selectable_catalog` opens the normal selection
catalog to find tools beyond the current advertisement.

The default local `core` profile selects the core group and each group containing
a registered focused capability. Its companion tools appear in the first
`tools/list`, so a host that binds tools once can read, edit and verify with
the ordinary public names. The selected Editor and the caller's permissions
determine which operations are available. To start with only the core group
and server helpers, use `--tool-groups core`. `manage_tools(action="list_groups")`
reports the startup selection and currently visible names for each group.

Fill the inner `arguments` in `operation.prepare_call` before submitting
uncertain inputs. This calls `manage_tools(action="prepare", tool=name, arguments=draft)`
on the same connection and project. Check `ready` and the returned `adjustments`.
Invoke the exact `prepared_call` if it matches the request. The server validates the
live input schema and preserves the explicit project. A project named only in
the draft must resolve to the Editor whose inventory the request is reading.
Where the tool accepts `unity_instance`, a null or blank value in the draft
leaves that choice to the outer request. A conflicting explicit target fails
preparation.
To prepare for another Editor, select it on the outer request. Annotated page sizes
above the maximum can be reduced. Original text can be filled only from a
verbatim request supplied by the caller. A successful preparation checks input
shape. Preparing a Game View size or Shader Graph resource read also checks
whether its parent tool is known to be disabled on the selected Editor. The
actual public tool and a Unity readback establish the outcome.

For a named custom tool with a rich schema, preparation resolves the serving
registration and checks the native input with the execution validator. It
applies defaults on a copy. Selecting an operation supplies its action or
input variant if omitted. A conflicting selector fails preparation even if
the general tool schema accepts both values. Other omitted inputs stay omitted.
If the registration changes during preparation, refresh discovery and prepare
again. The generic `execute_custom_tool` wrapper checks its outer arguments at
preparation time. The selected custom tool checks the nested payload at execution.

When a tool has several actions, its input descriptions show where each scoped
field applies. Describing one operation narrows those fields to the values it
accepts. A rejected preparation can return `action_field_conflicts` with the
submitted field name and the actions that accept it. Keep the operation the user
requested and check the selected action's `input_fields` before changing a draft.

For a tool without an action selector, its description can publish
`input_choices` from the visible schema. Describing a value unique to one
field returns the selector and value in `operation.input_variant`. Its
preparation uses the tool's actual parameter. When a value occurs in more
than one field, set the intended field in the draft.

For a registered operation, `execution.permission_check` reports how the server
currently applies its public-operation grants to the requester and the selected
target. Previewing and applying the same change can require different grants.
The actual call rechecks its permissions. The client controls its approvals
and the Editor evaluates the operation it receives. A ready draft has not
changed the target.

`debug_request_context()` shows the Editor route and connection. Select
`detail="client"` to inspect bounded, redacted metadata supplied by the caller.
On a local server, `detail="server"` also shows process details. For a write
denial, report the operation and the authority that returned the denial.

When a guarded preview returns `data.follow_up`, compare the observed target
and proposed changes with the user's request. For a requested write, submit
`next_call` through the same connection. A `call_template` identifies any
large fields to copy exactly from the preview request. The apply operation
checks the source digest or Editor plan token before changing state. Read back
the requested saved or live result. A preview on its own leaves the target intact.
For an Editor-owned apply, `follow_up.execution` identifies the Editor, the
MCP call and whether it needs access to the client's filesystem. The host
decides whether to admit the call. Report a denied apply from its observed
outcome and a preview-only result when the call has not been submitted.

For sparse edits, submit only fields that the user requested changing.
Read protected values before and after when preservation needs verification.
Use an expected-value precondition when the operation offers one.

For a value the user supplied verbatim, select its boundaries in the original
request before drafting. Keep punctuation and spaces inside the value. Use the
surrounding sentence and any delimiters to decide whether adjacent punctuation
belongs to the instruction. Clarify an unresolved boundary before saving.
The selected operation supplies a `prepare_exact_text.example` with the outer
fields. Pass the unchanged original in `query` and add `exact_text` alongside
the target `arguments` on the prepare call.
For example, `[{"path":["edits",0,"newText"],"expected":"Confirm!"}]` checks
one field of a text edit. The expected string must occur in the original and
match the value at that exact draft path. A mismatch gives `ready=false` and an
indexed reason. Compare the preview and independently read stored value with
that original span. The server checks the caller's selection against the input.
Use this option for copied values. Translated or newly written text has a different contract.

Open a path from the host's installed skill list with its own file reader.
`read_unity_resource` with no arguments opens the guide shipped on the current
MCP connection. Existing clients can use `manage_tools(action="read_skill")`.
Browse its other documents with `manage_tools(action="catalog", group="skills")`.
To find a document by its published metadata, add `query` to the scoped
catalog request. Follow the returned `preferred_read_tool`, `read_tool` or
native read binding. Follow `next_offset` for later pages.

Use `selection="ranked"` for lexical or required evidence search. Only this mode
accepts `catalog_query`, `intent`, `observation_source` and `required_values`.
When a request mixes the two modes, MCP returns `incompatible_fields` and
`search_retries` with valid arguments for that same entry point. A retry keeps the
original query, route surfaces, host inventory constraints and any explicit per-call
`unity_instance`. Only the ranked retry is offered when the request requires evidence.

Use `manage_tools(action="catalog")` to read the group index and the entry for
readable Unity state. Follow `resources` for fixed URIs or `resource_templates`
for parameterized reads. Both branches have their own pagination. Template rows
preserve the original `uri_template` and list required and optional parameters.
For example, after observing a GameObject instance ID in the selected scene,
expand `mcpforunity://scene/gameobject/{instance_id}/children{?page_size,cursor}`
with that ID. Use the expanded URI in the returned
`preferred_read_after_expansion` or `read_after_expansion` tool call when
offered. Search family summaries also expose these bindings. For the chosen
tool, use the exact URI text in `fixed_uri_variables` for any listed variable
you supply. Include `required_uri_variables` and leave out `omit_uri_variables`.
When a requested option falls outside the tool's binding, use the original
option with `native_read_after_expansion` and its permission checks. Component
getter evaluation uses this native route. Fixed observations can supply a
`preferred_read_tool` or `read_tool` directly.
When a host presents one resource reader for multiple connections, inspect
its arguments and supply the server selector from the listing alongside the
URI. A connection-bound SDK client already identifies the server.
A continuation uses the returned cursor
and the same page size. Component or hierarchy changes can invalidate live IDs.
The calling agent interprets the user's request in its original language, selects
relevant groups/tools, compares action purposes and effects, and obtains the full
schema with `manage_tools(action="describe", tool="NAME", operation="ACTION")`.
Actionless tools use the tool name alone. The semantic selection runs in the
calling agent and needs no additional server-side model, embedding service or key.

Use the read-only MCP tool `search_unity_tools` for task search. It accepts the same
search fields as `manage_tools(action="search")` and requires read access. Discovery
leaves tool selection and Unity state unchanged.

If the host has callable Unity tools and an empty resource list, call
`manage_tools(action="list_instances")` without a project selector. It reads
the connection's authorized `mcpforunity://instances` inventory. A successful
empty result means no visible Editors. A failed read leaves the inventory unknown.
Select the matching full `Name@hash` before checking readiness.

`inspect_editor_state` reads the same selected snapshot as
`mcpforunity://editor/state`. Check freshness and the requested scene or
compilation field. `inspect_ugui_hit_order(target, screen_position)` binds the
strict read of `manage_ugui.diagnose_raycast` and requires its parent selection
and read grant. The fixed tool has no callback or input switches. Its native
guard checks the installed official uGUI assembly, required API signatures,
initialized registries, registered participants, existing renderers and safe
filters. An unsupported query establishes no hit
order. `hits_total=0` is an empty order only when the native query was observed.

A host that knows the complete callable tool names for its current connection
can pass them as `host_tool_names` to search. Use exact MCP names after any host
filter, without connection prefixes. The list is limited to 512 names of 1..128
characters and only restricts tools. An empty list permits only resource routes.
Omit it if the host inventory is unknown or incomplete.

For a larger inventory a host can report up to 20 specific names using
`host_tool_evidence`. For example,
`{"candidates":["manage_camera","inspect_scene_cameras"],"present":["inspect_scene_cameras"],"complete":false}`
confirms the observed camera reader and leaves the mixed tool unknown. Use each
name at most once per list. Every name in `present` must also be in `candidates`.
Both preparation and direct calls enforce these rules. Set
`complete=true` only after reaching the last page of the same connection's
current tool inventory for this target. Reconnects and observed catalog
changes invalidate the observation. Search retains unknown candidates and
prefers equally relevant confirmed tools. Server visibility and read access
still apply. Choose one of `host_tool_names` and `host_tool_evidence`.

To investigate one missing tool, read `mcpforunity://doctor` for the selected
target's observed package and running-server source comparison. On the **same
connection and target**, call `manage_tools(action="inspect_inventory", tool=NAME,
host_tool_names=[...])` with that host's own complete callable list. The result
distinguishes `server_unavailable`, `host_filtered`, `host_advertised`, and
`host_unknown`. Server absence does not reveal whether a declaration is hidden,
denied, or missing. This caller-reported comparison cannot attest another host.
`unity-mcp --instance PROJECT@HASH doctor --inspect-tool NAME` checks source
and the actual SDK tools/list in the same diagnostic connection. A tool found
on any current page is confirmed. A missing candidate stays unknown until the
connection confirms a complete, consistent inventory. A desktop host must
inspect its own connection.

With `include_schema=true`, `inspect_inventory` returns the advertised
`inputSchema` and `input_schema_sha256` when that tool is visible to the
server request. Compare them with the same tool on the host's own listing.
`doctor --inspect-tool` reports the fingerprint from its own SDK listing.
The digest covers compact, ASCII-escaped JSON with sorted object keys.
A matching name can have a different parameter or action contract.

After an activation, deactivation, or reset, an inventory reader receives a
`refresh_request` containing the standard MCP `tools/list` method and its
parameters. Send it on the same connection. When the selection specified a
project, the request preserves its resolved identifier in `params._meta`.
Follow each `nextCursor` using the same parameters, then update the host's
callable inventory. A changed selection emits `notifications/tools/list_changed`.
Repeating the same selection can still return a refresh request.

The selection result reports the server's advertisement. The calling application
owns the conversation and decides when to start a model turn. A host that uses
a fixed inventory also controls when it refreshes its bindings. Compare its current
filtered names with `inspect_inventory` before calling the selected tool by
its ordinary name. When inventory read permission is absent, the selection
response omits the refresh request and its project metadata.

## One catalog projection

`Server/src/services/registry/action_catalog.py` projects registered tool signatures,
focused `CAPABILITIES`, existing `ACTION_RULES`, annotations and discovery guidance
into a shared catalog. Tool registration owns action membership and schemas.
Action contracts own their existing required/forbidden inputs. Catalog guidance
adds intent descriptions for ambiguous routes and preserves conservative effects
for operations with callbacks or mixed behavior.

Catalog browsing, exact descriptions, lexical search metadata and activation
readiness lookups consume this projection. New registered actions are included
automatically. Explicit intent guidance must name existing actions and parameters,
which the catalog tests check. An action with `purpose_source="identifier"` uses
its name as a short label and the enclosing tool description for context.
`effects_scope="tool"` indicates conservative tool-wide effects. Known required
parameters on cards supplement conditional requirements in the full live schema.

For reviewed observations, `observation.source` names the origin of the data.
Use `observation_source="scenario_job"` with
`required_values=["scenario_job.outcome"]` to find the reader for an existing
Editor Play Mode run. Supply its exact `job_id` and match the returned ID.
Starting a scenario returns a handle. A terminal outcome records that run's
result. For a particular gameplay effect, check the relevant runtime step and
its expected state. Use the build-bound report for standalone Player evidence.

`values` lists stable evidence IDs. Each ID names a field relative to a successful
result's `data` object unless `wire_paths` maps it to a route-specific field.
Read `conditions` before claiming evidence. Tool routes include fixed `arguments`
and input names the caller must supply in `required_parameters`.
`observation.predicates` tests the returned evidence independently of those
invocation prerequisites. Evaluate `all` clauses and the requested value's
`by_value` clauses on one successful reply's `data` object. Without a
value-specific clause, its declared wire path must exist and be non-null.
Python consumers can call
`services.registry.observation_predicates.evaluate_observation(observation, reply, required_values)`
to receive a boolean for each requested value. A fresh boolean `false` is a
valid compilation activity observation. A stale snapshot cannot establish it.
An older Editor can answer a direct readiness check without a native timestamp.
Its reply can establish that the Editor responded. The server returns
`observed_at_unix_ms=0`, `staleness.is_stale=true` and `staleness.age_ms=null`
for the undated scene and compilation fields. A cached copy also leaves readiness
unverified. Starting a test run requires a dated, stable compilation state.

Paths are dot-separated object keys. `equals` uses exact type and value,
`one_of` checks literal strings, and `type` checks the specified JSON type or
format. `hex32` is a 32-character lowercase hexadecimal identifier.
`single_item_equals` requires a one-element integer array equal to the integer
at `other_path`. `timestamp_lte` compares two nonnegative integer timestamps.
`ordered_hits` checks at most 128 rows, consecutive integer ranks starting
at zero, the total, and the truncation flag. A truncated positive result
establishes the returned prefix only. A successful empty query has zero total
and no truncation. A refused or unattempted query supplies no order.
Earlier declarations that specify conditions only in prose require manual
interpretation. The evaluator leaves their conditional facts unconfirmed.

`unavailable` names evidence this operation cannot supply. Catalog cards, exact
descriptions and matching search routes expose the same observation record.
Tools-only clients can also inspect `_meta["io.github.ykh09242.unity-mcp/action-observations"]`
in `tools/list`, keyed by action. Corresponding resource and template listings
carry the record under `_meta["io.github.ykh09242.unity-mcp/observation"]`.
The tool description names the direct action for clients that hide metadata.

Tools-only clients can select the fixed read-only tools `get_game_view_size` and
`inspect_shader_graph` directly. Each advertises the singular observation record
in its tool metadata. These tools require the corresponding parent in the same
Editor and client selection. The graph tool takes a required `path` and optional
`page_size` and `page_number`. Neither tool accepts an action selector.

| Requested observation | Operation | Source and scope |
| --- | --- | --- |
| Scene camera inventory | `inspect_scene_cameras` or `mcpforunity://scene/cameras` | `editor_live`. Count the entries in `unityCameras` and `cinemachineCameras` and read their names. Both routes use the selected Editor's native inventory and its resource permissions. |
| Pointer hit order | `inspect_ugui_hit_order` or `manage_ugui.diagnose_raycast` | `editor_live`, `pointer_hit_order`. The mixed action binds `allow_custom_filters=false` and `strict_read=true`. Supply a scene RectTransform and bottom-left Game View pixel position. Check the observed policy, ordered hits and truncation. |
| Active scene name and path | `scene_inspect.get_active`, `manage_scene.get_active` or `mcpforunity://editor/state` | `editor_live`, `active_scene.name` and `active_scene.path`. Use the route's wire paths. For a snapshot, check staleness. |
| Current compilation activity | `inspect_editor_state` or `mcpforunity://editor/state` | `editor_live`, `compilation.is_compiling`. Requires a fresh snapshot with a boolean value. |
| Attributed compile outcome | `get_compile_job` | `compile_job`, `compile_job.outcome`. Supply the existing `compile_id`. Check the returned outcome for a finished, attributed result. |
| Current Game View pixels and preset | `manage_editor.get_game_view_size` or `mcpforunity://editor/game-view-size` | `editor_live`. Use `render_size.width` and `render_size.height` for pixels. `current_size` identifies the preset, which may be an aspect ratio. An existing Game View is required. |
| Saved Shader Graph structure | `manage_shader.inspect_graph` or the `shader_graph_structure` template | `asset_file`. The selected Editor reads the named file. Counts cover the whole graph. Node types, edge endpoints and property summaries are paged. |
| Shader source text | `manage_shader.read` | `asset_file`. Reads one source page from a named `.shader` file. |
| Imported shader passes and compiler messages | `manage_shader.diagnostics` | `imported_asset`. Reads imported pass information and Unity's cached compiler observations. |

For unsaved Shader Graph node and edge counts, select the `editor_live` source
and the existing-window read described below. The saved graph action and resource
template supply the serialized structure.

Intent guidance is targeted at routes where the action name obscures different
outcomes. Build cards distinguish observing a non-profile `plan`, repeating its
inputs with `expected_plan_sha256` for `build_from_plan`, and an unguarded `build`.
Mixed actions describe their input-dependent effects: build settings and scene
lists can read or write; output cleanup previews unless `dry_run=false`.
Prefab cards distinguish callback-bearing `preview_only` inspection from a
retained root-edit preview and its one-attempt apply token. Scene field and
hierarchy previews identify their supported targets and apply alternatives.
Asset reference previews identify bounded scan coverage and the optional
`reference_revision` guard on move/delete. Shared focused and legacy routes use
the same intent guidance. These cards do not grant permission or replace the
exact schema, and preview wording alone does not imply a read-only effects hint.

## Browsing and execution

- The live catalog includes selectable built-ins and tools advertised for this
  request, including server utilities. The exact description uses the currently
  exposed schema when available. The resource branch lists metadata and never
  reads the resource. It omits Game View size and Shader Graph routes when the
  selected Editor's parent tool is known to be unavailable. An unpublished
  Editor tool catalog leaves readiness unobserved. Offline discovery uses local
  declarations.
- `catalog` with `group="GROUP"` returns tool descriptions. With `tool="NAME"` it
  returns action cards and the enclosing tool description. Select one scope per
  call. Pages accept `limit` 1..20 and nonnegative `offset`. Follow `next_offset`
  while more relevant operations remain to be inspected.
- An action card's `invoke` contains the exact tool and action selector. Complete
  it with observed inputs. `describe` with `operation` binds that action in a copy
  of the full schema while retaining conditional constraints. Unknown selections
  fail explicitly and descriptions preserve the registered schema.
- Choose the action that can produce the requested evidence. A direct uGUI event
  tests a target's handler. A pointer hit-order query inspects occlusion. Raw
  mouse or touch simulation follows the supported input path and needs a separate
  observation of the resulting game state. When delegating, pass the selected
  Editor, observations already made and the evidence still needed.
- `advertised` reports visibility in this MCP context. `readiness="unobserved"`
  leaves package availability, project state and permission checks to the existing
  runtime workflow. Catalog requests perform local reads.
- `tool catalog`, `tool catalog --group GROUP` and `tool catalog --tool NAME` expose
  the same offline catalog. CLI pages support `--limit` and `--offset` and always
  emit complete JSON. `tool describe NAME` inspects the actual connection schema.

## First search for an observation

Interpret the user's request in its own language and select `observation_source`
or `required_values` from the advertised `search_unity_tools` schema.
Use `editor_live` for live Editor state, `asset_file` for saved contents and
`imported_asset` for Unity's import results. For example, a request for current
Game View dimensions maps to this first call:

```json
{"observation_source":"editor_live","required_values":["render_size.width","render_size.height"],"route_surfaces":"tools"}
```

Every returned route declares the selected origin and all requested fields.
A saved graph search can require `nodeCount`, `edgeCount` and `nodes` together.
For counts from an open Shader Graph, select `editor_live` and request
`nodeCount` and `edgeCount`. Inspecting the identities or properties of
unsaved nodes still exceeds what the live reader exposes.
The optional original `query` is retained as context. Evidence selection is
independent of its wording and of `catalog_query`. Structured responses report
`matching="observation"` and `matched_query=null`. In a live request, tool
matches use the currently advertised inventory. A listed resource or template
still requires its normal selection, permissions and successful read. Values
describe potential evidence. For example, a shader source read supplies either
text or base64 data according to the requested encoding. Requiring both
representations in one call yields no match. Inspect the returned values after a read.

Offline CLI equivalent:

```sh
unity-mcp tool search --observation-source editor_live --required-value render_size.width --required-value render_size.height --route-surfaces tools
```

The calling agent chooses the fields. CLI and SDK tests exercise that boundary
with the same field selections across request languages.

## When no route supplies the evidence

An empty `route_groups` includes `no_match.reason` and a bounded list of
`alternatives`. These alternatives describe what the available route can actually
return. Their source, observed fields, required inputs and unobserved readiness
remain explicit. They do not fulfill the original request.

| Search selectors | Reason | Interpretation |
| --- | --- | --- |
| `editor_live`, `unsaved_graph_structure` with the saved graph reader visible | `explicitly_unavailable` | The saved graph reader explicitly excludes unsaved edits. Its `asset_file` structure is a possible separate observation. |
| `editor_live`, `nodeCount` with only saved-file graph counts declared | `wrong_source` | The available counts describe the saved asset. |
| `contents` and `encodedContents` | `incompatible_combination` | The source reader supports one encoding per invocation. |
| A valid evidence ID with no applicable declaration | `undeclared_evidence` | The current inventory cannot establish support. |
| Unmatched catalog text | `lexical_miss` | Text matching did not establish support or its absence. |
| A match excluded by intent, invocation surface or visibility | `no_visible_route` | The current selection has no eligible route group. |

Alternatives use the same registration, advertisement, intent and surface scope.
`limit` applies after grouping equivalent reads. JSON includes
`undeclared_values`, `excluded_values` and `alternatives_truncated`.
The text CLI prints each alternative's source, actual values and binding.

## Distinct route choices

Read `route_groups` in structured and lexical search. Each group contains a
`representative` and any `alternatives` usable through the requested surfaces.
Choose `route_surfaces="tools"` for clients that can only call tools,
`"resources"` for fixed URIs and resource templates, or `"both"` for both
surfaces. The default is `"both"`. The strongest matching route ranks the
group. When several tool bindings give the same evidence, a host-confirmed
tool takes precedence over an unknown tool. Otherwise the dedicated read
precedes the bound parent operation where both are advertised.

Search groups declared equivalent reads, including the camera inventory,
Game View size and the saved and open Shader Graph inspections,
before applying `limit`. `total_route_groups` and `route_groups_truncated`
describe the bounded group page. A live search omits unadvertised tools from
groups and omits an equivalent resource when its registered parent tool is
known to be unavailable. Searches use catalog metadata and do not test or
change the selected Editor. All routes retain their normal admission checks.

Since MCP 2025-06-18, a search result includes a `resource_link` content block
for each distinct advertised, fixed URI in the returned groups that can be
opened without request metadata. For a project-bound route, use its structured
`read_call` and include `params._meta` in the `resources/read` request. For
example, this keeps a camera inventory read on the Editor selected for search.
With `route_surfaces="tools"`, use the representative tool binding. Unbound
templates stay in the JSON until the client supplies their arguments.

Use the binding on the chosen route. For Shader Graph, the tool takes a
full `Assets/*.shadergraph` path as `path`. The resource template uses the
same path encoded as one URI segment in `encoded_path`. Both take
`page_size` and `page_number`, and both return whole-graph counts alongside
paged collections. The mixed tool also takes the bound `operation` as its
`action` argument. Game View size needs an existing Game View. Each
observation is scoped to the selected Editor.

The legacy `routes`, `results`, counts and ranking are independent of the
group surface selector. Existing clients can continue consuming those fields.

## Lexical compatibility

`manage_tools(action="search", query="original task", catalog_query="English task terms")`
and `tool search QUERY --catalog-query "English task terms"` remain available for
lexical shortcuts and existing callers. Queries accept 1..512 characters and
limits accept integers 1..20. Search retains the original `query`, reports the
`matched_query` and declares `matching="lexical"`. Names, source aliases, actions
and published descriptions contribute to deterministic ranking. Each matched word
contributes once per candidate at the weight of its strongest field.
Every search includes the same navigable group purposes and resource entry for
this inventory, including when a partial lexical match is irrelevant. The
agent can follow those selectors directly in any request language. A miss
or an isolated shared term such as `UI` returns `recommended_action="browse_catalog"`.
`match_basis` describes the first route's lexical evidence and each route lists its
`matched_terms`. Words found in more than a quarter of the current inventory
do not corroborate a route. The remaining overlaps appear in `distinctive_terms`.
An exact identifier is sufficient to inspect a candidate. Word
overlap measures spelling and carries no claim about the user's intended outcome.
The older `next_action` field
retains its tool-only lexical retry hints for existing clients. `routes`
reports bounded lexical matches for operations and resources. The optional `catalog_query` supplies
terms for callers using the lexical shortcut. Browse the complete
catalog when candidate meanings fail to satisfy the requested outcome.

Supply `intent="observe"`, `"interact"` or `"edit"` after interpreting the request.
Search filters `routes` and passes the intent to its group selectors. The legacy
`results` list retains the raw tool matches. `catalog` accepts the same intent
with one tool or tool group and pages through classified actions even with no
matching words. For example, browsing the UI group for `observe` includes the
pointer hit-order diagnostic. Browsing the input tool for `interact` includes
direct event dispatch. Read the selected card's evidence and callback limits.
Unclassified actions remain in ordinary browsing. The CLI exposes both filters
as `--intent`.

An observation can require a callback or an external request. The menu declaration
reads (`inspect` and `exists`) leave validation callbacks untouched. The separate
`evaluate_availability` action can run them. A marketplace model preview fetches
metadata, while starting a Timeline preview operates a scene director. These
distinctions use the installed operations and their contracts across request languages.

For AI Navigation, request `navigation.module_available` and
`navigation.package_available` together with source `editor_live`. For Project
Auditor the selectors are `project_auditor.api_supported` and
`project_auditor.rules_available`. Each field accepts a native boolean result.
A successful `false` establishes unavailability for that field. A missing field
or a refused tool call leaves it unknown.

Tool and action maturity describe support status independently of visibility
and runtime readiness. Official skill links retain their reviewed immutable
revision and provide supplementary guidance. The catalog and its hints are
independent of the existing admission, permission and retry mechanisms.

## Public MCP contract snapshots

`tools/generate_docs_reference.py` also generates
`Server/tests/fixtures/public_mcp_contracts.json`. An isolated subprocess starts
the actual FastMCP tool registry with a fixed full discovery profile, local
in-process transport, no selected Unity project and no hosted availability
catalog. It observes real `tools/list` for modern `2026-07-28` and legacy protocol
variants. It invokes no Unity tool. The snapshot records advertised input/output
schemas and annotations; schema prose annotations are excluded while machine
property names, defaults and enum values are preserved.

The existing `--check` command checks this snapshot alongside reference pages.
Failures list bounded JSON paths and distinguish added fields from potentially
breaking changes, including removed tools, changed schemas, enum choices and
required inputs. The classification is conservative: review the actual diff
before treating an addition as compatible or a reported change as intentional.
After reviewing a deliberate contract change, regenerate with the existing
generator and commit the generated fixture with the source change.

## Choosing an operation across languages

For a request in any language, use an advertised operation directly when its
source, effects and arguments fit. When ranked search includes `query`, pass the
original wording within the 512-character limit. For example, choose
`observation_source="editor_live"` and
`required_values=["console.entries"]` to discover a paged Console read.
To get errors only, add `types=["error"]` to the returned arguments. Copy user
filter text, object identifiers and asset paths verbatim. On a lexical-only
host, place English action and target terms such as `console errors` in
`catalog_query` if advertised, or browse by intent. For an unknown menu
path, read `mcpforunity://menu-items` and use the returned spelling.

## Inspecting an open Shader Graph

`inspect_open_shader_graph(path)` and `manage_shader(action="inspect_open_graph", path=...)`
take the full project-owned `Assets/*.shadergraph` path. They inspect existing
windows in the selected Editor without opening, focusing, importing or saving a graph.
The selected asset GUID and the in-memory model GUID must agree.

| Status | Evidence |
| --- | --- |
| `open_model` | `nodeCount` and `edgeCount` from the matching in-memory model, including unsaved edits. `hasUnsavedChanges` is the window's reported flag. |
| `no_matching_window` | The asset path has no current GUID or no open window matches it. |
| `open_model_unavailable` | A matching window exists, but its model is unreadable or ambiguous. |
| `window_lookup_unavailable` | The installed APIs or window-search limit prevent identifying a matching window. |

For saved, paged node and edge identities, use `inspect_shader_graph` with the same path.

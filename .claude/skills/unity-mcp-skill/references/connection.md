# Connection, Routing And Setup

## Capability Discovery

Call `search_unity_tools(selection="agent", limit=20)` to see the
public family directory for this connection. Follow every `next_offset`, select
families by the requested outcome, and repeat the call with each exact `family`
ID. Read every operation page before choosing. A focused tool can expose actions
from a shared family. Compare the inputs and effects of each callable binding.
Resources and templates have their own family IDs. Preserve the target and host
scope across pages. Use the complete original request in your own context.
If the full request fits the 512-character limit, you can pass it verbatim in
`query`. Omit `query` for longer requests.

Use the returned `next_call` to continue on the same connection. For a family
directory, add the chosen ID as `family` to `open_family.arguments`. Follow the
selected row's `describe_call` to inspect its inputs. When you have only a tool name,
call `manage_tools(action="describe", tool=name)`. Follow `next_call` for more
choices, then invoke the chosen `operation_choices` entry with its supplied
arguments. A tool without a selector can be described by name alone. If the
tool has no operation for the requested effect, compare other published routes.
Read `operation.input_fields` for the
selected action's input shapes and `input_variants` when present. Fields in
`other_tool_parameters` have no confirmed membership in this action.
A concrete resource's `read_call` contains its URI and project binding.
Use `manage_tools(action="catalog", group="skills")` for skill files published on
this connection. Invoke a row's `preferred_read_tool` or `read_tool` with its supplied arguments
to receive the document through the current tool connection. Resource clients
can follow the row's `read_call`, or use `resources/list` and pass the listed
URI and applicable project selector to `resources/read`.
Open a host-installed skill through the host's own skill loader. Use
`resources/templates/list` for parameterized resources.

Use `selection="ranked"` for lexical or evidence searches. `catalog_query`, `intent`, `observation_source` and `required_values` belong to ranked search. Family IDs and pagination belong to agent browsing. On a mode conflict, use the returned `search_retries` entry that preserves the requested evidence, target and host scope. If the action and its verification need different evidence, find each route separately.

Interpret the user's goal in its original language and use the complete built-in catalog to select an operation by meaning. Compare the requested outcome, target type, observation versus mutation, input requirements and effects. Preserve exact tool, API and package identifiers.

```json
{"tool":"manage_tools","params":{"action":"catalog"}}
```

The root index contains every registered built-in tool name grouped by domain, including tools currently hidden from the client. Browse a relevant group for tool descriptions, or select a known tool directly for its actions.

```json
{"tool":"manage_tools","params":{"action":"catalog","group":"vfx","limit":20}}
```

```json
{"tool":"manage_tools","params":{"action":"catalog","tool":"manage_shader","limit":20}}
```

Group and tool selectors are mutually exclusive. Their pages accept `limit` from 1 to 20 and a nonnegative `offset`. Continue with the returned `next_offset` until the relevant operations are covered. The root group index is complete in one response. Related tasks may span several groups. An empty lexical search result can still be resolved through this index.

Each action card contains an exact invocation selector, purpose, known required/forbidden parameters, maturity and effect hints. `purpose_source="identifier"` means the action name supplies its short label, so interpret it with the enclosing tool description. `effects_scope="tool"` retains conservative tool-wide hints. Conditional requirements remain in the full schema and parameter descriptions. The action card's `invoke.arguments` is a selector to complete with the observed inputs.

```json
{"tool":"manage_tools","params":{"action":"describe","tool":"manage_shader","operation":"inspect_graph"}}
```

`describe` includes the full schema by default and accepts `include_schema=true` for a single tool. It binds the selected action in a copy of the full live schema and retains its other constraints. For actionless tools such as `capture_prefab`, omit `operation`. Unknown tool/action names fail explicitly. `advertised` reports this MCP context's visibility, and `readiness="unobserved"` requires a project-specific check when relevant. Resolve selection and permissions through the existing workflow below.

For uncertain inputs, fill the inner `arguments` of the returned
`operation.prepare_call` using the selected fields. Submit the draft on the
same connection and project. Inspect `adjustments` and invoke the returned
`prepared_call` through its own tool when `ready=true` and it fits the request.
For verbatim edits, locate the intended value in the original request before drafting.
Use delimiters, sentence structure and any protected neighboring text to determine
where the value ends. Keep punctuation and whitespace inside the value. If two
readings remain plausible and would save different values, clarify before writing.
See `operation.prepare_exact_text.example` for the outer prepare fields. Set
`query` to the unchanged original and pass `exact_text` alongside `arguments`,
for example `[{"path":["edits",0,"newText"],"expected":"Confirm!"}]` for a text edit.
Use object keys and zero-based array indices relative to the draft. Compare the
preview and an independent saved readback with that source span.
`exact_text_evidence.source_ranges` locates each selected value in the original
query by zero-based Unicode code point offsets, with an exclusive end. A null
entry means the same value occurs more than once. Use the surrounding request
to decide which characters belong to the replacement before applying the edit.
Preparation can bind the supplied original text and cap annotated page sizes.
It checks the input schema only. Permissions, current target IDs, Unity
availability and the resulting state are checked at invocation and readback.

The offline CLI provides the same catalog through `tool catalog`, `tool catalog --group GROUP` and `tool catalog --tool NAME --limit 20 --offset 0`. It emits complete JSON in every output mode, with offline advertisement and readiness left unobserved. Use `tool describe NAME` for the actual connection's schema.

For a known identifier or a lexical shortcut, `manage_tools(action="search", query="original task", catalog_query="English task terms")` and `tool search QUERY --catalog-query "English task terms"` remain available. When supplied, both query fields accept 1..512 characters and `limit` accepts 1..20. The optional `catalog_query` supplies translated catalog terms while preserving the original request. Search reports `matching="lexical"`. Return to catalog browsing when its candidates fail to match the intended outcome.

Use the client's tools/resources/template inventory; do not invent prefixed names such as a particular client's `mcp__...` binding. The names below identify server capabilities, not names to assume are already callable.

The default local `core` profile starts with the core group and the groups containing registered focused capabilities. Use the public bindings already present in the first listing for edits and readbacks. An explicitly configured `--tool-groups core` starts with just the core group and always-visible controls. Combined tools such as `manage_scene`, `manage_gameobject`, `manage_asset`, `manage_prefabs`, `manage_camera`, `manage_graphics`, `manage_physics` and `manage_ui` belong to the optional `legacy` compatibility group. Prefer the focused schema; activate `legacy` explicitly only when an existing integration needs its combined actions. Other optional groups are named in [tools-reference.md](tools-reference.md).

If a tool is absent, check its group and the selected Editor's enabled tools. When advertised:

```json
{"tool":"manage_tools","params":{"action":"list_groups"}}
```

Check `list_groups.discovery.selection_supported` before changing selection. Activate only the group or tool needed for the request when supported, then refresh the client's actual callable inventory:

```json
{"tool":"manage_tools","params":{"action":"activate","group":"asset_gen"}}
```

Modern selection requires a supported project-bound stdio connection or a verified SDK principal and resolved project. The existing HTTP API-key layer does not supply that principal. Legacy selection follows the connection and is lost on reconnect. Follow the returned discovery reason rather than inferring support from the transport name.

Successful activation changes the server selection; `client_inventory_status: "unconfirmed"` means the host's current-turn call list has not been verified. Do not invent a function binding or repeatedly activate a tool after the server has accepted it. For a fixed client inventory, check whether an already callable tool or advertised resource can provide the requested result in the same scope. Use `manage_tools(action="inspect_inventory", tool=...)` to compare server advertisement with the host’s observed names when needed. Supply `host_tool_names` only for a complete inventory, or `host_tool_evidence` for bounded exact-name checks. If changing setup is in scope, choose **Tools > Advanced connection options > Startup tools > Full**, restart the local server (or regenerate stdio configuration), then reconnect after enabling the desired Editor tools. Manual servers support `--tool-profile full` or `UNITY_MCP_TOOL_PROFILE=full`. The setting does not override a remote server, Editor availability, consent or optional-package requirements.

An activated group can still be filtered by the selected Unity Editor's per-tool toggle. If
the user wants that capability, have them enable the specific tool in the Editor's MCP Tools
settings; do not reset the entire catalog or edit preferences to bypass consent. For a local
server, the exposed sync action can then refresh visibility from that Editor:

```json
{"tool":"manage_tools","params":{"action":"sync"}}
```

After selection, use the returned `refresh_request` to list the tools on the
same connection and project. Follow the MCP list cursor to the end. The host
controls which bindings it exposes to its agent. A fixed inventory can require
the user to reconnect.

Hosted sync is unavailable. Unity
pushes its enabled catalog through the authenticated plugin session, and session group
activation cannot grant a tool absent from that catalog. Resolve the Editor toggle/catalog
or authentication problem instead of repeatedly activating a group.

Project custom tools may appear directly in the host's callable inventory. When the current resource list advertises `mcpforunity://custom-tools`, read it for the scoped names and parameter schemas used by `execute_custom_tool`. Hosted mode exposes the authenticated user's enabled project tools through this scoped catalog and dispatcher. Supply the selected `unity_instance` and preserve its schema, availability and permission checks. Call built-in tools through their advertised bindings. Verify each binding against the host's callable inventory.

## Recover an interrupted call

When `get_execution_receipt` is advertised and its `describe` action reports an
enabled store, use `prepare` with that store and the exact project hash before
an edit whose acknowledgement matters. Save the returned `request_meta` and
`lookup` before the original call. After a lost response, use that read-only
lookup and verify the requested property or job in Unity. An unknown outcome
requires further observation before repeating an edit.

## Check Installed Skill Contents

After a package update, open the Unity MCP Skill Installer, select **Installed package** and the agent's actual skill destination, then choose **Preview package skills**. The preview compares local file contents with the package-pinned source revision. It reports `not_installed`, `current`, `update_available` or `customized`, together with the compared and previously recorded commits. A copied folder can match even when its previous revision is unknown.

Review the path groups before applying. Local modifications and additions appear as preserved files or conflicts. A recorded revision alone cannot establish content consistency after a partial sync. `current` describes the preview snapshot, and applying an older preview revalidates the local files. Agent clients may need a new chat or reload to use updated instructions. The server's advertised skill resource provides the bundled reference for its running version.

## Select The Project

Read `mcpforunity://instances` to identify the project. If the host exposes only
tools or its resource list is empty, call `manage_tools(action="list_instances")`
on the Unity MCP connection, omitting `unity_instance`. It reads the same
authorized inventory. A successful empty list confirms zero visible Editors.
On failure the inventory is unknown. Match the requested project to its full
`Name@hash` and use `inspect_editor_state` to check its readiness.

Modern tools route explicitly with `unity_instance` on every request; modern resources use `_meta.unity_instance`. Modern `set_active_instance` refuses persistent selection. A sole available Editor can be selected automatically for that request, without creating a stored default.

Only a stateful **legacy MCP session** can store a default through this compatibility call. This is an MCP connection's state, not a Codex chat or agent's private selection:

```json
{"tool":"set_active_instance","params":{"instance":"MyProject@abc123"}}
```

For explicit per-request targeting, an advertised tool schema can include `unity_instance`:

<!-- default-core:start -->
```json
{"tool":"scene_inspect","params":{"action":"get_active","unity_instance":"MyProject@abc123"}}
```
<!-- default-core:end -->

For native resource requests use `_meta.unity_instance`. A client without metadata support can use the resource's advertised tool binding with `unity_instance`. If neither route is available, stop when the target is ambiguous. Keep selectors per request. In a batch place `unity_instance` on the outer call only.

For example, when advertised, call `read_unity_resource` with `{"uri":"mcpforunity://project/info","unity_instance":"MyProject@abc123"}`. Copy the full ID from `manage_tools(action="list_instances")`. Check the JSON in `contents[0].text` for success, compare `data.projectRoot` with the intended absolute Unity root and verify `data.unityVersion`. Keep the ID with that observation. After a reconnect, check the binding and readiness again. A remote path alone cannot establish local file access.

## Concurrent Connections

Keep the intended Editor explicit when parallel agents share a connection. Supported servers and compatible native packages automatically mediate calls against that bound instance; coordination never selects a different Editor to avoid waiting. Older packages retain conservative sequencing with reduced guarantees, rather than inheriting native cross-process protection from the server alone. Inspect advertised coordination support and returned readiness/recovery guidance before relying on it; do not infer support from a version-looking string or a tool name.

`legacy_command_outcome_unknown` means an identical unbound legacy request still has a disconnected owner. Inspect the existing operation and resulting state before choosing recovery; this response does not prove the earlier work failed or authorize replay. A new connection must not be used to take over another client's result.

## Authentication And Failures

Local HTTP/WebSocket launches use `X-Unity-MCP-Token`; hosted mode uses `X-API-Key`. Configure credentials through the client's private settings and the supported Unity setup, never in examples, reports or source control. Automatic local-token discovery is loopback-only. Preserve authentication instead of disabling it to make a request work.

A connection error during domain reload can be transient. Use readiness retry advice with a bounded wait, then reacquire the inventory/target if needed. Repeated auth failures require a configuration correction; retries, changing projects or switching transport are not a substitute.

## Fork Installation And Migration

Only change package/client setup when the user requests setup or migration. The UPM identity is `com.ykh09242.unity-mcp`, displayed as `Unity MCP (ykh09242)`. The initial stable release is `ykh09242-v1.0.0`:

```text
https://github.com/ykh09242/unity-mcp.git?path=/MCPForUnity#ykh09242-v1.0.0
```

Do not co-install the upstream `com.coplaydev.unity-mcp` package: assembly names and asset GUIDs are retained. Remove the old dependency and add the fork in the same requested project, preserving other manifest entries.

The package's `mcpServerSource` pins the same-fork Server subdirectory to a full Git commit. Defaults do not use PyPI or a floating branch. Explicit development source overrides remain supported; do not silently replace them. Fork update checks use `beta` for tagged/SHA installs; explicit `#main` remains intentional and can reference inherited upstream content.

The Editor skill installer mirrors this repository's `.claude/skills/unity-mcp-skill/` subtree at the package's pinned revision into the chosen client's skill directory. The root `unity-mcp-skill/` copy is maintained identically for manual distribution. Sync preserves local edits and files whose baseline ownership is unknown. For a reported conflict, back up and compare the named file with the exact resolved source, merge the intended changes, then preview again; a no-change result does not mean those files were updated. Sync does not authorize other global configuration changes.

---
name: unity-mcp-orchestrator
description: Inspect or edit a connected Unity Editor. Use its listed read_unity_resource({}) for the release's guide. Open a host-installed copy with the host file reader. Covers scenes, assets, scripts and test jobs.
---

# Unity MCP Operator

Operate the user's selected Unity project through the capabilities actually exposed by the client. This skill is distributed with **Unity MCP (ykh09242)**; tool names, C# namespaces and the `mcpforunity://` resource scheme remain compatible.

## Choose The Relevant Reference

- Connection, instance routing, missing tools, authentication or installation: [connection.md](references/connection.md).
- Picking a tool and adapting payloads: [tools-reference.md](references/tools-reference.md).
- Readiness, project configuration, object/component inspection or pagination: [resources-reference.md](references/resources-reference.md).
- C# edits, read-only proposals and native-file handoff: [scripts.md](references/scripts.md).
- Object/material/UI edits, visual checks or asynchronous tests: [workflows.md](references/workflows.md).
- Tests that must preserve an already-running game: [current Play state](references/workflows.md#tests-in-the-current-play-state).
- Editable mesh topology with installed ProBuilder: [probuilder-guide.md](references/probuilder-guide.md).

Load the reference needed for the request. Read the connected release's guide with `read_unity_resource({})` when listed. Older catalogs offer `manage_tools(action="read_skill")`. A path in the host's installed skill list belongs to its file reader. For another published document, follow its `preferred_read_tool`, `read_tool` or `read_call` from `manage_tools(action="catalog", group="skills")`. When using a shared MCP reader, take the server and URI from the same listing. Examples use logical tool names. Check the live schema for the selected binding.

## Keep Context Bounded

- Use advertised capabilities first. For project-defined tools, check this connection's resource list. Read `mcpforunity://custom-tools` only when listed. Discover other capabilities through the advertised tools and resources.
- Start with small pages and metadata-only component queries. Fetch values, full stacks or individual test failures only when needed; stop paging once the target is resolved.
- Keep job IDs/cursors and concise observations for follow-up. Do not repeatedly fetch unchanged full results, execution history or base64 previews. Request images when visual evidence is needed and inspect the image itself.

## Target And Act

Use a known callable binding when its contract fits. When only the tool name is known, call `manage_tools(action="describe", tool=name)` and follow a returned `operation_choices` call for the desired action. If that tool has no suitable operation, browse `search_unity_tools(selection="agent", limit=20)`. Keep the complete request in context and use its wording to choose families. Follow all pages of relevant families, compare targets, results and effects, and follow the selected row's `describe_call`. Use ranked search when filtering by evidence or intent. Check the host binding, permissions and selected project's readiness before acting. [Capability discovery](references/connection.md#capability-discovery)

- Match shader evidence to its source. A saved Shader Graph file and the currently open graph can have different contents. Choose the advertised inspection route for the requested state. For compiler evidence, inspect diagnostics or compile the explicitly selected variant.
- Prefab images use `capture_prefab`. Serialized edit previews use `prefab_contents(action="modify_contents", preview_only=true)` with an explicit observation scope when needed. UI/button interactions use `manage_input` and the existing UI framework's inspection tools.
- Before unfamiliar C# calls, inspect project source or `unity_reflect` for fully qualified types, member signatures, static/instance access and parameter types. Recheck the contract after symbol/member errors.
- For verbatim edits, locate the value in the original request before drafting. Check which punctuation belongs inside the value. Use the selected operation's `prepare_exact_text` example to bind that span to the draft field. Compare the preview and saved value with the same span.
- A pending compilation keeps its original `compile_id` and follows `get_compile_job`.

1. Resolve the target through the Unity MCP connection. If the host's resource list is empty, call `manage_tools(action="list_instances")`, select the matching Editor and verify its state before editing.
2. Inspect the requested target using returned IDs and exact asset paths. Report an asset using the project-relative path returned by the selected Editor. A filesystem link needs a verified project root shared with the client. Check readiness for operations affected by compilation, refresh or a running test job.
3. Apply the requested change with the narrowest suitable tool. A missing optional package is a capability limit, not permission to install it. Enabling a tool group or executing code does not bypass authorization.
4. Verify the resulting state. For scripts, wait for compilation and inspect diagnostics. For visual work, inspect an image when capture is available. For jobs, poll the returned job ID and inspect the actual outcome. Report the executed checks, setup, scope, pending gaps and observed cleanup. Attribute native test counts to runner results and identify isolated probes, substituted dependencies and exercised user interactions.

Independent observations may run concurrently after their inputs and Editor target are fixed. Supported connections coordinate same-instance work automatically; keep create/edit/verify dependencies ordered. See [concurrent calls](references/workflows.md#concurrent-calls-and-coordination) for guarantees and limits.

Do not create a fresh scene, switch Play mode, save unrelated scenes or reset project settings simply to satisfy a template.

For an authorized test in the current Play state, proactively use `execute_code` for runtime inspection, setup or game-specific changes that a dedicated tool cannot express, when it is exposed, enabled in Unity and execution consent is granted. The user need not name the tool again. Preserve the session and verify the outcome; follow the [current-state workflow](references/workflows.md#tests-in-the-current-play-state) before choosing a scene-loading scenario or creating test scripts.

## Boundaries That Matter

- Explicit consent is enforced for `execute_code`, `manage_script`, `execute_menu_item`, `manage_packages`, `manage_build` and `batch_execute`. Script wrappers route through `manage_script`; asset operations also gate script/compiler/plugin inputs. If blocked, describe the requested action and ask the user to enable the relevant consent in Unity. Do not alter preferences or use another handler to evade it.
- Asset writes/imports stay within permitted `Assets/` paths. Traversal, symlinks and junctions are rejected. Registered package assets may be readable where the tool explicitly allows it, not general write targets. Keep GUIDs and unrelated assets intact.
- Batches and many property updates are best-effort, not transactions. Read per-command results; earlier successful changes may remain after a later failure.
- After a timeout or reload, inspect the target/job before repeating a mutation. Retry a read after transient readiness recovery; stop persistent authentication, consent, path or schema failures and report the actionable cause.

---
id: troubleshooting
slug: /guides/troubleshooting
title: Troubleshooting
sidebar_label: Troubleshooting
description: Diagnose installation, authentication, bridge, target, consent, and timeout failures without destructive resets.
---

# Troubleshooting

Work from package import to server, bridge, client, then target. Do not delete project caches or disable safeguards as a first step. [Install And Connect](../getting-started/install.md) is the current setup path.

## Connection checklist

| Symptom | Check and next action |
|---|---|
| Unity is in Safe Mode / package compile errors | Resolve compilation first. MCP cannot operate before its package loads. Capture the first relevant error and Editor/package versions. |
| Local server fails to launch | Verify Unity can find Python and `uv`/`uvx`; inspect `Library/MCPForUnity/Logs/server-launch-<port>.log`. A shell PATH may differ from a Hub-launched Editor's PATH. |
| Port is occupied | Identify its owner; stop only a process you own or choose a free port and reconfigure. The plugin does not terminate unrelated processes. |
| HTTP 401 | Token missing/stale/duplicated: start the server, reconfigure clients, and reconnect. Server restarts rotate tokens. |
| HTTP 403 | Browser-origin headers are unsupported; use a native client. |
| HTTP 415 | Mutating requests need `Content-Type: application/json`. |
| Hosted authentication fails | HTTPS/WSS proxy, private backend assertion, validator contract, API key and user catalog; [remote auth](./remote-server-auth.md). |
| Client has no tools | Review its config format and enablement; reload/reconnect, then check Editor toggles. |
| Server reachable, no Editors | Confirm bridge connection, matching endpoint/transport and no Unity compile/reload failure. |
| Multiple Editors | Use a discovered `Name@hash` per request; [routing](./multi-instance.md). |
| Tool present, operation denied | Review [consent](./security.md), permitted roots, values and work budgets. Visibility is not authorization. |

`GET /health` checks only the process. Verify an Editor by reading `mcpforunity://instances` and its project info. Never share token-file contents, API keys or complete private payloads in diagnostics.

## An edit stopped after its preview

Check the tool history in the client that received the request. When a successful preview
returns `data.follow_up`, its `execution` field identifies the Unity Editor that will
apply the change, when the tool provides that information. If the history ends at the
preview, the Editor has received no follow-up apply request.

Check which project the client opened and which edits its workspace and MCP approval
settings permit. For an authorized edit that matches the preview, use the returned
call through that client's normal approval flow. If the call was already sent, inspect
its reply and read back the requested saved file or live state before attempting it again.

## Verify the actual MCP read path

Run the diagnostic against an exact discovered Editor ID:

```sh
unity-mcp --host 127.0.0.1 --port 8080 --instance 'Project@01234567' --format json doctor
unity-mcp --instance 'Project@01234567' --format json doctor --protocol legacy
```

`doctor` uses its own SDK connection and the existing configured authentication. The default `auto` mode uses SDK discovery and official handshake fallback; `legacy` explicitly uses the initialize handshake. It does not inspect, configure or verify another desktop application's session. To verify the affected MCP client itself, discover resources in that client and read `mcpforunity://doctor` for the intended `unity_instance` in that existing session. Save that client's actual discovery/read transcript; a CLI receipt cannot substitute for it.

The receipt separates MCP discovery, an actual safe Unity read, target identity and immutable server-source comparison. Unity Editor, Unity package, Python server and skill revisions are distinct. A successful read with unavailable source provenance remains `connection_verified: true` and an incomplete result. Restart the affected client's MCP server after changing its source; preserve intentional manual pins. Optional input/recording readiness does not determine connection success.

Exit codes are `0` verified read and matching comparable source, `1` observed failure, `2` invalid doctor input, `3` incomplete/unknown, and `4` missing local SDK dependency. Read the enumerated `reason` and `next_action`; the command performs no repair. Cold stdio may perform existing metadata discovery handshake/ping probes, but the doctor read creates no new authenticated command generation and dispatches no native command. Unknown observations stay unknown.

The CLI bounds its own SDK work and stream teardown. It awaits the existing auth loader under the same original deadline; a timeout sends no HTTP request and discards a later result. An OS-blocked auth-file read itself may outlive that wait, reported separately as `residual_auth_io: unknown`. Existing server discovery/native work follows its existing cancellation limits and may outlive a caller; `residual_server_work: unknown` does not claim native termination. Diagnostic output omits tokens, paths, raw configurations and native error bodies, including in verbose mode. Share the bounded receipt rather than credentials or full private logs.
## Missing observations in the Editor diagnostic bundle

Under **Diagnostics**, **Last check** shows when the connection was tested. A previous session can have a healthy result even if the current connection is unavailable. Use **Test connection** to check the current session. The connection preview reads that observation without contacting the server again. `connection.last_check` is `null` until this window has a result. It then contains only `status`, `age_seconds` and `current_session`. Reconnecting to the same address starts a new session.

Choose **Generate preview** after connecting. The Editor reports known and enabled local tools and resources even when their panels have never opened. If **Reference freshness** is selected and **Reference Graph** (`manage_reference_graph`) is enabled on the connected HTTP bridge, each preview reads the current graph status. This read leaves the graph watcher and indexing jobs as they are. **Copy preview** and **Save preview** become available when the preview is ready and export the exact JSON displayed.

A new graph can report `available: true`, `initialized: false` and `ready: 0` together. The server answered the status request and has no indexed entries yet. The `watching` field reports whether a graph watcher is running for this connection.

| Preview entry | What it means | How to verify it |
|---|---|---|
| `tools.application.stage` | A connected HTTP registration can be pending, awaiting acknowledgement, applied, rejected or unconfirmed. An applied revision records a receipt from the selected connection. Reconnecting clears the previous registration's confirmation. | After registration settles, generate a fresh preview and compare the desired and confirmed revisions. Use the affected client's tool listing to check its own inventory. |
| `graph.available: false` | The preview has no graph observation for this connection. A failed, cancelled or timed-out automatic read reports `graph_status_unavailable`. A successful read includes its capture time and age, even when zero entries are ready. | On HTTP, enable **Reference Graph** in **Tools** and choose **Generate preview**. It waits up to 30 seconds. **Cancel refresh** makes the other selected categories available immediately. **Refresh graph status** retries explicitly and may resume the configured watcher. With stdio, call `manage_reference_graph(action="status")` from the client. |
| `operation.selected: false` | No Activity job is selected. Other jobs may be running. A selected job that has expired reports `selected_operation_no_longer_listed`. | For a particular job, choose **Select a job in Activity**, select its row, then generate another preview. |
| `resources.server_confirmation: "unavailable"` | The Editor enforces the saved resource toggles locally. Its bundle has no acknowledgement of the catalog visible to a particular client. | Run `resources/list` in that client, then read the resource URI you need. |

## Server still uses the previous build after an update

An externally owned stdio server can stay alive after the Unity package changes.
Open **Dependencies** in the MCP window and inspect **Observed stdio servers** after
running a tool from the affected client. It shows the server-reported Python version,
installed source commit when available, last-observed time, and comparison with the
selected pinned server source. Multiple observed stdio processes are listed separately;
these observations do not describe the active HTTP server. Entries become stale after
two minutes without a command and do not prove a process is still running.

The Unity package and Python server use independent version numbers. A build mismatch
is reported only when both source commits are available. Editable/local installations,
unavailable installed-origin metadata, and older servers remain **comparison unavailable**;
an older server may send no build metadata at all. The existing `debug_request_context`
tool also reports the process-frozen version and sanitized build identity. HTTP clients
can inspect the existing MCP initialize server version and `/health` metadata.

### Server source mismatch

Look for `data.source_mismatch_owner` in the CLI receipt. For a direct read of
`mcpforunity://doctor`, send `"include_source_mismatch_owner": true` in the
request's `_meta` object. This field describes the server that answered the
diagnostic. For a shared HTTP endpoint, confirm ownership in **Editor connection**
before restarting.

| Server owner | Recovery |
|---|---|
| `editor_http` | In the owning Editor, use **Stop Server** and **Start Server**. Connect the Editor and clients to the restarted server. |
| `external_http` | Use the terminal, service, or deployment that launched the HTTP endpoint. After restarting it, reconnect the Editor and clients to that endpoint. |
| `client_stdio` | Review the affected MCP client's stdio launch command. Restart the stdio server through that client or its configured launcher, then reconnect. |
| `unknown` or absent | Identify the owning launcher. In Unity, **Stop Server** indicates that the Editor recognizes its listener, and **MCP server managed elsewhere** points to an external process. Review the launch configuration before making any changes. |

Verify the intended source in the owning launch configuration. Use the installed
package's `mcpServerSource` when it is the intended pin. Preserve deliberate
overrides and manually managed entries. Rerun the diagnostic on the same path.

## "No Unity Instances Found"

Check bridge status and read `mcpforunity://instances`. A domain reload can temporarily remove a connection; let compilation/reconnection finish and rediscover. After transport/config changes, reconnect the client. Do not send a write to another Editor merely because the intended one is temporarily unavailable.

## Timeouts and budget errors

Use smaller pages, fewer batch commands, lower capture resolution, or supported asynchronous job polling. Validation/budget rejection should not be worked around by bypassing checks. An error can follow partial writes in best-effort operations, and a timeout after dispatch can leave work running or applied. Inspect actual state before repeating mutations or starting another test/build job; do not assume failure rolled back the project.

## Windows server startup: "Filename too long"

Older server pins use `git+https://...#subdirectory=Server`. That fragment selects
the Python build directory, not a partial Git checkout. Git for Windows can fail
before the server runs because the uv cache path plus unrelated files under
`TestProjects/AssetStoreUploads` exceed its default path limit.

Update the Unity package and use its exact `mcpServerSource`, now a full-commit
GitHub source archive. Clear an unintended **Advanced > Paths and output > Server Source**, then
regenerate stale stdio client configurations and reconnect the client. The
archive still downloads repository sources, but uv extracts/builds them without
Git checkout. No global `core.longpaths`, registry change, shortened project path,
or persistent environment override is required for this default server source.
Explicit Git development overrides still use Git and its platform limits.

This fix concerns Python server installation, not a separate Unity Package Manager
Git failure. Preserve the sanitized failing command and error when reporting one.

## Package Manager: "Error when executing git command" / "not in a git directory"

Check `git --version` in a terminal and ensure Unity inherited the correct PATH. Verify the full [stable package URL](../getting-started/install.md#1-install-the-unity-package). If Git reports an ownership/safe-directory error, confirm who owns the exact project before trusting it; do not trust every repository globally. Keep the reported Git error for diagnosis.

Original report: [@Cherrymocha, upstream #1216](https://github.com/CoplayDev/unity-mcp/issues/1216).

## WSL2: Connecting Claude Code (Linux) to Unity (Windows)

Windows and WSL may have different network namespaces, executable paths and token locations. Start with the same-machine configurator when possible. If bridging them, use a trusted tunnel or deliberately scoped private networking, provide the current local token explicitly, and update it after every server restart. Do not expose an unauthenticated all-interface port or broadly open the firewall to fix discovery.

The earlier upstream port-forwarding recipe predates this fork's per-launch token contract. Its exact network commands are not a current default setup procedure. See [local authentication](./security.md#local-http-authentication) and [manual client configuration](../getting-started/clients.md#manual-client-configuration).

Historical report: [@aollivier82, upstream #712](https://github.com/CoplayDev/unity-mcp/issues/712).

## Codex: `resources/read failed: unknown MCP server`

`mcpforunity://` names a resource, not the client's server registration. List resources first and use the server key exactly as returned by the client. Do not assume capitalization or an exposed tool prefix is the discovery key. Supply resource target metadata when supported; see [routing](./multi-instance.md).

Historical report: [@drewclifton, upstream #1220](https://github.com/CoplayDev/unity-mcp/issues/1220).

## Unity takes focus while tests are running

Set `UNITY_MCP_DISABLE_FOCUS_NUDGE=1` in the **Python server's** environment and restart it to disable local nudges. For stdio, set the server's `env`; for shared HTTP, set the launch environment. Nudges are bounded, require selected-project provenance, and are unavailable in hosted mode. A nudge does not certify that a stuck test recovered.

Related historical report: [upstream #1407](https://github.com/CoplayDev/unity-mcp/issues/1407).

## Client executable paths

If Unity cannot find an executable that a terminal can, use the Editor's path selector with its verified absolute path and restart/reconfigure the client. This commonly affects GUI launch environments and version-manager installations. Use the vendor's current installation guidance for repairing their client; avoid copying an old global uninstall/reinstall recipe into an unrelated environment.

See [uv setup](./uv-setup.md), [client configurators](./client-configurators.md), and [Claude Code CLI](./claude-code-cli.md).

## Historical client and Editor reports

These upstream reports are retained as diagnostic context, not current fork compatibility guarantees or instructions to delete `Library`, replace DLLs, or remove lockfiles. Match the exact versions/error before changing dependencies, and back up the project first.

### macOS: Claude CLI fails to start (dyld ICU library not loaded)

Historical Homebrew/ICU linkage report. Repair the affected client installation using its current vendor guidance, then select the working executable in Unity.

### DLL reference mismatch with Unity AI Assistant package

Historical assembly-version conflict: [@rkroska, upstream #557](https://github.com/CoplayDev/unity-mcp/issues/557). Do not assume dropping another DLL into `Assets/Plugins` resolves the current package graph.

### Unity 6.5: Editor hangs on load and the bridge never connects

Historical pre-release package report: [@100yenadmin, upstream #1219](https://github.com/CoplayDev/unity-mcp/issues/1219). Failure before package load is not proof of an MCP defect; isolate the affected packages in a recoverable copy rather than deleting caches blindly.

## Report a reproducible fork issue

Include the fork package/server versions, installed Git revision, OS/Editor/client, transport, expected versus actual behavior, and minimal sanitized errors. State whether failure happened before dispatch, after mutation, or while polling a job. [Open a fork issue](https://github.com/ykh09242/unity-mcp/issues); use [private security reporting](https://github.com/ykh09242/unity-mcp/blob/beta/SECURITY.md) for vulnerabilities.

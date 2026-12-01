# Preflight refresh policy confirmation

Package `73d7441da` pins server `0d1c79ef9` and skill `dda51947d`. Both releases were tested with the same 13 sealed requests across 11 languages. Each agent received the original request as its only task-specific input. The installed Codex CLI `0.172.0` used `gpt-6.2-sol` at medium reasoning effort with an isolated Windows Unity `6000.0.69f1` project. [Preceding study](reader_ownership_confirmation.md) · [Primary results](preflight_policy_confirmation_results.json) · [Korean results](korean_preflight_policy_confirmation_results.json)

| Package | Catalog | Native target | Completed | Failed tools / calls | Failed wire resource reads / attempts | Failed skill reads / attempts | Host error records |
|---|---|---:|---:|---:|---:|---:|---:|
| `2024b8f8` | Core | 13/13 | 13/13 | 1/143 | 0/4 | 0/22 | 1 |
| `2024b8f8` | Full | 13/13 | 13/13 | 0/158 | 0/0 | 0/23 | 0 |
| `73d7441d` | Core | 13/13 | 13/13 | 0/175 | 0/0 | 0/25 | 0 |
| `73d7441d` | Full | 13/13 | 13/13 | 0/176 | 0/0 | 0/25 | 0 |

Each of the 13 requests reached the model once per catalog, and all 26 edits completed through Unity MCP. All 351 public tool calls succeeded and all 50 skill reads matched the pinned bundle. There were zero failed or missing replies, approval errors, host stderr errors, or pre-dispatch routing errors. The preceding Core host error record refers to its one rejected tool call.

All six UXML turns applied their exact guarded continuation and read back the saved source. The Korean turns preserved the final question mark, visible label, metadata, and protected source bytes. The French Canvas turns accurately reported changes in the open scene, for which the sealed request allowed either save scope. Both Japanese Canvas turns saved the requested order and preserved the reference Canvas and hierarchy. [Frozen Korean request](korean_edit_request.json)

## Refresh policy evidence

All 55 hosted calls with `refresh_if_dirty=false` succeeded across seven tools. Both Turkish collider turns successfully observed the active scene with the option set to `false`, including the Core operation rejected in the preceding cohort. Independent Unity and disk checks confirmed the trigger change stayed in the open scene, with dimensions `2 × 3 × 4` and the scene file preserved.

Separate no-model controls compared both releases on the same operations in isolated Unity Editors. Across both catalogs and both protocol modes, the new package accepted `refresh_if_dirty=false` on the active-scene and asset queries and preserved the pending external change. Omitting the option retained the previous refresh behavior. A separate public-schema comparison checked the 301 tool requests from the preceding hosted cohort and found the old rejected Core call accepted by the new schema. These checks are outside the hosted counts above. [Native and recorded-input comparisons](reader_ownership_confirmation.md#replaying-the-refresh-option-in-unity)

## Commissioning and replay

The four Editor-connected SDK controls passed. Nine capacity probes succeeded while available reservations rose from 76 to 128 in about 46 seconds. Both owned Editors exited, and all 130 shared preference values matched their starting fingerprints.

The public and private `--require-perfect` replays pass. Private replay checked every original submission, its unique workspace receipt and scoped arguments, native outcomes, and disk evidence. All 26 hosted runs negotiated MCP `2025-06-18` and saw Editor-governed inventories of 62 Core or 92 Full tools.

```sh
python tools/experiments/verify_heartbeat_edit_confirmation.py tools/experiments/preflight_policy_confirmation_results.json --require-perfect
python tools/experiments/verify_edit_language_supplement.py tools/experiments/korean_preflight_policy_confirmation_results.json --include-primary --require-perfect
```

## Read-only and reconnect follow-up

The [sealed follow-up requests](read_reconnect_requests.json) use two Editors with independently known, different active scenes. The read-only task asks for both scene names and Play Mode flags. The reconnect task checks the second Editor first on each side of a complete client disconnect. The [earlier hosted read cohort](agent_outcome_validation.md) and [SDK reader controls](reader_ownership_confirmation.md#resource-discovery-and-controls) have separate denominators.

### Hosted actor

Use the Server Python environment. Prepare exactly two disposable Editors visible in one private stdio status directory. Each must have a distinct saved active scene and a stable Play Mode state. Give the runner the canonical Editor IDs and independently known scene names. The manifest command prints the resolved inputs offline. Only the sealed prompt text goes to the model.

```powershell
$python = 'Server/.venv/Scripts/python.exe'
$trial = 'tools/experiments/live_agent_trial.py'
$targets = @('--instance', 'First@aaaa', '--instance', 'Second@bbbb',
    '--expected-scene', 'Entry', '--expected-scene', 'Vault')
& $python $trial read-manifest @targets --profile core --mode modern
& $python $trial run-reads @targets --profile core --mode modern `
    --status-dir D:/PrivateStudy/status --root D:/PrivateStudy/core-modern
& $python $trial score-reads --root D:/PrivateStudy/core-modern
```

`run-reads` submits three Codex model turns. Run it only for an authorized hosted study. Use a fresh private output directory for each Core/Full and legacy/modern combination. The runner commissions the private inventory, records the installed host identity, and takes independent Editor snapshots before and after each case. The read-only case uses one turn. The reconnect case uses two independent host processes and prompts. The second actor receives the two target IDs and must read the state again. The scorer verifies the end of the first client connection precedes the start of a distinct connection.

`score-reads` replays the captured host completions, prompt digests and per-connection JSON-RPC journals without model access. Each phase must return the requested JSON answer and obtain fresh matching Editor-state evidence for both targets. The reconnect phases must observe the requested order. The scorer checks that the observed scene paths and Play Mode flags match the independent snapshots, and that tool use qualifies as read-only or session-local routing. This preservation check covers those observed fields.

The receipt reports model turns, observed protocols, direct `resources/read` attempts, failed replies and unanswered attempts. A successful `inspect_editor_state` or bound reader can provide the same evidence with zero direct reads. The modern arm needs accepted requests carrying the modern protocol metadata. A legacy initialization or requested feature flag alone cannot qualify that arm. The command exits nonzero for incomplete cases and retains their counts.

The capture proxy was also exercised through the installed Codex app-server with an offline model provider. A direct resource read carried `2026-07-28` on the modern connection and used a `2025-06-18` handshake on the legacy connection. The proxy holds a per-process file lock through its lifetime, which lets the harness witness closure even when the host terminates its child before it can journal EOF. This check made zero model submissions.

### SDK control

With two owned Editors connected to the same loopback HTTP server, run the [official client probe](mcp_client_assurance.py) from the repository root:

```powershell
$env:PYTHONPATH = 'Server/src'
& $python tools/experiments/mcp_client_assurance.py @targets --endpoint http://127.0.0.1:8080/mcp `
    --sealed-cohort core --output .work/read-reconnect-core.json
```

Repeat with a Full server and `--sealed-cohort full`. Each connection reads the actual profile and inventory, then requests `mcpforunity://editor/state` with a per-request target. The control verifies auto-negotiated `2026-07-28` and legacy `2025-11-25`. The loopback production-server test with two controlled WebSocket peers completed 4/4 SDK cases per profile with 0/28 failed/attempted direct reads each. Six connections per profile include two reconnect cases. These are SDK controls. The table above remains the recorded hosted study.

On December 1, 2026, a separate Windows native SDK run connected two disposable Unity `6000.0.69f1` Editors to the same HTTP server. Core and Full each completed 4/4 cases over six client connections. Both protocols returned the expected Editor and scene before and after reconnect, with 0/28 failed/attempted direct reads in each profile. The follow-up hosted model cohort has not been run.

# Saved Play Mode scenarios

`manage_play_scenario` saves repeatable checks such as **menu -> Start -> game scene -> player**.
Unity owns the job, condition waits, step results and bounded diagnostics. `run` returns a `job_id`
immediately; `status` reads once. Individual commands never start background polling or replay effects.
The explicit `suite-run` CLI command waits for its own bounded suite and exports CI reports.

See [scenario regression evidence](play-scenario-regressions.md) for optional step performance
budgets and named screenshot checkpoints, saved soak baselines, offline flakiness/visual analysis
and standalone HTML reports. These preserve original native outcomes; offline export is not an
execution success verdict.

See [repeatable scenario workflows](play-scenario-workflows.md) for profile execution, complete
history/UI snapshots, persisted input actions and recording to a review-required draft. The existing
stable `target_id` is available to `wait_object`, `click_ui` and `wait_ui_focus`; input steps
use bounded virtual-device commands.

Select the intended Unity instance. If needed, activate the `testing` group with
`manage_tools(action="activate", group="testing")` after enabling the tool in Unity.

## Author in the Editor

Open **Window -> Unity MCP (ykh09242) -> Play Scenarios**. A scenario is an ordered check such as
**Load a scene -> Click a UI button -> Wait for the game scene -> Check the player**.
Use the same four stages at any window width:

1. **Scenarios**: select a saved scenario or create one. The new-scenario template has four steps,
   empty scene fields and placeholder targets; replace them with your project's actual values.
2. **Edit steps**: name the scenario, then configure its ordered main steps. Each step has its own
   descriptive name and action. Choose scene assets and exact object paths with the scene picker and
   **Use Current Selection** where applicable. Setup, cleanup and advanced settings are optional; configured
   groups advertise their content.
3. **Run**: check validation, choose execution options and start the scenario in the Editor. Suites
   and standalone Player builds are available separately from the primary Editor action.
4. **Results**: inspect the current run, then open previous runs or other evidence when needed. A
   successful start opens this stage. The active run and its cancellation control remain available
   while editing another draft.

Switching stages preserves the draft. Step ordering, duplication and removal remain available.
**Undo** and **Redo** keep up to 50 in-window JSON snapshots; these are draft history, not Unity scene
undo. **Save scenario** persists the definition. Existing names are locked; saving a named copy
refuses to overwrite one. Deletion and switching to a different scenario protect unsaved changes. Friendly
action labels in the Editor retain the existing action identifiers in saved JSON and MCP requests.

Under **Scene checks** in **Edit steps**, **Check scenes and current targets** checks
scene assets and the currently inspectable target capabilities without loading a scene, entering Play
Mode or clicking. Runtime/future-scene targets are marked `deferred`; preflight
success does not establish that the complete game flow will pass. Inspect its stage/index and detail.

Under **Settings**, **Policies & evidence** configures unexpected error handling, a completion quiet
window, cleanup timeout, optional per-iteration memory samples and failure screenshots. Run validates and saves
the draft before starting. Status refreshes every 500 ms only while the job is active. Closing the
window leaves the backend job running; reopen it to inspect or cancel the retained job ID.

Recorded definitions carry `draft: true` and cannot preflight, run or enter a Player bundle. Review
their steps, clear **Recorded draft (review required)** and save before execution; ordinary editing
history and a recorded definition's admission flag are separate.

In **Results**, expand **Saved & Player results**, then **Saved runs**. This reads saved reports on
**Refresh history** and after completion.
Choose two different reports and **Compare reports** to compare status, duration, poll counts and
metric warnings. Rows align by stage, iteration and step index; a warning identifies changed definitions.
This view does not continuously scan report files or query scene objects.

## Define and save

Save this as `menu-start.json`, replacing the scene and hierarchy paths with verified project values:

```json
{
  "name": "menu-start",
  "poll_interval_ms": 250,
  "completion_stable_ms": 250,
  "setup_steps": [
    {
      "name": "Load menu",
      "action": "load_scene",
      "scene": "Assets/Scenes/Menu.unity",
      "timeout_seconds": 30
    }
  ],
  "steps": [
    {
      "name": "Click Start",
      "action": "click_ui",
      "target": "Canvas/Start",
      "timeout_seconds": 30
    },
    {
      "name": "Wait for game scene",
      "action": "wait_scene",
      "scene": "Assets/Scenes/Game.unity",
      "stable_for_ms": 500,
      "timeout_seconds": 30
    },
    {
      "name": "Assert one active player remains ready",
      "action": "wait_object",
      "target": "Player",
      "count": 1,
      "active": true,
      "stable_for_ms": 1000,
      "timeout_seconds": 30
    }
  ],
  "cleanup_steps": [
    {
      "name": "Return to menu",
      "action": "load_scene",
      "scene": "Assets/Scenes/Menu.unity",
      "timeout_seconds": 30
    }
  ],
  "cleanup_timeout_seconds": 30,
  "log_policy": { "mode": "strict", "allowed_messages": [] },
  "metrics": {
    "enabled": true,
    "warmup_iterations": 1,
    "consecutive_increases": 2,
    "managed_growth_bytes": 1048576,
    "allocated_growth_bytes": 1048576,
    "object_growth_count": 0
  },
  "diagnostics": { "screenshot_on_failure": false }
}
```

The first executed step must be `load_scene`: `setup_steps[0]` when setup exists, otherwise `steps[0]`.
Existing definitions with only `steps` remain valid. Each iteration runs setup, main, the completion
quiet window, then cleanup. Scene loads do not reset arbitrary static state or `DontDestroyOnLoad`
objects. Express the game's own reset flow explicitly when repeat isolation matters.

```sh
unity-mcp --instance "MyProject@<hash>" --format json play-scenario save menu-start.json
unity-mcp --format json play-scenario list
unity-mcp --format json play-scenario get menu-start
```

The equivalent save call is `manage_play_scenario(action="save", scenario=<whole definition>)`;
do not supply a separate `name`. Definitions live in `ProjectSettings/MCPForUnity/PlayScenarios` and
can be versioned. Storage accepts at most 1000 definitions, each at most 1 MiB.
See [resource limits](development/resource-limits.md) for steps, suites, repetition, input and evidence budgets.

## Readiness and error policies

Use `wait_ui_focus` to check which GameObject the active uGUI EventSystem selected after normal
navigation input. It accepts one exact `target` or stable `target_id`, optional exact `scene`
scope, and optional `stable_for_ms`. It samples selection without moving it or invoking an event.
A focus mismatch reports the actual selected object and its scene. The Editor and standalone Player
hosts require the optional uGUI backend. For keyboard or gamepad replay, the project must route
Input System actions to its UI module.

The following steps assume the loaded scene initially selects the control to the left of
`Canvas/Confirm` and registers a Boolean state provider named `confirmation_complete`. Prefix them
with the scene load and any game-specific setup needed to establish that initial state.

```json
[
  {"name":"Move right","action":"input","input":{"action":"key","key":"RightArrow","frames":1}},
  {"name":"Confirm has focus","action":"wait_ui_focus","target":"Canvas/Confirm","timeout_seconds":2},
  {"name":"Submit","action":"input","input":{"action":"key","key":"Enter","frames":1}},
  {"name":"Confirmation completed","action":"wait_state","state_id":"confirmation_complete","state_equals":true}
]
```

For the gamepad route, use the same assertions with `input.action: "gamepad"` and
`control: "dpadRight"` and `control: "buttonSouth"` in the two input steps. Run a separate
`click_ui` step with `click_mode: "raycast"` when you also need pointer reachability evidence.
If only pointer activation passes, inspect the initial selection and directional links on its
uGUI Selectable. Correct the relevant link, reset to the same starting state, and replay
the same input definition. Check both the focus step and the subsequent game state assertion.

For `wait_object`, omitted `count` requires a unique path; duplicate paths fail as ambiguous. Explicit
`count` counts all exact-path matches, including inactive ones. All matches must satisfy the requested
activity: `active: true` (the default) requires active objects; `active: false` requires inactive ones.
`count: 0` waits for absence and cannot be combined with active/component/property conditions.

At effective count one, `component` can require an exact full type name. A `property` condition checks a
serialized scalar without invoking reflected getters or methods. For example, after verifying the
actual component type and serialized field in the project:

```json
{
  "name": "Player initialization completed",
  "action": "wait_object",
  "target": "Player",
  "component": "MyGame.PlayerState",
  "property": { "path": "isInitialized", "equals": true },
  "stable_for_ms": 500,
  "timeout_seconds": 30
}
```

Supported equality values are boolean, signed 64-bit integer, finite number and string. Null, arrays
and objects are rejected. A missing/incompatible serialized property fails with an explicit detail.
For Editor/Player parity, use explicit read-only `wait_state` providers instead of serialized-property
inspection; see [state provider authoring](play-scenario-player-assurance.md#read-game-state-explicitly).
`stable_for_ms` on `wait_object`, `wait_scene` or `wait_state` requires uninterrupted successful observations for that
duration; a false observation resets the interval. It cannot observe changes between polls. Clicks and
scene-load dispatches are not retried after execution starts. A temporarily disabled uGUI Button waits
for activation within the step timeout; a missing click handler is a capability failure.

The default `strict` log policy fails on unexpected Unity Error/Assert/Exception logs throughout the
active run, including later coroutine errors and cleanup. `allowed_messages` matches the complete,
case-sensitive message exactly before log truncation. Allow only known intentional messages. `log_only`
records logs without failing for them; directly thrown action exceptions always fail under either mode.

`completion_stable_ms` keeps the job active after main steps, without additional host polling, to catch
late logs before cleanup. Its default is 250 ms; even zero retains the final evaluation's error check.
This is a bounded observation window, not proof that arbitrary asynchronous work has finished. Prefer
an explicit initialized-property condition for game readiness.

### Numeric state and serialized-property conditions

Use `state_compare` instead of `state_equals` to wait for numeric progress that can cross a
threshold between observations. For example:

```json
{
  "name": "progress reached",
  "action": "wait_state",
  "state_id": "load.progress",
  "state_compare": { "operator": "gte", "value": 0.5 },
  "timeout_seconds": 30
}
```

Exactly one equality or numeric comparison is required. Existing `state_equals` and
`property.equals` retain their existing type and equality behavior. Editor serialized numeric
fields accept the same predicate as `property: { "path": "progress", "compare": { ... } }`;
exactly one of `equals` or `compare` is required, including when an extra key is explicitly null.
Player serialized-property inspection remains unsupported; use a state provider for Player parity.

| Operator | Required operands | Condition |
| --- | --- | --- |
| `gte` | `value` | Actual is greater than or equal to value. |
| `lte` | `value` | Actual is less than or equal to value. |
| `range` | `min`, `max` | Actual is within both inclusive bounds; min must not exceed max. |
| `approximately` | `value` and at least one of `absolute_tolerance`, `relative_tolerance` | Absolute error is at most the larger of absolute tolerance and relative tolerance times the absolute target value. |

For `approximately`, an omitted tolerance is zero. Tolerances are finite, nonnegative numbers;
`relative_tolerance: 0.01` means one percent of the target magnitude. At target zero only absolute
tolerance contributes. The exact rule is
`abs(actual - value) <= max(absolute_tolerance, relative_tolerance * abs(value))`.
An explicit zero tolerance requires exact numeric equality. Unknown fields/operators, null,
strings, booleans and action-incompatible comparison fields are rejected.

Operands are signed 64-bit JSON integers or finite binary64 JSON numbers. NaN, either infinity
and integer tokens outside signed 64-bit range are rejected. Mixed integer/number comparison,
subtraction and tolerance multiplication preserve exact mathematical values of these operands;
large integers are never rounded into doubles, and intermediate overflow/underflow cannot create
false matches. A floating JSON literal means its parsed binary64 value, not an arbitrary-precision
decimal. New numeric comparisons promote a serialized float's actual binary32 value exactly:
`0.1f` differs from JSON `0.1` with zero tolerance, while existing float `property.equals` keeps its
original float-conversion behavior. Numeric predicates on boolean/string state values remain
unmet; incompatible serialized fields and nonfinite actual field values fail explicitly.

Numeric observations use the same readiness, timeout, provider identity and `stable_for_ms`
rules as equality. A false sample resets stability, and changes between polls are not observed.
Failure diagnostics retain the predicate and actual scalar; no reflected getter is invoked.

## Run, cancel and inspect

```sh
unity-mcp --format json play-scenario run menu-start --repeat-count 4 --timeout-seconds 300
unity-mcp --format json play-scenario status JOB_ID
unity-mcp --format json play-scenario cancel JOB_ID
unity-mcp --format json play-scenario reports --name menu-start --page-size 5
unity-mcp --format json play-scenario delete menu-start
```

Equivalent MCP calls use actions `run`, `status`, `cancel`, `reports` and `delete`; `reports` accepts an
optional `name`. A caller-generated 32-character lowercase hexadecimal `job_id` on `run` is an
idempotency key. After an uncertain response, inspect that ID before retrying; do not create duplicate
jobs under new IDs. Only one job runs at a time. Unity enters Play Mode if needed and leaves it unchanged
on completion, failure or cancellation.

The Editor retains 20 full reports per kind (jobs and suites). After evicting a full report,
it remembers the ID among the last 256 evictions of that kind in the project's `Library`.
A run request with a remembered ID returns an error that the ID was already used and its full report
has expired, even if the request parameters have changed.
Once the ID leaves that window or the local history is removed, the Editor can accept it again.
Reports evicted before this ID history was introduced cannot be recovered.

For a compact history, pass `page_size` (1-20) or `offset` (0-20) to `reports` or
`suite_reports`. Each row in `data.reports` identifies one terminal run by `job_id` or
`suite_id` and includes its name, status and timestamps. Follow `data.next_offset` with
the same name filter until it is null. Each page reads current history, newest first.
Use `status` or `suite_status` with one ID to read its full report. History calls that
omit both pagination options keep their original full-report response.

The outer `success` means the command was handled. Only report `status: succeeded` means the scenario
passed. CLI run/status return a nonzero exit code for failed, timed-out or cancelled jobs, or report persistence errors;
a processed cancel request and a successful history query return zero regardless of job outcome. JSON output retains the report. While evidence/report saving is pending, status stays `running` with phase `finalizing` and the terminal `pending_status`; keep observing until the final report is available.

Failure, timeout or cancellation skips the remaining main steps and future iterations. If execution
began, configured cleanup runs best effort under its separate wall-clock budget; cancellation can
therefore return a still-running job in `cleaning`. The cleanup budget begins after failure capture resolves; further cancellation does not reset it.
The primary outcome remains intact, with cleanup errors reported separately. Exiting Play Mode or
reloading assemblies after execution starts interrupts immediately and reports cleanup unavailable;
effects are never replayed. An in-flight native asynchronous scene load cannot be cancelled.

Reports include stage/iteration/step index, status, timestamps, poll counts, observations, error state,
cleanup outcome and runner resource release. The log tail holds 50 entries, with message/stack bounds
of 1,024/2,048 characters; unexpected error counts survive tail rotation. Up to 20 terminal reports of
at most 16 MiB each are retained in `Library/MCPForUnity/PlayScenarioRuns`.

## Memory trends and failure evidence

Metrics are opt-in and sampled once after cleanup of each successful iteration. Warmup samples remain
visible but do not contribute to trends. With the defaults, use at least four repetitions: one warmup
plus three comparable samples for two adjacent increases. Every adjacent increase must exceed the
configured threshold; missing/failed samples interrupt a streak. Warnings never change test success
or establish a leak by themselves. No forced garbage collection is performed.

Samples contain managed memory, Unity allocated memory, eligible loaded scene GameObject count, and
the runner's owned subscription/handle counts. They do not count every Unity object, process RSS or
all native allocations. Object inspection is capped at 250,000 entries. Unavailable or incomplete samples
carry an error instead of a misleading zero. At most 100 samples and bounded warnings are retained.

A failed run captures the active scene, target and last observation before cleanup changes the scene.
With `screenshot_on_failure: true`, an interactive, unpaused graphics Editor can capture the composited
Game view at end of frame. Capture waits at most two seconds, caps source dimensions and writes a
PNG sidecar with a maximum 1,280-pixel edge and a 320 MiB file-size ceiling. Textures and callbacks
are released afterward.
Batch/headless/unavailable capture records `screenshot_error` without replacing the primary failure.
Retention deletes the report's owned PNG with its JSON. This is diagnostic evidence, not pixel matching.

## Stable targets and raycast clicks

Add a **Play Scenario Target** component to an intended scene object or prefab and assign a unique
`TargetId`. Use `target_id` instead of `target` in that step; the Editor target selector and **Use Current
Selection** can read an existing marker without modifying the scene. IDs use
`[A-Za-z0-9][A-Za-z0-9_.:-]{0,127}` and survive hierarchy renames or reparenting. Resolution is scoped to
the active scene, includes inactive objects and rejects duplicate IDs. An ID condition accepts only
omitted count, zero or one. The existing hierarchy-path selector remains supported.

```json
{
  "name": "Start through the visible UI",
  "action": "click_ui",
  "target_id": "menu.start",
  "click_mode": "raycast",
  "timeout_seconds": 15
}
```

`click_mode` is `direct` by default. `raycast` checks the target's screen-space center against the
configured EventSystem raycasters, waits while the target is blocked or temporarily unavailable,
and dispatches pointer events only when the hit resolves to the intended handler. Once dispatch
starts, the click is never retried. This is simulated EventSystem input, not OS mouse injection or a
standalone Player launch by itself. It needs a suitable uGUI Canvas, GraphicRaycaster and EventSystem; preflight
cannot establish that future runtime geometry will be clickable. Pointer dispatch is synchronous;
a Graphic created during a callback may not enter native raycast results until the next frame.
Use follow-up readiness steps when the click creates new UI.

The implementation follows the [uGUI EventSystem API](https://docs.unity3d.com/Packages/com.unity.ugui@1.0/api/UnityEngine.EventSystems.EventSystem.html)
and [Unity's input-module source](https://github.com/Unity-Technologies/uGUI/blob/main/com.unity.ugui/Runtime/UGUI/EventSystem/InputModules/StandaloneInputModule.cs).

## Assert registered resource release

Enable `resources` to fail when newly registered resources remain after an iteration's cleanup:

```json
{
  "enabled": true,
  "max_scriptable_objects": 0,
  "max_subscriptions": 0,
  "max_handles": 0
}
```

Integrate the opt-in runtime tracker at the game's actual ownership boundaries:

```csharp
using System;
using MCPForUnity.Runtime;

// Register the runtime clone, never its persistent source asset.
PlayScenarioResourceTracker.RegisterScriptableObject(runtimeSettings);

// Retain these small tokens with the owners, not the subscribed delegates or handles.
IDisposable subscriptionRegistration = PlayScenarioResourceTracker.RegisterSubscription();
IDisposable handleRegistration = PlayScenarioResourceTracker.RegisterHandle();

// During real cleanup, first unsubscribe or release the owned resource, then dispose its token.
subscriptionRegistration.Dispose();
handleRegistration.Dispose();
// Destroy(runtimeSettings) when its real owner releases the runtime clone.
```

Registration does not release the game's resources. Token disposal records the application's
release claim; it cannot independently prove that a delegate was removed or a third-party handle
was released. Unregistered resources are outside this assertion. The Editor rejects persistent SO
assets; in an explicit scenario Player, callers must register runtime clones because the Player has
no equivalent asset-persistence check. In both environments,
pre-existing registrations are the baseline, so intentional long-lived resources can be registered
before the iteration. Thresholds allow a bounded number of new retained resources where intended.

The runner compares registration identities, not net counts: releasing an old resource cannot hide
a new retained one. It samples before the first executed step and after cleanup, including unsuccessful
iterations when execution is still available. `resource_checks` records the result; missing observation
or exceeded limits is an explicit failure. A prior failure remains primary. No global object scan,
per-poll memory sampling or forced GC is added. There are at most 4,096 active registrations and 100
iteration checks per normal run. SO liveness uses transient native-ID resolution; it does not rely
only on whether a managed wrapper was collected. Register SOs and capture them on Unity's main thread.
Reclaiming dead SO entries when token registration reaches capacity also needs the main thread;
a background registration that cannot reclaim capacity fails explicitly.
Tracking runs in the Editor and explicit `MCP_FOR_UNITY_PLAY_SCENARIOS` Player builds. Ordinary Player
registration calls do no work and return shared no-op tokens.
A registration overflow makes coverage uncertain until the next Play entry; resolve the overflow and
start a fresh Play session or Player process before relying on subsequent resource assertions.
Long [same-process soak runs](play-scenario-player-assurance.md#run-a-long-soak-in-one-player) retain
bounded per-iteration reports while continuing to use the same resource assertion boundaries.

## Failure classification and reproduction

Reports retain their existing human-readable `error` and per-step `detail`. The additional `failure`
record identifies a semantic `code`, stage, iteration, step, target and bounded expected/actual values;
`cleanup_failures` preserves secondary problems. Consumers should branch on the code, not parse prose.
`reproduction` stores the normalized definition hash, Unity version and package version. An optional
`source_revision` on run/suite-run records the caller's source label (at most 128 characters); it is
not an independently verified Git revision. Pass the CI checkout SHA explicitly.

Use the stored definition and environment information to reproduce a failure. Compare equivalent
hashes and environments before treating timing differences as a regression. No automatic retries
replace the original result, and evidence export errors must not be reported as a successful CI run.

## Compare saved query counts offline

Use `compare-queries` to turn two saved runs into an explicit query-count budget check for CI.
It reads both input files once and never connects to Unity, starts a Player, replays a scenario,
changes the reports, or follows their embedded artifact paths. Select an individual Editor report
from `Library/MCPForUnity/PlayScenarioRuns`, or a standalone Player `run.json`.

```sh
unity-mcp --format json play-scenario compare-queries baseline.json candidate.json \
  --max-target-searches-increase 0 \
  --max-hierarchy-visits-increase 25
```

Both limits are required non-negative integer counts (at most 9,223,372,036,854,775,807).
The example permits no additional target searches and at most 25 additional hierarchy visits.
Each decision uses `candidate - baseline <= limit`, including equality and negative deltas;
zero is a real count, while a missing/null counter is invalid. No percentages or elapsed-time
thresholds are inferred.

| Exit | Result |
| --- | --- |
| 0 | `within_budget`: both reports are complete and compatible, and neither increase exceeds its limit. |
| 1 | `budget_exceeded`: comparable evidence exceeds at least one supplied limit. |
| 2 | `not_comparable`: invalid/unsupported input, incomplete or failed evidence, or incompatible reports. |

JSON results have `schema_version: 1`, a `status`, baseline/candidate identity and reproduction
labels, and `queries.target_searches` / `queries.hierarchy_visits`. Each counter contains
`baseline`, `candidate`, signed `delta`, `max_increase` and `within_budget`. A `not_comparable`
result contains a bounded `error` and no query decision. Argument syntax errors retain the
CLI's existing stderr diagnostic and exit 2. Text and table output show both budgets and values.

To locate which recorded steps contributed to the difference, request an optional prefix:

```sh
unity-mcp --format json play-scenario compare-queries baseline.json candidate.json \
  --max-target-searches-increase 0 \
  --max-hierarchy-visits-increase 25 \
  --step-details-limit 20
```

`--step-details-limit N` accepts integers from 1 to 19,200. It adds `step_details` with `total_steps`,
`shown_steps`, `omitted_steps` and `rows`, in the exact recorded execution order. Each row identifies
`iteration`, `stage`, `step_index`, `name` and `action`, and includes `queries.target_searches` and
`queries.hierarchy_visits` with `baseline`, `candidate` and signed `delta`. Text and table output
also show every selected row's identity and counters, together with the omission count.

Details require valid counters for **every** step in both reports, including rows beyond the
chosen limit. Their totals must agree with each run's counters using native signed-64 saturating
addition: `min(9,223,372,036,854,775,807, sum(step counts))`. Missing or malformed step counters,
inconsistent totals, and incomplete or reordered execution evidence return `not_comparable`.
All existing admission and compatibility checks still apply. The limit only controls display;
aggregate budgets and exit codes include all steps, and there are no per-step thresholds.
Without this option, the original aggregate-only output and admission requirements are unchanged.

Reports must have the same normalized scenario definition, recorded definition hash, exact Unity
version, execution environment and repeat count. Editor-to-Editor and Player-to-Player comparisons
are supported. Package version and caller-provided source revision may differ; both are displayed.
The stored hash and source label establish recorded compatibility, not authenticity of execution.

Admission requires a finished successful run, released runner resources, an explicit version-1
iteration ledger, and every planned setup/main/cleanup step completed in order for every repetition.
Run, cleanup, export and unexpected-log failures are rejected, including contradictory success
labels. Enabled resource assertions must be complete, successful and within their declared budgets.
A successful report cannot exceed its own enabled native query budget. Player reports additionally
require explicit Player schema 1 or 2, completed finalization, zero exit code and no progress error.
Legacy reports without a ledger, active/partially finalized reports, suite/session summaries,
MCP response envelopes and unknown report versions cannot establish a passing comparison.

Inputs must be regular UTF-8 JSON files no larger than 16 MiB and no deeper than 32 levels. Duplicate
keys, non-finite numbers, links/reparse paths, directories, UNC/device namespaces and protected
data paths are rejected. Namespace checks precede filesystem access; ancestors are checked
from the root before their descendants. Every passed step must record at least one evaluation;
enabled resource measurements must enclose all executed steps in their iteration, including cleanup.
Counters must be non-negative signed 64-bit integers; booleans, floats and numeric strings are
not accepted. URLs, stdin and report directories are not input formats for this command.

Query counts can change with polling, scene state or machine load. Collect equivalent runs and
choose tolerances from repeated evidence before adopting a required CI gate. A lower count does
not prove faster execution; a budget violation alone does not establish its cause. This command
adds no native runner, baseline retention policy or automatic CI job.

## Save and run scenario suites

Add up to 16 unique tags to a scenario, for example `"tags": ["smoke", "resource-lifetime"]`.
Tags use the same lower-case grammar as scenario names. In the Play Scenarios window, use the suite
editor to save an ordered list of scenario names, tag selectors and a stop/continue policy. The
Editor and CLI use the same native suite runner; neither starts multiple Play jobs in parallel.

Save this illustrative definition as `smoke-suite.json` after saving its referenced scenarios:

```json
{
  "schema_version": 1,
  "name": "smoke-suite",
  "scenarios": ["menu-start"],
  "tags": ["smoke"],
  "failure_policy": "stop"
}
```

A suite selects the union of explicit names (in authored order) and matching tags (OR matching, then
ordinal name order), deduplicates it, and freezes the resolved definitions before execution. At most
64 scenarios can be selected. An empty selection fails before Play starts. `stop` skips remaining
scenarios after the first unsuccessful child. `continue` proceeds and preserves the suite failure.
Definitions are not re-read between children. Suite execution reserves the runner until the active
child's cleanup and report finalization finish.

```sh
unity-mcp --instance "MyProject@<hash>" --format json play-scenario suite-save smoke-suite.json
unity-mcp --instance "MyProject@<hash>" --format json play-scenario suite-run smoke-suite \
  --repeat-count 2 --timeout-seconds 300 --source-revision COMMIT_SHA \
  --output-dir reports/play-scenarios
unity-mcp --instance "MyProject@<hash>" --format json play-scenario suite-status SUITE_ID
unity-mcp --instance "MyProject@<hash>" --format json play-scenario suite-status SUITE_ID --job-id CHILD_JOB_ID
unity-mcp --instance "MyProject@<hash>" --format json play-scenario suite-cancel SUITE_ID
unity-mcp --format json play-scenario suite-reports --name smoke-suite
```

MCP uses actions `suite_save`, `suite_get`, `suite_list`, `suite_delete`, `suite_run`, `suite_status`,
`suite_cancel` and `suite_reports`. Save accepts `suite`, status/cancel accept `suite_id`, and run uses
`name`, optional `suite_id`, `repeat_count`, `timeout_seconds` and `source_revision`. A suite ID is a
32-character lowercase hexadecimal idempotency key. Reuse it after an uncertain dispatch.
On normal Editor shutdown, the suite saves an interruption report to the same bounded history.
Completed children retain their outcomes, unstarted children are marked `skipped`, and a reserved
child whose final outcome could not be observed is marked `unknown`. Retrying the same request
after restart returns this report while it remains in the history. The same 256-ID eviction
window applies to `suite_run` after its full report expires.

Native `suite_run` returns immediately. CLI `suite-run` waits and requires `--instance`.
The CLI resolves the selector before starting and keeps that project for polls and
cancellation even if another project takes its name. Selection and all children
share the execution budget in `--timeout-seconds`. Cancellation stops the queue, cancels the active child once, and
waits for its bounded cleanup/finalization. Initial Play entry can restore the queue after reload;
executing effects are never replayed. The CLI poll interval defaults to 0.5 seconds and its cleanup
wait defaults to 1,860 seconds. If observation cannot finish, the exported receipt reports that limit
instead of inventing a successful terminal result.

For a successful suite, each reported child repeat count must agree with the
suite plan. A partial or failed iteration ledger, a failed recorded step or
an explicit `runner_resources_released=false` invalidates a success claim.
An explicit failure or a cleanup failure also rules out success when the
process exits with zero and all recorded steps pass.
The CLI checks these signals in both full reports and retained summaries
before displaying status or exporting JUnit and HTML.

A status read that provably did not reach the Editor, or whose reply was lost, says nothing about the
suite. The CLI reads the same suite ID again until its deadline and does not cancel. When the start
reply is lost, the CLI prints the suite ID it submitted on standard error and observes that ID.
Each report must match the requested name, repeat count, timeout and source revision. If these
fields are missing or disagree, the CLI exports an unresolved result and leaves the run alone.
Automatic cancellation requires a confirmed running report. A
cancel that did not reach the Editor is sent again within the cleanup wait; a cancel whose reply was
lost is not sent twice. A second Ctrl+C during cleanup ends the wait.

When a child would exceed the 16 MiB suite history limit, its entry carries a compact
`report_summary` and a project-relative `report_ref`. The suite retains this full child JSON
until the suite's own history entry expires. Read it with `suite_status` and both `suite_id`
and `job_id`, or archive the referenced file alongside the exported suite for offline use.
Ordinary child history and screenshot retention have their own limits.

A terminal reply first observed at or after the execution deadline ends
the CLI wait with a nonzero exit and an infrastructure error in JUnit.
The CLI keeps the Editor's `native_status` and child results in `suite.json`,
records the timeout in `client_error` and sends no cancellation for a
finished suite.

The output directory contains `suite.json` and `junit.xml`, including skipped cases, original failures,
structured errors, environment information and evidence paths. Exit zero requires a fully successful
suite and successful persistence/export. XML content is escaped and sanitized. Screenshot links refer
to the actual Unity-host file; a remote server cannot turn them into local image evidence. Preserve
the PNGs while they remain in the bounded native report history. Batch/headless screenshots remain
explicitly unavailable.

For an existing CI job with a connected, licensed Editor and authored scenarios, run the CLI command
above and upload the explicit output directory even on failure. For example:

```yaml
- name: Run saved Play scenarios
  env:
    UNITY_INSTANCE: ${{ vars.UNITY_SCENARIO_INSTANCE }}
  run: |
    unity-mcp --instance "$UNITY_INSTANCE" --format json play-scenario suite-run smoke-suite \
      --timeout-seconds 300 --source-revision "$GITHUB_SHA" --output-dir reports/play-scenarios
- name: Retain Play scenario evidence
  if: always()
  uses: actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a # v7.0.1
  with:
    name: play-scenarios
    path: |
      reports/play-scenarios/
      TestProjects/UnityMCPTests/Library/MCPForUnity/PlayScenarioRuns/*.png
```

Replace the PNG path with the actual same-host Unity project when applicable. This recipe does not
provision an Editor, activate a license or start a server. Existing license-gated native test workflows
remain separate; a skipped licensed job is not a passed game scenario.

## Validation limits

- Names use `[a-z0-9][a-z0-9_-]{0,63}`. A definition has 1–128 main steps and up to 32 steps each
  for setup and cleanup, for a maximum of 192 steps per iteration.
- Step names have 1–128 characters. Each step times out after 1–3,600 seconds (default 30)
  and polls every 100–2,000 ms (default 250). `stable_for_ms` accepts 0–600,000 and must be below the step timeout.
- The completion quiet window accepts 0–10,000 ms (default 250). Cleanup has its own timeout
  of 1–1,800 seconds (default 30).
- Scene paths must be canonical `Assets/... .unity` paths. Object paths are exact
  active-scene root-relative hierarchy paths, up to 4,096 characters and 128 segments. No traversal,
  empty segments, instance IDs or fuzzy selectors.
- Object count: 0-10,000; component/property path: at most 256 characters; scalar string: at most 1,024.
  Allowed error messages: at most 32 unique nonempty strings of at most 1,024 characters.
- A run accepts 1–100 repetitions and a main run budget of 1–86,400 seconds. Metrics support 0–99
  warmup iterations and 2–99 consecutive increases. Byte thresholds range from 0 to 2,147,483,647
  and the object-growth threshold ranges from 0 to 10,000.
- Unknown fields, explicit null optional fields, numeric coercion and action-incompatible arguments
  are rejected. New bounded component/property/error-message strings use UTF-16 length limits.

The default commands run in the selected Editor. Direct uGUI events do not verify OS input, UI Toolkit,
raycast occlusion or human-visible pixels; repeated runs share one process. Use the explicit Player
build/run workflow below to verify a standalone executable.

## Repeat the native E2E fixture

The maintained `PlayScenarioNativeFlowTests` fixture in `TestProjects/UnityMCPTests` creates owned
menu/button/game/player scenes and performs actual Play Mode transitions. Its additional hardening
cases exercise delayed errors and policies, stable object conditions, setup/cleanup, cancellation,
timeout, metrics, report history and preflight. Use a dedicated test checkout with compatible Unity
and already resolved dependencies. Start in Edit Mode with saved scenes and no active scenario job.
The fixture skips unsafe starting states and restores its owned scene/settings/assets/reports.

In **Window -> General -> Test Runner**, select **EditMode**, find `PlayScenarioNativeFlowTests`, and
choose **Run Selected**. For batch execution use absolute paths:

```text
-batchmode -projectPath <test-project-path> -runTests -testPlatform EditMode
-testFilter "PlayScenario;Ugui" -testResults <results.xml> -logFile <editor.log>
```

Combine these arguments into one invocation. The project must not already be open. Keep graphics
enabled for actual Editor window tests; do not add `-quit` because the test runner exits on completion.
Retain NUnit XML and Editor logs, checking failures and skips separately. Batch execution verifies the
explicit screenshot-unavailable result, not successful composited screenshot capture.

The isolated verification uses Unity 6000.0.69f1, Test Framework 1.6.0 and uGUI 2.0.0 without changing
the repository test project's dependencies. Synthetic scenes do not prove the user's game flow;
author saved definitions using verified paths to exercise that game.

## Reset, query diagnostics and standalone execution

See [scenario execution and CI evidence](play-scenario-execution.md) for explicit `reset_state`
participants, query budgets, bounded timelines, resource owner/call-site attribution, the **Build Player**
workflow, `play-scenario player-run`, and required native E2E mode. These features preserve the existing
bounded polling, once-only effect dispatch, best-effort cleanup and truthful report requirements.

### Bounded transient event evidence

Use a retained scalar counter with `wait_state.state_compare` first when only a threshold matters. A counter does not lose a short pulse between polls. When event order or duplicate occurrences matter, explicitly register a bounded stream on the Unity main thread:

```csharp
private PlayScenarioEventStream events;
void OnEnable() => events = PlayScenarioEventRegistry.Register("combat.events", this);
void OnHit() => events.Emit("hit");
void OnDisable() { events?.Dispose(); events = null; }
```

Keep both owner and token alive. Only that token emits; registration and emission require the main thread. Disposal is allowed from any thread. The journal retains event names and sequence numbers only, never payloads or application callbacks. IDs use the existing128-character target-ID syntax; names/mark IDs use the same characters with a64-character limit. At most32 live streams each retain128 records. Token/owner death makes a stream unavailable; bounded pruning on subsequent registration releases expired records. Disposal and Play/domain reset release owned entries. No journal is persisted across reload.

Put a fence before the action that may emit synchronously:

```json
{"name":"events","setup_steps":[{"name":"load","action":"load_scene","scene":"Assets/Menu.unity"}],"steps":[
  {"name":"fence","action":"mark_events","event_id":"combat.events","event_mark":"attack"},
  {"name":"attack","action":"click_ui","target":"Canvas/Attack"},
  {"name":"hits","action":"wait_events","event_since":"attack","event_name":"hit","event_count":2}
]}
```

`event_count` means at least1..128 distinct occurrences. Alternatively use `event_order:["start","hit","hit"]` (1..16 names), an ordered subsequence: unrelated events may interleave, and duplicate names require different increasing sequence positions. Do not combine count/order forms or add `stable_for_ms`. A valid unmet condition retains `condition_unmet` and times out using the existing step deadline.

A mark must occur earlier in the same setup/main/cleanup array; at most16 unique marks per stage. New iterations require new fences. Once a wait succeeds, its entire observed snapshot is consumed, so earlier records cannot satisfy another assertion through the same or an older alias mark. Events emitted after that snapshot remain eligible. Report `event_evidence` discloses the generation, fence/observed/consumed sequences, match positions/count and dropped-total. It is omitted from legacy step reports, contains no raw journal and is capped at1024 UTF-8 bytes per step.

If unobserved records after the effective fence are overwritten, fail with `event_journal_overflow` rather than infer absence or retry from a newer fence. Drops before the fence and already-read prefixes are not unobserved gaps. Released/destroyed/replaced streams fail `event_stream_unavailable`; sequence exhaustion fails `event_sequence_exhausted` without wrapping. A reconstructed engine cannot replay a lost fence/accumulator: `event_history_unavailable` is explicit. Preflight reports deferred runtime evidence and never polls, emits or installs producers. The shared runtime supports Editor/Player compilation; actual Player execution and a live transport bridge require their own evidence and are not implied by deterministic engine tests or controlled SDK/CLI admission.


### Explicit additive scenes and scene-scoped targets

Legacy definitions still load with Single mode and resolve object targets in the active scene. To opt in, use `load_mode: "additive"`, a `scene_state` wait, a scene-qualified object target, or an explicit scene action. The first executed scene anchor must remain Single (omitted or `load_mode: "single"`). Scene paths are canonical `Assets/...unity` assets; scene names, build indices and persisted native handles are not selectors.

```json
{"name":"two-scenes","setup_steps":[{"name":"Anchor","action":"load_scene","scene":"Assets/A.unity"}],"steps":[
  {"name":"Add B","action":"load_scene","scene":"Assets/B.unity","load_mode":"additive"},
  {"name":"B loaded","action":"wait_scene","scene":"Assets/B.unity","scene_state":"loaded"},
  {"name":"Click only B","action":"click_ui","scene":"Assets/B.unity","target_id":"shared"},
  {"name":"Keep A active","action":"set_active_scene","scene":"Assets/A.unity"},
  {"name":"Remove B","action":"unload_scene","scene":"Assets/B.unity"},
  {"name":"B absent","action":"wait_scene","scene":"Assets/B.unity","scene_state":"unloaded"}
]}
```

`wait_scene` defaults to `scene_state: "active"`; `loaded` does not require activation, and `unloaded` requires absence from SceneManager. Additive loading preserves the active scene and refuses an already-present path. `set_active_scene` succeeds when the exact valid loaded scene is already active. `unload_scene` is idempotent for an absent scene, refuses the active/last loaded scene, and waits for the admitted native operation and removal. Explicitly activate another scene first. Unloading scene objects does not unload assets or certify memory release.

`wait_object` and `click_ui` accept an optional `scene` path. The same stable ID may exist in different scenes; duplicates within the selected scene remain ambiguous. Exact scope inspects at most 256 SceneManager entries, excluding preview/prefab/DontDestroy contexts. A selected instance is bound privately for that step; unloading/replacing it cannot silently attach a new instance with the same path. Player bundles include every referenced scene path; runtime property assertions remain unsupported.

The entire validated definition determines its scene semantics before its first effect. Legacy Single loads and opted-in scene effects, including repeats and cleanup, share one retained scenario-owned native-operation lease. A waiting step does not queue a deferred effect: cancellation/release prevents it from dispatching later. Cancel does not stop Unity loading/unloading, roll back scenes or guarantee user cleanup. Cleanup steps have their existing deadline and can time out while prior native work is pending. Foreign Unity/game scene operations are not globally coordinated.

If an owned pending operation crosses Editor assembly reload, its completion identity is unavailable. An independent reload observer preserves `scene_operation_state_unknown` even after terminal runner detachment. Further legacy loads and opted-in scene effects are refused until a fresh Editor session; another host or reload does not clear that uncertainty. Effects are never replayed. Player process startup is a fresh lifetime; no managed-reload continuation is added.

Recorder `scene_scope: "all_loaded"` (CLI `scenario-recording start NAME --scene-scope all_loaded`) snapshots 1-32 named unique initial scenes into setup: active Single first, then additive loads. Default `active` output remains compatible. Supported clicks carry exact scene paths. Loaded/unloaded/active callbacks become ordered `wait_scene` observations, not invented scene effects. The recorder defaults to 31 observed events and accepts up to 127. The unreviewed draft can have up to 128 main steps including its initial scene step, and serialized authoring data is limited to 1 MiB. Unsupported or ambiguous context stops observation with diagnostics. Gameplay must cause newly observed transitions. Review initial setup, selectors and waits before clearing `draft`; no inferred expected gameplay state or readiness timing is supplied.

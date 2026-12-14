# Native job coordination

Native command admission checks the Editor's current compilation, import and Play
transition state, plus jobs owned by this package. A job's public success, failure,
cancellation or timeout does not prove that its native resources have been released.
Status and cancellation remain available through the reviewed control commands.

Unity console output invokes project log subscribers. The bridge defers its own
diagnostics from shared reads and control handlers until it can deliver them with
exclusive Editor access. It retains up to 128 messages of 4,096 characters each
and reports how many messages were omitted during saturation or an assembly reload.

## Server control admission headroom

The server scheduler and HTTP plugin transport first try their ordinary admission
budgets. If those are full, a trusted, reviewed status or cancellation route may
use a separate overflow pool. Each layer bounds that pool independently:

| Scope | Additional participants | Retained request bytes |
| --- | ---: | ---: |
| Server process | 8 | 256 KiB |
| Authenticated principal | 2 | 64 KiB |
| Principal/instance (transport session) | 1 | 32 KiB |

These are additional ceilings, not deductions from ordinary capacity. Controls
use ordinary slots when available; overflow never raises the ordinary limits or
changes reader/writer FIFO order. A principal's overflow quota spans all its
instances. The local authority has one principal quota. Scheduler reservations
remain charged until the invocation and its actual workers settle, including
after cancellation. The transport keeps overflow count and request charges through
actual send/result worker settlement and response delivery, including shared copies.
Response workers and delivery owners also retain their own result byte charges.

Eligibility is defined in `Server/src/services/control_capacity.py`: `ping`,
`get_editor_state`, `get_compile_job`, `get_test_job`, `get_tool_states`,
`cancel_test_job`, and these command/action pairs:

| Command | Actions |
| --- | --- |
| `manage_build` | `status`, `cancel` |
| `manage_packages` | `status`, `ping` |
| `manage_project_auditor` | `availability`, `status` |
| `manage_editor` | `get_play_mode_job`, `cancel_play_mode_job` |
| `manage_play_scenario` | `status`, `suite_status`, `cancel`, `suite_cancel` |
| `manage_navigation` | `bake_status`, `cancel_bake` |
| `manage_profiler` | `profiler_status`, `window_status`, `window_cancel` |

Unknown commands,
server-side custom-handler overrides, unlisted aliases, exports, result viewers and arbitrary
`action: status` or caller-supplied policy metadata cannot claim this pool.
Authentication, permissions, target generation and native admission still apply.

Transport overflow replies have a 1 MiB retained-result ceiling and share the existing
global, principal and session response budgets. Headroom does not guarantee
delivery when those response budgets, preparation workers, the native Editor or
the overflow pool itself are unavailable. Capacity refusals remain bounded;
a full result budget may return `result_capacity`. The capability snapshot's
ordinary admission status does not promise that control headroom is unused.

## Native ownership lifetimes

- Builds reserve ownership before scheduling their native callback. Ownership spans
  preparation, BuildPlayer, result finalization and gaps between batch children.
- Test jobs retain ownership through their runner's actual cleanup. A cancellation
  acknowledgement does not release the barrier. Supported native test control exposes
  `native_control.released` and a confirmed termination witness.
- Play scenarios and suites retain their existing execution/finalization ownership.
  Pending owned Play entry and actual transitions block conflicting work. Stable Play
  Mode alone does not impose a barrier.
- Asset generation takes exclusive Editor access when publishing, validating and
  importing the local output. The job ID remains available for status and cancellation
  during this phase. Cancel through the tool that started the job. Model generation
  and marketplace import also support looking up each other's model results.
  A completed generation can report unavailable asset verification while another
  command owns the Editor. Query the same ID after that command settles.
- Retained UPM Add, Remove and Embed requests block conflicting Editor operations.
  Retained List and Search requests only fence subsequent UPM Client method starts
  and arbitrary code that could call Client. Request completion, including failure,
  is the native release witness; desired package state is not. Lost request handles
  after reload report `recovery_required` instead of inventing completion.
- UPM Resolve and registry changes that call void Resolve have `trigger_only`
  coordination. Their status explicitly reports `native_lifetime_supported: false`.
  An Unknown Resolve record does not impose a permanent global barrier. Unity exposes
  no per-invocation completion handle for this API; an up-to-date Resolve can emit no
  package registration event. Actual compilation/import flags still apply.
- An owned `refresh_unity` compilation request reserves before the call that queues
  compilation, including its synchronous asset refresh. If that owned refresh itself
  produces an observed pipeline start, its cycle satisfies the compilation goal and
  the tool skips a redundant void compilation request. The response distinguishes
  `compilation_trigger: refresh`, `compilation_goal_satisfied: true` and
  `compile_requested: false`; clients still inspect the returned compile job for
  completion and diagnostics. This observes a cycle, not a source revision verdict.
  A zero-event refresh falls through to the explicit compilation request.
  Matching pipeline start/finish events, including a finish with no compiled assemblies,
  retain ownership until the refresh decision has settled and later Editor updates
  observe raw compilation/import/reload quiescence. Unity's Bee pipeline can cancel
  or fault a compilation without emitting its finish event. For the recognized
  `Bee.BeeDriver.ActiveBuild` context in `Bee.BeeDriver2`, the exact retained task's
  cancellation/failure is also a completion witness. That witness is saved on Editor
  updates, replacement pipeline events and before reload; it still requires later
  native quiescence. A successful task alone is not a witness because diagnostics
  and the public finish callback can still be pending. Unknown context types retain
  event-only tracking. This compatibility path was exercised on Unity 6000.0.69f1.
  Both kinds of completion witness survive reload once the native call's return
  has been recorded. If reload interrupts source preparation before the native
  handoff, the original job closes with `interrupted_before_native_dispatch`
  and releases the reservation. A finish observed inside a native call whose
  return is still unconfirmed cannot release ownership after reload.
  A missing event at the caller's
  observation deadline retains ownership and can still recover from late evidence;
  elapsed time does not require a restart. An unfinished context lost across reload
  still requires recovery. Synchronous refresh without
  an explicit compilation request does not leave a speculative pending reservation.

An interrupted compile job retains its `compile_id`, reports `outcome: unknown`
with `reason: compilation_canceled` or `compilation_faulted`, and cannot be dispatched
again with that identity. Its incomplete diagnostics do not contaminate a subsequent
independent compilation. The coordination diagnostic accepts both the legacy
`matching_pipeline_finish_and_editor_quiescence` contract and
`matching_pipeline_finish_or_native_task_termination_then_editor_quiescence`.
Unity's [compilation implementation](https://github.com/Unity-Technologies/UnityCsReference/blob/6000.0/Editor/Mono/Scripting/ScriptCompilation/EditorCompilation.cs)
shows the terminal task path that skips the public finish event.

## Refresh response observations

Keep the original `compile_id` when a refresh reply is lost. A foreground change
can coincide with another import or a domain reload. A running request whose
start is known reports `compilation_in_progress`. If a reload interrupted the
request before its native call, `interrupted_before_native_dispatch` leaves its
outcome unknown. Inspect the same job with `observe_source=true` and compare the
imported source with current compiler evidence before deciding on a fresh request.
An unrelated import may have completed.

The CLI identifies its compilation observation as `acknowledgement` or `same_job`.
The latter requires the original ID and compilation session within the remaining
time budget. `--no-wait` validates the acknowledgement without polling. Source
preflight can report `requested_compile_id` separately when the global source
observation describes a different compile. A definite pre-dispatch refusal has
no outstanding requested compile to poll.

Immediate script creation and editing reserve compilation ownership before import.
If the import starts its own cycle, the same operation skips the explicit request.
While Play Mode defers that work until exit, the built-in `manage_editor` stop
action can leave Play once the native call has returned. The reservation still
blocks other ordinary work until completion and quiescence. Import, active
compilation, package operations and recovery barriers continue to apply.

When `refresh_unity` waits for readiness, `resulting_state` follows the latest
available Editor activity phase. The top-level `native_coordination` follows the
latest validated compilation coordination snapshot. A compiler finish can precede
native release, so the server observes the job once more at the ready transition,
within the original remaining timeout. An unavailable final read preserves known
evidence and reports `compilation_observation_error` and the snapshot age; readiness
alone never fabricates a native release witness. If readiness was observed before
the deadline, a final status-read timeout does not erase it. That read is cancelled
within the original budget, and its unavailable observation remains explicit.

`compilation_goal_satisfied` means a request-associated pipeline cycle was observed.
It can be true when `compilation.outcome` is `failed`, or when a cycle with no compiled
assemblies leaves that outcome `unknown`. Inspect the outcome and diagnostics for
compiler success. `source_revision_confirmed` remains false because these pipeline
events do not identify the exact source revision loaded by the Editor. Readiness,
compiler outcome and source identity are separate facts. Dispatch fields such as
`refresh_triggered`, `compile_requested`, `compile_started` and `compilation_trigger`
retain their original meaning even after later observations update the summaries.

`native_job_active`, `editor_compiling` and `editor_importing` are temporary blockers.
`recovery_required` is not automatically retryable: inspect the job and Editor state,
allow real native completion to be observed where possible, or restart the Editor
after its work has safely stopped. Do not replay an operation whose outcome is unknown.
Compilation coordination remains conservative until native no-op lifecycle behavior
is validated for the supported Editor. Event absence cannot establish quiescence.

These checks cover package-owned jobs and observed native hazards. They cannot track
every detached operation started by arbitrary custom code or unrelated Editor tools.
Network-only generation work does not impose an Editor-wide job barrier.

Unity documents [UPM Client method sequencing](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/PackageManager.Client.html),
the [void Resolve contract](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/PackageManager.Client.Resolve.html),
and [Request.IsCompleted](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/PackageManager.Requests.Request.IsCompleted.html).

# Observing long-running operation jobs

`wait_for_operation(kind, job_id, wait_timeout=30)` observes existing jobs of kind
`build`, `package`, `scenario`, `recording`, `auditor`, or `test`. The `package`
kind includes list/search queries, mutations, and resolve. The `scenario` kind
covers individual jobs. Use the original Editor and job ID from the domain tool.
`wait_timeout=0` performs one polling iteration. For a test job, that iteration
requests the first page of failed tests. If the page is unavailable, it queries
the same job on the same connection once more for its retained summary. A
terminal summary recovered this way includes `result_page_available=false`.
Positive values bound the observation to at most 60 seconds. Native jobs retain
their original deadlines and can outlive any number of explicitly requested waits.

When `unity-mcp packages list` or `unity-mcp packages search` returns a pending
receipt, use the printed `packages status` command to fetch the original job's
result. The command retains the accepting Editor and the effective connection
settings. JSON output supplies the command in `next_command` when the Editor's
full instance hash is available. If a status request times out, run the same
status command again.

The result preserves the domain's job evidence under `data.job` and adds a shared
`phase`: `waiting`, `running`, `finalizing`, `terminal`, or `unknown`. A failed or
cancelled native job is still a successful status observation. `terminal` only
means the owner has published its final outcome. Scenario evidence finalization
remains nonterminal. Package resolve completion may be unobservable; `unknown`
returns promptly and never becomes guessed success. Use
`manage_play_scenario(action="suite_status", suite_id=...)` to observe a suite.

A cancelled build batch remains `finalizing` and nonterminal while its native
`current_build` is still running. Later status reads return the cancelled terminal
outcome once that child settles. The cancellation result alone does not establish
that the batch has released its active native child.

A scenario with native `phase=finished` and a terminal status has a final outcome
even if `runner_resources_released=false`. The wait returns promptly as `terminal`
and preserves that status, cleanup errors and report errors. Its summary retains
`settled=false` and includes `recovery` with the original `job_id`,
`phase=cleanup_failed`, `reason=scenario_resources_unreleased`, and
`mode=restart_required`: inspect the job's cleanup and report errors, then restart
the Editor before starting native work. A terminal job does not establish Editor
readiness. An in-flight `phase=finalizing` remains nonterminal and continues to be
observed. These projections also apply to bounded-wait Task results and initial
completion summaries; they never start or replay a job.

If a domain reload loses an add, embed, or remove request, its status becomes
`unknown` until registered package metadata establishes the requested state.
Elapsed time does not turn missing evidence into a native failure. Later status
queries can reconcile this state without starting another package operation.
The optional `recovery` evidence distinguishes `request_lost_after_reload`,
`registration_unavailable`, and `desired_state_observed`; native completion is
still unobserved and `retry_safe` remains false. A failure reported by the original
native request is retained. Recovery metadata uses the same bounded session
history as other package jobs.

`wait_status=expired` retains the last observed job state. Expiry, cancellation,
client disconnection and a lost status reply never start, retry, resume or cancel
native work. Polling sends only the owner's `status` action and performs no
refresh or compile. Each wait captures one selected project, authenticated owner
and connection generation. Reload or replacement ends that observation; explicitly
query the original owner again after reconnecting. For stdio, the original status
tool can establish the authenticated connection before a fresh wait. Retained
build observations after reload continue to report the owner's interrupted state.
Unity's synchronous build phase can block main-thread status responses; this
adapter does not invent progress while Unity cannot answer.

When the existing bounded-wait Tasks feature is enabled, authenticated modern HTTP
clients advertising `io.modelcontextprotocol/tasks` can receive a durable handle
for a positive bounded wait of kind `build`, `package`, or `scenario`, or for an
eligible `get_test_job` wait. The other `wait_for_operation` kinds use ordinary
tool results. The existing journal/admission limits and SDK gate are
unchanged. `tasks/get` returns its ordinary tool result; Task completion does not
mean the native job completed. `tasks/cancel` uses a separate bounded slot so an
owner can stop its observer while a retained result is being delivered. Legacy or
non-Tasks clients use the same ordinary tool. A full journal falls back before
creating a handle; an unsupported store/SDK leaves Tasks unadvertised.

A persisted handle captures its kind, job, project and generation. Reopening the
server preserves completed results until expiry and marks interrupted observers
failed; it never resumes or redispatches them. Foreign-owner and expired handles
remain unavailable. Native operation permission, tool enablement and lifecycle
checks remain with their existing owners.

See [private store initialization and recovery](private-store-recovery.md) for
interrupted first startup, stable installation identities and refusal of ambiguous state.

# Transport lifecycle diagnostics and recovery

Read `mcpforunity://editor/state` (`get_editor_state`) to inspect `command_ownership`
and `command_resume`. These bounded fields refresh with Editor observations and
remain available through the existing state-push cache. Updating them does not
rebuild the expensive Editor activity snapshot. Observation never releases an
owner or replays a command.

## Local HTTP startup and recovery

`Running` describes a server. Each Editor must still register a session.
To opt in, select HTTP and enable **Start HTTP on Editor Startup** in the
Editor advanced settings. This Editor preference is off by default. It is
shared across projects. Use **Connect** for a single session.

For a shared local server, leave global startup off. Select HTTP Local
with a loopback address, then enable **Advanced → Connection behavior →
Reconnect this project on startup**. This stores the destination identity
for the current project on this machine. On startup the Editor waits for
a compatible server at that address. It cannot launch one with this option.
Changing the project path, endpoint or transport prevents this automatic
connection. Clear the toggle to forget a saved destination before selecting
a different one. Global startup takes precedence when enabled.

On local startup, a port may be occupied before a compatible server can answer.
The Editor waits for a compatible endpoint, including when another Editor won
the launch race. Automatic local startup and WebSocket recovery after connection
loss each allow new attempts for up to five minutes per loop. An attempt already
in progress has its own timeout. The initial remote connection remains a single
attempt. Assembly reload uses its own finite retry schedule and defers during
compilation. A reload can start a new recovery loop.

Use **Stop Reconnecting** or **Disconnect** to cancel the pending or active
session. This leaves the startup preference intact for the next Editor launch.
If recovery expires, check the endpoint and use **Connect**. Check the full
instance ID, project root and Editor readiness again after recovery.

## Editors with the same project selector

`Name@hash` uses the project path, so two machines using the same absolute path can
claim the same selector for one hosted account. The first connected Editor keeps
that selector. A reconnect or domain reload from the same Editor process replaces
its old socket; a different process gets WebSocket close code `4409`.

To connect both Editors at once, open one project at a different absolute path
and select it from `mcpforunity://instances`. To transfer the existing selector,
disconnect the first Editor, then connect the second. Older Editors that do not
report a process generation must also wait for their previous socket to disconnect
before reconnecting.

On local HTTP, a live registration that reported an absolute project root
rejects a replacement with the same hash and a different or missing root
(`4409`). A reconnect at the same normalized root can replace the socket.
If a stale connection is detected before sending, a replacement must also
preserve the known root. Older peers without a root cannot supply this
additional check. Stdio discovery uses its own endpoint identity.

## Final WebSocket delivery

A queued command has a two-second final delivery budget, starting when its final
response is ready. The send cancellation token is separate from the connection's
generation token, so an expired or canceled command can still report its outcome
without writing to a replacement connection. Waiting for the socket writer and
each physical frame consume this budget. Synchronous serialization is not
preempted, and no serialization or send task is abandoned.

The original request deadline still governs execution admission and response
waiting. A final delivery timeout does not release an unfinished handler or its
cancellation callbacks. FIFO and native mutation ownership remain held until those
actual owners settle. Once they settle, an unavailable writer cannot retain the
command queue indefinitely. A missing result remains an uncertain delivery; never
replay a mutation just because its response was not received.

## Retained native owners

`command_ownership` includes the generation, read/write counts, and up to 16 oldest
owners. Each owner reports a bounded trusted built-in tool name, mode, monotonic
age in milliseconds, phase (`handler` or `cancellation_settlement`), and whether
cancellation was requested. Custom or unrecognized handlers use
`custom_or_unknown`; payloads, command IDs, paths and exception messages are not
included. `owners_omitted` counts additional owners.

`wait_for_owner_settlement` means the handler or cancellation callback still owns
its lease. Inspect the named tool and its own job/status diagnostics where
available. These fields do not authorize forced lease release or unknown-outcome
replay. A canceled request can legitimately retain ownership while cleanup runs.

## Resume journal health

`command_resume.state` is `available` or `unavailable`. Failure reasons are fixed
categories: `storage_read_failed`, `snapshot_invalid`,
`snapshot_serialization_failed`, `snapshot_size_limit`, or
`persistence_write_failed`. Exceptions and stored command content are not exposed.
Unavailable command replies also include `command_resume_health`.

When `recovery_allowed` is true, restore the storage condition first, then select
**Window > Unity MCP (ykh09242) > Recovery > Retry Command Resume Persistence**.
This explicitly retries persistence of the complete validated in-memory state.
It preserves every entry, original deadline, session identity, and active owner.
It does not prune, clear, reread storage, release leases, or schedule any work.
Recovery succeeds only after the write succeeds. New admission does not retry
recovery automatically.

When the initial snapshot cannot be read or validated, `recovery_allowed` is false
and `recovery_action` is `inspect_storage_without_reset`. An empty or partially
parsed snapshot cannot prove which duplicate fences exist. The recovery command
therefore refuses to overwrite storage. Preserve the evidence and investigate the
storage failure; do not clear SessionState or replay an uncertain command.

## Capacity and sustained workloads

The journal retains at most 128 records and a 2 MiB snapshot. Completing a mutation
does not immediately free its duplicate fence. Only an expired record whose
runtime owner has released can be reclaimed during a subsequent admission.

`capacity` reports `occupied`, `active`, `terminal`, `unexpired`,
`expired_active`, `reclaimable`, `available`, `last_persisted_bytes`, and both
limits. Health publishes the absolute `earliest_reclaim_unix_ms` of released
records. A capacity refusal also includes `retry_after_ms` at the time of that
request. Neither value predicts when an active handler will settle.

At saturation, `wait_for_expiry` identifies an expiring released fence;
`wait_for_owner_settlement` means every retained record still has an owner.
`available` includes expired released entries eligible for the next admission.
Use deadlines appropriate to the actual operation and pace new mutations using
these diagnostics. Reusing identities or deleting live fences is not capacity
management. The limit remains 128: the regression workload verifies three bursts
of 160 commands, each admitting 128 and refusing 32, then recovering at expiry
without losing completed results or admitting duplicate execution.

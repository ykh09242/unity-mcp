# Optional execution receipts

Execution receipts recover observed public invocation status after response loss. They
are separate from Unity jobs, wait Tasks and scene input continuations. Completed means
the public response was observed, including a failure or job-start handle. It does not
mean a Unity job finished. UNKNOWN must never cause an automatic resend. There is no
atomic transaction with Unity and no exactly-once execution guarantee.

## Enablement and request

Receipts are disabled unless the operator sets a dedicated private
`UNITY_MCP_EXECUTION_RECEIPTS_DIR` and `UNITY_MCP_EXECUTION_RECEIPTS_PRIVATE_ROOT=1`.
The latter asserts the private inherited Windows ACL boundary. POSIX ownership and
private modes are also checked. The directory has a stable store ID and OS single-writer
lock; do not share it with another server, user or domain-job journal. Explicit
enablement checks the installed versions against the [reviewed SDK manifest](../Server/src/core/sdk_compatibility.json).

`get_execution_receipt(action="describe")` reports authenticated availability and store
identity without Unity. A protected ordinary MCP call supplies:

```json
{
  "_meta": {
    "io.github.ykh09242.unity-mcp/execution": {
      "version": 1,
      "store_id": "0123456789abcdef0123456789abcdef",
      "project_hash": "0123456789abcdef",
      "idempotency_key": "create-object-request-0001",
      "retain_result": false
    }
  }
}
```

The current store ID and exact complete project hash are mandatory and grant no authority.
The optional case-sensitive ASCII key matches `[A-Za-z0-9_.:-]{16,128}`. A keyless request
cannot be recovered if its first receipt ID is lost. Unknown fields/types, unsupported
versions and envelopes above 1 KiB refuse protected execution; there is no silent fallback.

### Save a read-only lookup before dispatch

Use the public MCP client session that will issue the original action. Read
`mcpforunity://instances` to confirm the intended Editor and its complete
16-character project hash. Call `get_execution_receipt(action="describe")` and
check `available`. The following example uses the Python MCP SDK. The caller
supplies its own durable private checkpoint and the normally authorized tool
name and arguments.

```python
scope = {"store_id": description["store_id"], "project_hash": project_hash}
prepared = await session.call_tool("get_execution_receipt", {"action": "prepare", **scope})
if prepared.is_error:
    raise RuntimeError("Unable to prepare receipt lookup")
handle = prepared.structured_content
save_checkpoint(handle["lookup"])
result = await session.call_tool(
    tool_name, {**arguments, "unity_instance": instance_id}, meta=handle["request_meta"]
)
```

Preparation generates a fresh key. The original invocation binds it to the
authenticated principal, selected project and exact request at admission.
Preparation alone creates no history and grants no permission. Result retention
defaults off. To retain bounded application output, set `retain_result` to
`true` in the vendor metadata before sending the original.

For a raw CLI preparation, keep both `request_meta` and `lookup`. Text and
table output include a complete JSON copy of each validated handle. A prepared
lookup uses the generated key. Do not add a second selector such as `receipt_id`.

If delivery fails, reconnect with the same authority and store. Verify that
the saved lookup names `tools/call`, `get_execution_receipt` and action `get`,
and that its store and project match the intended scope. Pass its saved
arguments to `session.call_tool("get_execution_receipt", arguments)`.
A missing, expired, foreign or unavailable receipt leaves the outcome unknown.
An unprotected request or a lost keyless receipt ID has no corresponding lookup.

| Field returned under `evidence` | Meaning |
| --- | --- |
| `native_dispatch` | `observed` means at least one retained native send was witnessed. Only proven rejection before dispatch yields `not_dispatched`. Otherwise this is `unknown`. |
| `native_reply` | `observed` means the server recorded at least one validated native reply in its bounded attempt history. Other attempts may still be unresolved. |
| `public_result` | `observed` means the public wrapper reached a completed result, including a tool error. Other statuses are `unconfirmed`. |
| `client_acknowledgement`, `agent_final` | Both remain `unobserved`. The server has no evidence that the original client delivered a reply or that its agent answered. |
| `native_postcondition` | `unverified`. Read the relevant native state through an independently authorized, read-only operation on the same project, or query the original job ID. |

The lookup only reads the ledger. A current state observation can establish that a
postcondition holds at the time of the read. The client must decide separately
whether it can attribute the change to the original request.

#### Native response-loss verification

The Python MCP SDK 2.3.0 commissioned this flow against Unity 6000.0.69f1
with native package revision `8126f53a6`. The isolated Editor published the full
identity from its production project identity helper. The SDK client and MCP
server shared an in-process HTTP transport. The Editor ran separately and
authenticated its normal native TCP connection.

| Original request | What a separate MCP client observed after the transport discarded the reply |
| --- | --- |
| One advertised `scene_lifecycle(set_active_scene)` request returned HTTP 200 with a successful public result. | The saved lookup reported `completed` and two witnessed native attempts, including the wrapper's internal work. A targeted `editor/state` resource read confirmed the second loaded scene was now active. Recovery issued zero edit calls. Wrong-project lookup and a client with a different local credential were refused. |
| An earlier request used a scene tool name absent from the active inventory. Its error reply was also discarded. | The lookup reported `unknown`, zero witnessed native attempts and no retained result. An independent read found the original scene still active. Recovery issued zero edit calls. |

The original client received neither discarded reply. This exercise used no
model, so it established no agent final answer. Its positive postcondition came
from the independent scene read.

### Original results and other surfaces

The first MCP result preserves content, structured output schema and `isError`, adding
fresh vendor receipt metadata. An exact duplicate with available retained output
rehydrates public typed content, structured content, error flag and application metadata
without invoking callbacks or the original handler again. Otherwise it is a tool error
with receipt metadata and safe pending/unknown/unavailable reason, never a fake success.

Local `/api/command` and `/api/context-command` accept sibling `execution` options and
return sibling `execution_receipt` beside the ordinary body, preserving HTTP status.
Protected envelopes require a complete explicit selector and reject unknown fields.
Retention normalizes a REST result to `{http_status, body}` as structured content.
Both routes use the same coordinator and existing launch-token authentication.

The local CLI exposes this explicitly as `receipt execute`, `receipt describe`,
and `receipt get`; see the [CLI guide](../website/docs/guides/cli.md#recover-a-command-after-response-loss).
`receipt execute` requires a stable request key and a complete explicit target,
checks the selected store before dispatch, and never falls back to unprotected
execution or resends after a lost response. The preflight and protected command
share one total CLI timeout. The CLI checks the same deadline after authentication
before each HTTP request and refuses to send when no time remains. Verbose
protected test starts count discovery against that budget and report an
acknowledgement only after validating the receipt. Result retention remains
opt-in. Ordinary commands and their internal preparation/poll requests do not
inherit receipt options.

The CLI checks integer version `1` on store discovery and protected execution.
Only a matching receipt with status `completed` and a normalized command result
of `success: true` confirms success. A failed command keeps its failure and
matching receipt. A successful command with missing or contradictory receipt
evidence exits nonzero. On uncertain delivery, `data.lookup` carries the original
store ID, project hash and request key alongside any test or compilation follow-up.
An explicit refusal before dispatch remains distinct. Verbose HTTP traces omit
protected request and response bodies.

`receipt get` can successfully read an `unknown` status. A record must have a
valid receipt ID, matching the requested ID when supplied. Older lookup replies
may omit version, store ID or project hash. Each supplied field must agree with
the request and any version must be integer `1`. A key lookup does not require
the peer to echo the key. If it does, the key must match exactly. The CLI checks
these fields before displaying the record or any retained result. Only
`structuredContent` owns the record. A second identity or result outside that
field invalidates the envelope. The same checks apply to `raw get_execution_receipt`.
A raw lookup may send `null` for the unused selector. This does not permit a
null receipt ID in the response. For `prepare`, the generated key, store and
project must agree in the request metadata and the returned lookup call.

`get_execution_receipt(action="get", ...)` takes store ID, full project hash, exactly one
receipt ID/key and optional `include_result=true`. It returns a stable flat receipt schema;
normalized `content`, `structuredContent`, `isError` and application `_meta` are an optional
nested `result`. The public unavailable-reason field is `result_unavailable_reason`.
There are no lists, arbitrary paths, polling workers, cancellation or command execution.
Local REST exposes the same control operation through either command route, returning
its public MCP result envelope. Authorized lookup/replay works without a Unity target.
Retrying the original MCP tool still requires ordinary SDK tool registration/discovery;
the independent control tool remains available for historical lookup.

## Identity, permissions and worker ownership

Keys belong to `(store ID, principal kind, authenticated stable owner, project hash)`.
Remote ownership uses the current credential lease's stable user ID; local ownership
uses the private installation. Never use a raw API key, session ID or clientInfo as owner.

Fingerprint exact bounded SDK-parsed arguments after existing callback-free structural
and requester checks. Do not run validators, default factories, providers or handlers
merely to deduplicate. Omitted and explicit defaults or coercion-equivalent values may
conflict. Sort object keys recursively; preserve arrays, code points and numeric types.
Hash the public name, exact surface/route, immutable options and supplied FastMCP component
version. Exclude only the separately bound top-level MCP Unity selector; REST native
parameters are not stripped. REST includes the validated supplied semantic envelope,
especially its original expected_project.root. Changed route/root/version conflicts before
live selection; never reconstruct historical root identity from a new Unity registration.
Only digests/lengths, not raw parameters/keys/root context, are persisted as identity.
SHA-256 collision resistance is an engineering assumption.

A new invocation repeats captured session/user/socket/generation and complete selected
plugin/requester public policy checks after durable admission, before SDK callbacks and
handler entry. Every canonical native operation commits its server-classified permission
floor union before send. Existing lease/catalog/project/generation guards run again after
journal I/O. Historical reads check original stored floor, current authority before/after
I/O and before delivery. Weaker/retired credentials for the same owner cannot retrieve
output. Unknown policy/schema versions refuse. New metadata uses schema 3; the reader
also accepts the initial schema 2 format. Schema 3 adds private raw-wall recovery
evidence without changing the public receipt shape. Older binaries refuse schema 3,
so downgrading a private store written by a newer binary fails closed.

Intent is committed before returning the single execution capability. Restarted pending
intent becomes UNKNOWN. Only proven pre-handler, pre-native rejection is not_dispatched.
Cancellation, lost observations and CORE-01 outcome_unknown never become completed success.
A schema-invalid command result from the owning plugin generation settles that
pending dispatch as `outcome_unknown`. Its receipt records the dispatch without
marking the attempt observed. This applies to ordinary and negotiated chunked
replies, including gzip. A negotiated arbitration or resume reply must also pass
its identity and disposition checks before the receipt records an observation.
SDK exception formatting/masking stays outside the coordinator; unobserved formatted
exceptions are not retained. Late results cannot upgrade a stopped wrapper or rebind it.

Executor selection/dispatch, shared flights, regex/scanner work, sends and journal I/O
keep key/owner/storage/input charges through actual worker completion. Wrapper cancellation
and expiry do not release them. The short ownership lock never spans file I/O. HTTP
journal work runs in owned threads outside the Hub lock, adopting possibly published
intent before cancellation. Shared-flight joiners do not inherit creator-native provenance.
Native protected dispatch requires authenticated generation evidence; unversioned legacy
Unity sockets refuse at that boundary. Reconnect resync does not inherit the receipt.

At most eight bounded recent native attempts retain labeled HTTP UUID versus stdio attempt
ID, exact session/generation, flags and allowlisted causes; the attempt count saturates.
The send boundary is observed without yielding and flushed later. Crash before that flush
still means UNKNOWN: an absent recorded flag never proves no command was sent. No raw
exception, parameter, request context, credential or transport object is execution evidence.
Wait-Task interception forwards receipts onto ordinary invocation; scene asks and MRTR
continuation legs refuse before handler effects. Ordinary explicit scene paths remain.

## Clock health and recovery

Within one open store, timestamps and expiry advance from its validated opening logical
time using monotonic elapsed time. Later wall-clock adjustments cannot prematurely
expire a key or extend result retention. A backward or invalid wall/monotonic sample
temporarily refuses receipt-protected operations. Availability checks sample clock
health without journal I/O; once valid samples catch up to the observed high-water
marks, operations can resume with the same records and installation identity.

Each metadata commit includes the last validated raw-wall high-water in the same
atomic record write. Its short clock snapshot lock is released before disk I/O.
Availability samples made after that snapshot become durable only through a later
metadata commit. Raw wall time and logical timestamps may differ when the wall clock
is coarse, stopped or adjusted forward; neither is substituted for the other.

Exclusive reopen validates raw wall time against the persisted raw-wall high-water
before recovery or pruning. A clock behind that mark refuses startup without altering
the records; correct the clock and reopen that same private directory. Logical time
starts at the greater of the current wall and persisted logical update times, so an
immediate restart within one coarse wall tick cannot move receipt timestamps backward.
Legacy schema 2 has no distinct raw-wall evidence and conservatively uses its persisted
logical update times as the wall floor until an ordinary commit upgrades the record.
A legacy timestamp ahead of the current wall continues to refuse until catch-up.

Time spent outside a process has no portable monotonic evidence, so persisted wall-time
expiry remains the restart boundary. No restart automatically replays an invocation.
Actual corruption or uncertain writes remain poisoned and require exclusive
reconciliation; clock catch-up cannot clear them.
Live workers continue to pin their keys, and credential authorization is unchanged.
An interrupted completion remains non-replayable; exclusive restart classifies
unobserved pending records as UNKNOWN.

## Bounds, expiry and privacy

Status/key TTL is fixed two hours from admission; result TTL is ten minutes from observation,
capped by status expiry. Reads/duplicates never renew either. Unexpired keys are never
evicted. Active expired keys stay pinned until all actual owners exit. Uncertain I/O
poisons protected admission until exclusive reopen/reconciliation.

Metadata is at most 8 KiB per record and 16 MiB including staging; records are capped at
1024 globally, 256 per owner and 128 per owner/project. Active calls are capped at 256/32/16
at those scopes. Results are at most 1 MiB each, with 64/16/8 MiB global/owner/project quotas
including two worst-case current+stage slots for active retention. One invocation has at
most 64 owned worker capabilities. Execution only shortens existing deadlines; its total
ceiling includes result/transport grace as listed below. Noncooperative actual cleanup
keeps its charges instead of pretending to stop.

Argument identity has independent encoded-byte, node-count and depth limits below. Decode, normalization,
encoding and detached result copies reserve conservative working space before allocation.
Existing ResponseOwner lifetimes retain delivery charges through actual HTTP handoff or
retained stdio flush. Aggregate receipt working space uses the response retained-space
ceiling below, independently of disk quotas. Oversize retained output keeps truthful
status with result_unavailable_reason=result_too_large.

The following limits are checked against the implementation by
`tools/tests/test_execution_receipt_limits.py`. They describe distinct accounting layers;
the argument identity ceiling does not replace the HTTP request-body limit.

| Constant | Maximum | Unit and scope |
| --- | ---: | --- |
| `EXECUTION_SECONDS` | 86,460 | Seconds per protected execution, including grace (24 hours plus 60 seconds) |
| `MAX_ARGUMENT_BYTES` | 33,554,432 | Encoded bytes per argument identity (32 MiB) |
| `MAX_ARGUMENT_NODES` | 1,000,000 | JSON nodes per argument identity |
| `MAX_ARGUMENT_DEPTH` | 64 | Nesting depth per argument identity |
| `MAX_RESPONSE_RETAINED_BYTES` | 536,870,912 | Aggregate receipt working-space ceiling (512 MiB), using the response limit constant |
| `RESULT_BYTES` | 1,048,576 | Bytes per retained application result (1 MiB), separate from aggregate disk quotas |

Result retention defaults off. Arbitrary application output may contain sensitive content,
including application credentials. Opting in stores exact bounded normalized application
output without generic secret detection or silent redaction. Excluded material is private
server credentials/context/transport data and reserved receipt/FastMCP/MCP protocol metadata;
SDK protocol/server metadata is regenerated. Public HTTP status is part of the REST result.

Storage follows existing file-fsync/atomic-replace behavior, with containing-directory fsync
on POSIX. Windows relies on the explicit private inherited ACL boundary and existing Windows
file/replace durability. Normal process loss and OS/power loss have different guarantees.

See [private store initialization and recovery](private-store-recovery.md) for
interrupted first startup, stable installation identities and refusal of ambiguous state.

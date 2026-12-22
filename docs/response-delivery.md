# Bounded MCP response delivery

Native response admission and client transport admission are separate limits. The
existing native workload and complete admitted MCP result graph retain their
64 MiB ceilings, including the existing result-envelope allowance. A result
containing both text and structured content consumes the complete graph budget;
duplicating a native payload does not increase that budget.

The legacy Unity stdio response decoder also checks the shared depth and node
limits before allocating JSON objects. Its 128 MiB framed envelope ceiling is
unchanged. Concurrent decoders reserve proportional raw/text working bytes and
decoded graph estimates in thread-safe budgets: at most `5 * 128 MiB + 4096`
raw/text bytes and the existing 512 MiB graph ceiling. These are working-set
reservations; the raw charge includes a growing bytearray's allocated spare
capacity, plus worst-case decoded Unicode storage, rather than logical bytes alone.
They are separate from downstream response delivery ownership; there is no fixed
two-decoder gate. A cancelled async caller cannot release a running
decoder's reservation. The worker checks the original command deadline before
and after parsing; a refused or late response after dispatch retains an unknown
execution outcome and never causes a mutation replay.

Unframed compatibility replies use an incremental byte scanner for strings,
escapes and nested containers, followed by one bounded complete-input decode.
Scalar roots require whitespace or EOF so a fragmented number is not truncated.
Trailing data in the received slab is rejected. As with any persistent unframed
stream, bytes arriving after a complete container/string cannot be distinguished
from a subsequent message without an external delimiter; framed transport avoids
that ambiguity.

The supported Codex client's stdio line and HTTP response limits are 8 MiB.
Ordinary tool results, resource/prompt reads and completed wait-task observations use an
8 MiB result budget minus 32 KiB reserved for the request ID, JSON-RPC envelope and
pinned SDK metadata. The stdio writer additionally checks actual serialized UTF-8
bytes, including the newline, before writing a frame.

The Python SDK's legacy HTTP mode can fail earlier. A single server-sent event
includes both the text and structured representations, so a result of about
0.5 MiB can already exceed the client's event buffer. Use the SDK's default
modern protocol, or request smaller pages or projections in legacy mode. A
client-side read failure does not establish whether a mutation ran. Check its
outcome before retrying.

Known tool/resource/template/prompt inventory methods, modern `server/discover`
and legacy initialization are also bounded. Oversized inventories return an
explicit MCP error with a retained handle in `error.data.delivery`; the server
does not silently omit catalog entries. The complete authorized inventory is
checked before the SDK's optional deduplication and pagination. The normal
repository catalogs fit this budget. This is not a general HTTP streaming-frame
limiter. Expected visible SDK tool, resource and prompt errors, including validation
errors, are bounded while preserving their MCP error semantics and recovery handles.
Small expected errors and unexpected-exception masking retain the pinned SDK's
behavior. Arbitrary other SDK-generated protocol errors, notifications and third-party
extension handlers outside these known response paths are not covered by the
HTTP adaptation. The exact stdio writer check still applies to their outgoing
frames and reports an unknown operation outcome if a response must be refused.

## Stdio pipe shutdown

The default SDK-claimed stdout pipe uses raw writes with exact partial-write
offsets. A frame has a 30-second output deadline. Cancellation allows at most
100 ms for an already handed-off frame to finish before interrupting the pipe
writer. POSIX pipes use nonblocking writes; Windows uses synchronous write
cancellation and waits for the registered worker to acknowledge completion.
The serial pipe writer owns a dedicated worker-admission token, so exhausted
shared AnyIO worker tokens cannot prevent it from starting and settling shutdown.
The Windows path does not depend on pipe support in `os.set_blocking`, which
starts in Python 3.12; it also supports the server's Python 3.11 API floor.

Cancellation is only a request to stop I/O: bytes and response reservations stay
owned until the actual worker exits, and SDK descriptors are restored afterward.
An interrupted partial frame is never restarted or followed by a replacement
frame on that session. Output failure says nothing new about native execution;
existing known results/receipts remain authoritative and unknown mutations must
not be replayed to retrieve their output.

Explicit caller-supplied binary/text sinks and non-pipe destinations retain the
existing settle-before-release contract. The transport cannot impose an OS pipe
wakeup on an opaque sink or close a caller-owned stream. The physical bound is
therefore specific to supported default pipes and requires the OS cancellation
operation to succeed; an OS wakeup error still cannot authorize abandoning a
live worker or releasing its memory early.

## Recovering a large result

When an admitted result exceeds the client delivery budget, its response contains
`delivery.state = "retained"` and an opaque `response_id`. This changes delivery;
it does not execute the operation again. The summary preserves the original MCP
error flag, bounded outcome evidence and execution receipt metadata. The complete
admitted result, including its original content, structured content and metadata,
is retained as immutable UTF-8 JSON bytes before the final SDK envelope.

By default, `execute_code` uses a 56 KiB delivery threshold including the text
and structured copies. An oversized result includes a `next_call` for the
original project and may include a short string preview. Follow the handle even
if the preview looks complete. Clients that accept large inline results can set
`response_mode="inline"` to use the regular server limit. Client display and
transcript limits can be lower than either limit.

For a readable page, pass the returned `next_call.arguments` to `read_response`.
Keep the same project, handle and format for subsequent calls.

```json
{
  "response_id": "<delivery.response_id>",
  "unity_instance": "<original project hash>",
  "format": "text",
  "offset": 0
}
```

Append `data.text` in order. Text pages contain up to 8 KiB of original JSON
and end on a UTF-8 boundary. Every offset is a **byte** offset. Copy
`data.next_offset` exactly until it is null. An offset inside a character
returns `response_offset_invalid`. Verify the UTF-8 byte count and SHA-256
against the original handle before parsing the complete JSON.

For binary-safe assembly, the default `format="base64"` returns
`data.data_base64` with up to 16 KiB of original bytes for compact handles or
256 KiB for standard ones. Decode and join the bytes before decoding UTF-8.
The Python assembler defaults to 1 MiB and the corresponding page count.
To fetch larger handles, set both `max_bytes` and `max_pages` within the
client limits and allow enough time. Neither format accepts a path or page size.

The scenario artifact regression runs two readers against the same retained response
through the FastMCP HTTP application. Its ASGI transport pauses the first reader
during its second page. The second reader assembles the response, verifies the
handle digest and checks a 1536 by 1536 PNG against the hash in its accompanying
report. Cancelling the paused send releases its response owner. A truncated page
and an expired handle both produce explicit assembly errors. The test checks that
the original tool ran exactly once and that expiry reclaimed the retained bytes.
The test exercises application delivery in-process.

Run the regression and the client assembly controls from `Server`.

```powershell
$env:UNITY_MCP_RUN_HTTP_TESTS = '1'
& .venv/Scripts/python.exe -m pytest -q -p no:cacheprovider tests/http/test_scenario_artifact_delivery.py tests/test_retained_response_assembly.py
```

If the original call supplied `unity_instance`, pass it on each page and on release.
Python clients can pass `unity_instance=...` to `utils.retained_response.assemble_response`.
The originating server can read or release the result even after the Editor disconnects
when given the complete 16-hex project hash or the exact `Name@hash` captured with
the result. The name is compared with the original saved selector even if the project
has since been renamed. Prefixes and stdio ports still require live resolution.
Omitting the selector uses normal project selection, including a legacy session's
active instance. An explicit artifact lookup leaves that selection unchanged.

Call `read_response` with `release = true` to discard a result explicitly. A read
does not extend its ten-minute monotonic lifetime. Repeated observations of the
same immutable task result reuse an existing handle without extending expiry.
The durable task journal keeps its original result; task cancellation, receipt
handling and native execution are independent of this delivery cache.

## Ownership and capacity

Handles belong to one running FastMCP server, authenticated principal and resolved
Unity project. Legacy protocol handles also belong to the originating MCP session.
Modern sessionless requests use the authenticated principal and project domain.
Host thread metadata, including Codex `threadId`, does not partition this authority.
Two modern callers in the same principal/project domain can use the same retained
handle while its server process remains alive. Releasing one handle does not release
another distinct result. See [shared connections](development/shared-connections.md)
for actual-client lifetime checks and their project-routing evidence boundary.
Remote reads check the current credential lease and require at least the grants
captured with the original tool response. Task observations retain their existing
read-grant requirement. Missing, expired, released and foreign handles all return
`response_not_found` without reading result bytes. Restarting the server invalidates
these process-local handles.

The cache holds at most 256 MiB and 64 results per server, with at most 128 MiB and
16 standard and 32 compact results per principal. Both classes share the same
per-principal byte budget. The cache charges actual encoded bytes for retained
results. It adds no admission or concurrency limit to ordinary operations. Live
handles are never evicted to admit another result. Expired bytes are reclaimed on
the next cache operation or server collection; retained bytes remain quota bounded
while idle. Response-owner release and cancellation cannot invalidate another
request's artifact or release a native worker's existing reservation early.

If retention capacity or a safe delivery scope is unavailable, the response says
`delivery.state = "unavailable"` and `retry_safe = false`. Its original operation
outcome remains separate from this delivery failure. A successful mutation is not
reported as failed merely because its full response cannot be retained. Use an
existing execution receipt or native job identifier to observe an uncertain
operation; repeating a mutation to retrieve output is unsafe. This fallback is
explicit and does not promise recovery of unavailable bytes.

The MCP read tool is the retrieval interface. Existing REST/CLI workloads retain
their existing workload limits; a separate CLI invocation cannot claim another
legacy MCP session's delivery handles.

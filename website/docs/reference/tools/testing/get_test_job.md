---
title: get_test_job
sidebar_label: get_test_job
description: "Polls an async Unity test job by job_id."
---

# `get_test_job`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `testing` &nbsp;·&nbsp; **Module:** `services.tools.run_tests`

**Maturity:** `stable` (support status; independent of enabled state, readiness and permissions).

## Description

Polls an async Unity test job by job_id.

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `job_id` | `str` | yes | Job id returned by run_tests |
| `include_failed_tests` | `bool` | — | Include details for failed/skipped tests only (default: false) |
| `include_details` | `bool` | — | Include details for all tests (default: false) |
| `wait_timeout` | `int \| None` | — | If set, wait up to this many seconds for tests and native cleanup to complete. Reduces polling frequency and avoids client-side loop detection. Recommended: 30-60 seconds, or 300+ for large projects. Transient reload failures are observed within this one wait budget without restarting the job. On expiry results remain available with native_cleanup_pending and retry guidance. Native recovery requiring manual inspection returns immediately. Older packages without release evidence return on terminal test status. |
| `page_size` | `int \| None` | — | Terminal detail page size; requires a detail flag. Running jobs return progress until results are available. |
| `cursor` | `str \| None` | — | Opaque next_cursor from a result page |
| `unity_instance` | `str \| int \| None` | — | Target Unity instance for this call: Name@hash or hash prefix; an integer selects only that exact port over stdio and is rejected over HTTP. Read mcpforunity://instances for available targets. Omit to use the legacy active selection or the sole available instance. |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
### Wait for a run to finish

> Wait for the test job I just started and show the failures.

```json
{
  "job_id": "<job_id from run_tests>",
  "wait_timeout": 60,
  "include_failed_tests": true
}
```

This example waits up to 60 seconds. A terminal status can be `succeeded`, `failed`, `cancelled` or `inconclusive`. If the wait expires while the job is running or `data.native_cleanup_pending` is true, poll the same job ID again. The wait budget applies to observation. The Unity job continues on its own deadline.

### Check progress without waiting

> How far along is the test run?

```json
{
  "job_id": "<job_id from run_tests>"
}
```

While tests are running, `data.progress` gives the completed and total counts, the current test, and up to 25 entries in `failures_so_far`.

* **Failed assertion.** A completed suite with two failing assertions can return `data.status="failed"`, `data.completion_kind="completed"` and `data.result.summary.failed=2`. Use the final summary for counts and request details for messages and stack traces. Page retained results to inspect failures beyond the progress sample.
* **Initialization failure.** If the runner timed out before any test started, the job can return `data.status="failed"` with `data.result=null`. Read `data.error`, `data.completion_kind` and the progress information to diagnose the interruption.

Polling preserves desktop focus and minimized windows by default. The local server's legacy recovery requires `UNITY_MCP_ENABLE_FOCUS_NUDGE=1` and a server restart; `UNITY_MCP_DISABLE_FOCUS_NUDGE=1` overrides it. With recovery enabled, a running, unfocused job without progress for more than 3 s may temporarily activate Unity and restore a minimized window. Returning focus does not re-minimize Unity. Attempts are bounded per job, and reported background execution skips recovery. Hosted servers never perform it. A long-running test alone does not mean recovery is needed; `data.progress.focus_nudge_status` reports `disabled` when it is off.

### Get details for every test

> Show me the result of every test, not just the failures.

```json
{
  "job_id": "<job_id from run_tests>",
  "include_details": true
}
```

`include_details` selects all test rows. Use `include_failed_tests` on its own to select non-passing rows. A large run can truncate inline details even when the final summary is available.

### Page through retained failures

```json
{
  "job_id": "<job_id from run_tests>",
  "include_failed_tests": true,
  "page_size": 50
}
```

For a terminal job with retained results, read `data.result_page.items`. While `has_more` is true, copy `data.result_page.next_cursor` into the next request's `cursor` and keep the same job and detail selection. If the retained rows are unavailable, inspect `data.result_availability` and use any available final summary.
<!-- examples:end -->


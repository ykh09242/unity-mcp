---
title: run_tests
sidebar_label: run_tests
description: "Checks project changes and loaded sources before starting a Unity test job."
---

# `run_tests`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `testing` &nbsp;·&nbsp; **Module:** `services.tools.run_tests`

**Maturity:** `stable` (support status; independent of enabled state, readiness and permissions).

## Description

Checks project changes and loaded sources before starting a Unity test job. Large local scans can take minutes and consume the initial wait_timeout observation budget. Poll get_test_job with the returned job_id.

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `mode` | `Literal['EditMode', 'PlayMode']` | — | Unity test mode to run |
| `test_names` | `list[str] \| str \| None` | — | Full names of specific tests to run |
| `group_names` | `list[str] \| str \| None` | — | Same as test_names, except it allows for Regex |
| `category_names` | `list[str] \| str \| None` | — | NUnit category names to filter by |
| `assembly_names` | `list[str] \| str \| None` | — | Assembly names to filter tests by |
| `include_failed_tests` | `bool` | — | Include details for failed/skipped tests only (default: false) |
| `include_details` | `bool` | — | Include details for all tests (default: false) |
| `init_timeout` | `int \| None` | — | Initialization timeout in milliseconds (1..2147483647). PlayMode tests may need longer due to domain reload (default: 120000; native maximum: 3600000). |
| `run_timeout_ms` | `int \| None` | — | Opt-in native job deadline in milliseconds, including queue/setup. Requires exact supported native control; wait timeout does not cancel Unity. |
| `clear_stuck` | `bool` | — | Clear an orphaned running job instead of starting a run. Use when a job was lost to a domain reload and is blocking every subsequent run. |
| `require_source_freshness` | `bool` | — | Require source, compilation and loaded assembly evidence; upgraded native peers always recheck admission |
| `wait_timeout` | `int` | — | Optional initial status observation, in seconds. |
| `refresh_if_dirty` | `bool` | — | Set false to skip optional asset refreshes before this command. True preserves the operation's existing refresh policy and permissions. |
| `scene_save_policy` | `Literal['save', 'preserve'] \| None` | — | preserve refuses dirty scenes; save writes named dirty scenes and refuses untitled edits. Omit for legacy named-scene saving. Poll scene_preparation for outcomes. |
| `case_id` | `str \| None` | — | Select one case from mcpforunity://tests using its mode and snapshot. Ambiguous cases are refused before execution. |
| `snapshot` | `str \| None` | — | Discovery snapshot returned with case_id. |
| `unity_instance` | `str \| int \| None` | — | Target Unity instance for this call: Name@hash or hash prefix; an integer selects only that exact port over stdio and is rejected over HTTP. Read mcpforunity://instances for available targets. Omit to use the legacy active selection or the sole available instance. |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
### Run every EditMode test

> Run all EditMode tests and tell me what failed.

```json
{
  "mode": "EditMode",
  "include_failed_tests": true
}
```

Returns immediately with a `job_id` and `status: "running"`. Poll it with [`get_test_job`](./get_test_job.md) — the results are not in this response.

### Run specific tests by full name

> Re-run only `InventoryTests.AddItem_IncreasesCount`.

```json
{
  "mode": "EditMode",
  "test_names": ["MyGame.Tests.InventoryTests.AddItem_IncreasesCount"],
  "include_failed_tests": true
}
```

`test_names` accepts a full name (namespace, class, method) or a list of full names. Omit a filter to run without that constraint. Each supplied test, group, category or assembly filter must contain at least one non-blank name. If an automated selection produces an empty list, the request is rejected before a job starts.

### Run a whole namespace with a regex

> Run every test under `MyGame.Tests.Inventory`.

```json
{
  "mode": "EditMode",
  "group_names": ["^MyGame\\.Tests\\.Inventory"]
}
```

Each `group_names` entry is a regular expression matched against the full test name, not a name that has to match exactly. Filters can be combined with `category_names` and `assembly_names`.

### Run PlayMode tests from one assembly

> Run the PlayMode tests in `MyGame.PlayModeTests`.

```json
{
  "mode": "PlayMode",
  "assembly_names": ["MyGame.PlayModeTests"],
  "init_timeout": 120000
}
```

This example sets `init_timeout` to the Editor default of 120000 ms. Omit it to use that default. If a domain reload delays PlayMode startup, increase the initialization allowance up to the native maximum of 3600000 ms. This setting covers startup only. `wait_timeout` controls how long the caller waits and does not cancel the test job.

### Unblock a run lost to a domain reload

> Every `run_tests` call fails because an old job is still marked as running.

```json
{
  "clear_stuck": true
}
```

Only clears the orphaned job; it does not start a run. The response says `Stuck job cleared.` or `No running job to clear.` Start the run again afterwards. `clear_stuck` does not check whether the job is still alive: it marks any job in the `running` state as failed. If a run is really in progress, `run_tests` answers `tests_running` with `retry_after_ms`; wait for it instead, because clearing it does not stop the tests already running in Unity.
<!-- examples:end -->


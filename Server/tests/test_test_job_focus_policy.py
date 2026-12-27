"""Test-job focus budgets and identity routing without desktop activation."""

from tests.timing import await_signal, watchdog_timeout

import asyncio
import json
import re
from collections import OrderedDict
from contextlib import asynccontextmanager
from itertools import count
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

import services.tools.run_tests as mod


def snapshot(update=100, completed=0, **progress):
    return {
        "job_id": "job",
        "status": "running",
        "last_update_unix_ms": update,
        "progress": {"completed": completed, "editor_is_focused": False, **progress},
    }


@pytest.fixture
def policy(monkeypatch):
    monkeypatch.setattr(mod, "_nudge_states", OrderedDict())
    monkeypatch.setattr(mod, "_terminal_nudge_jobs", OrderedDict())
    monkeypatch.setattr(mod, "_pending_focus_reads", {})
    monkeypatch.setattr(mod, "_background_tasks", set())
    monkeypatch.setattr(mod, "_active_nudge_task", None)
    monkeypatch.setattr(mod, "_poll_observation_order", count())
    monkeypatch.setattr(mod.config, "transport_mode", "stdio")
    monkeypatch.setattr(mod.config, "http_remote_hosted", False)
    monkeypatch.delenv("UNITY_MCP_DISABLE_FOCUS_NUDGE", raising=False)
    monkeypatch.setenv("UNITY_MCP_ENABLE_FOCUS_NUDGE", "1")
    monkeypatch.setattr(mod.focus_nudge, "_BASE_NUDGE_INTERVAL_S", 0)
    monkeypatch.setattr(mod.focus_nudge, "_MAX_NUDGE_INTERVAL_S", 0)
    monkeypatch.setattr(mod, "_get_unity_project_path", AsyncMock(return_value=r"C:\Project"))
    nudge = AsyncMock(return_value=True)
    monkeypatch.setattr(mod, "nudge_unity_focus", nudge)
    return nudge


async def poll(
    data=None, instance="Game@hash", user=None, job="job", wait=True, observation_order=None
):
    data = snapshot() if data is None else data
    await mod._update_job_nudge(
        instance, user, job, data, wait=wait, observation_order=observation_order
    )
    return data


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "route",
    [
        "cancel_test_job",
        "get_test_job",
        "wait",
        "batch_execute",
        "incomplete_outcome",
        "legacy",
        "clear",
        "other",
        "mismatch",
        "inspection",
        "background",
        "compiling",
        "asset_import",
    ],
)
async def test_passive_observation_retires_only_the_same_activation(policy, monkeypatch, route):
    import services.tools.wait_for_operation as wait

    started = asyncio.Event()
    release = asyncio.Event()

    async def hold(**kwargs):
        started.set()
        await release.wait()

    policy.side_effect = hold
    await poll(wait=False)
    await await_activation(started, "pending activation")
    retired = policy.await_args.kwargs["retired"]
    instance = "Other@second" if route == "other" else "hash"
    command = "cancel_test_job" if route == "cancel_test_job" else "get_test_job"
    params = {"job_id": "job"}
    data = snapshot(editor_is_focused=True)
    if route == "inspection":
        data = snapshot()
        data.update(
            native_control={"released": False},
            recovery={
                "source": "tests",
                "mode": "restart_required",
                "job_id": "job",
                "phase": "native_cleanup",
                "reason": "test_ownership_evidence_lost",
                "message": "Native recovery evidence.",
            },
        )
        assert mod.native_test_settlement(data).requires_inspection
    elif route == "background":
        data = snapshot(run_in_background=True)
    elif route in ("compiling", "asset_import"):
        data = snapshot(blocked_reason=route)
    elif route not in ("wait", "get_test_job"):
        data.update(status="cancelled", job_id="other" if route == "mismatch" else "job")
    reply = {"success": True, "data": data}
    if route in ("batch_execute", "incomplete_outcome", "legacy"):
        params = {"commands": [{"tool": command, "params": params}]}
        reply = {
            "success": True,
            "data": {
                "results": [{"tool": command, "callSucceeded": True, "result": reply}],
                "outcomes": [{"index": 0}],
            },
        }
        if route == "batch_execute":
            reply["data"]["outcomes"][0].update(tool=command, state="succeeded")
        if route == "legacy":
            del reply["data"]["outcomes"]
        command = "batch_execute"
    elif route == "clear":
        command, params, reply = (
            "run_tests",
            {"clear_stuck": True},
            {"success": True, "data": {"cleared": True}},
        )
    try:
        if route == "wait":
            monkeypatch.setattr(
                wait, "async_send_command_with_retry", AsyncMock(return_value=reply)
            )
            await wait.fetch_status(
                wait.ObservationTarget(instance, None, "generation", None), "test", "job"
            )
        else:
            await mod.unity_transport.send_with_unity_instance(
                AsyncMock(return_value=reply), instance, command, params
            )
        assert retired.is_set() == (route not in {"other", "mismatch", "incomplete_outcome"})
        assert "focus_nudge_attempts" not in data["progress"]
        policy.assert_awaited_once()
    finally:
        release.set()
        await drain()


@pytest.fixture
def available_desktop(policy, monkeypatch):
    """Run the real activation logic with desktop availability independent of PATH."""
    focus = mod.focus_nudge
    monkeypatch.setattr(mod, "nudge_unity_focus", focus.nudge_unity_focus)
    monkeypatch.setattr(focus, "_is_available", lambda: True)
    monkeypatch.setattr(focus, "_nudge_in_flight", False)
    for name in ("_last_nudge_time", "_consecutive_nudges", "_last_progress_time"):
        monkeypatch.setattr(focus, name, 0)
    return focus


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "change",
    [
        "none",
        "older",
        "away",
        "terminal",
        "terminal_true",
        "terminal_old",
        "verified_away",
        "before_activation",
        "before_pair",
        "terminal_batch",
        "succeeded",
        "failed",
        "cancelled",
        "inconclusive",
        "passive",
    ],
)
async def test_focus_loss_during_hold_permanently_revokes_restore(
    available_desktop, monkeypatch, change
):
    focus = available_desktop
    monkeypatch.setattr(focus, "platform", SimpleNamespace(system=lambda: "Windows"))
    # Keep the hold distinct from the 0.5 s activation delay on any host.
    monkeypatch.setattr(focus, "_DEFAULT_FOCUS_DURATION_S", 3.0)
    monkeypatch.setattr(
        focus, "_get_frontmost_app", lambda: focus._FrontmostAppInfo(name="Other", window_handle=10)
    )
    calls = []

    def activate(*args):
        calls.append(args[0])
        return True

    monkeypatch.setattr(focus, "_focus_app", activate)
    holding, release = asyncio.Event(), asyncio.Event()
    original_sleep = asyncio.sleep

    async def sleep(seconds):
        if seconds == focus._DEFAULT_FOCUS_DURATION_S:
            holding.set()
            await release.wait()
        else:
            await original_sleep(0)

    monkeypatch.setattr(focus.asyncio, "sleep", sleep)
    await poll(wait=False)
    before_activation = next(mod._poll_observation_order)
    second_before_activation = next(mod._poll_observation_order)
    try:
        await await_activation(holding, "focus hold")
        if change == "before_pair":
            await poll(
                snapshot(editor_is_focused=True), wait=False, observation_order=before_activation
            )
            await poll(snapshot(), wait=False, observation_order=second_before_activation)
        if change in ("verified_away", "before_activation"):
            await poll(
                snapshot(),
                wait=False,
                observation_order=next(mod._poll_observation_order)
                if change == "verified_away"
                else before_activation,
            )
        await poll(snapshot(editor_is_focused=True), wait=False, observation_order=10)
        if change in {"older", "away"}:
            await poll(snapshot(), wait=False, observation_order=9 if change == "older" else 11)
            await poll(snapshot(editor_is_focused=True), wait=False, observation_order=12)
        if change == "terminal_batch":
            for order, flag in enumerate([True, False, True], 11):
                data = snapshot(editor_is_focused=flag)
                data["status"] = "succeeded"
                mod._observe_nudge("Game@hash", None, "job", data, order, passive=True)
        if change == "terminal":
            await poll({"status": "succeeded"}, wait=False, observation_order=11)
        elif change in (
            "succeeded",
            "failed",
            "cancelled",
            "inconclusive",
            "terminal_true",
            "terminal_old",
            "passive",
        ):
            data = snapshot(editor_is_focused=change == "terminal_true")
            data["status"] = (
                change if change in ("failed", "cancelled", "inconclusive") else "succeeded"
            )
            if change == "passive":
                mod._observe_nudge("Game@hash", None, "job", data, 11, passive=True)
            else:
                await poll(
                    data, wait=False, observation_order=9 if change == "terminal_old" else 11
                )
    finally:
        release.set()
        await drain()
    assert calls[0] == "Unity"
    assert len(calls) == (
        1
        if change
        in (
            "away",
            "terminal_batch",
            "verified_away",
            "succeeded",
            "failed",
            "cancelled",
            "inconclusive",
            "passive",
        )
        else 2
    )


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "newer", ["focused", "terminal", "clear", "clear_expired", "clear_full", "cancel"]
)
async def test_first_wait_keeps_focus_fence_through_generation_recheck(policy, monkeypatch, newer):
    from services.tools import test_job_wait as waiting

    ready = asyncio.Event()
    release = asyncio.Event()

    async def fetch(*args, **kwargs):
        ready.set()
        return {"success": True, "data": snapshot()}

    async def generation(*args):
        if ready.is_set() and not release.is_set():
            if newer == "cancel":
                raise asyncio.CancelledError()
            data = snapshot(editor_is_focused=newer == "focused")
            if newer == "terminal":
                data["status"] = "succeeded"
            cmd, params = ("get_test_job", {"job_id": "job"})
            if newer.startswith("clear"):
                cmd, params, data = "run_tests", {"clear_stuck": True}, {"cleared": True}
            if newer == "clear_full":
                monkeypatch.setattr(mod, "_MAX_NUDGE_STATES", 1)
                await poll(snapshot(editor_is_focused=True), job="other")
            if newer == "clear_expired":
                await poll(snapshot(editor_is_focused=True))
            await mod.unity_transport.send_with_unity_instance(
                AsyncMock(return_value={"success": True, "data": data}), "hash", cmd, params
            )
            if newer == "clear_full":
                await poll({"status": "succeeded"}, job="other")
            if newer == "clear_expired":
                for state in mod._nudge_states.values():
                    state.last_seen -= mod._NUDGE_STATE_TTL_S + 1
            release.set()
        return "same-generation"

    monkeypatch.setattr(waiting, "_poll_generation", generation)
    monkeypatch.setattr(mod, "get_unity_instance_from_context", AsyncMock(return_value="Game@hash"))
    monkeypatch.setattr(mod.unity_transport, "send_job_observation", fetch)
    call = mod.get_test_job(SimpleNamespace(), "job", wait_timeout=0.2)
    if newer == "cancel":
        with pytest.raises(asyncio.CancelledError):
            await call
    else:
        await call
        assert release.is_set()
    await drain()
    assert not mod._pending_focus_reads
    policy.assert_not_awaited()


@asynccontextmanager
async def delayed_first_read(monkeypatch, target, *, focused=False, pressure=None):
    started, release = asyncio.Event(), asyncio.Event()
    if pressure == "expired":
        await poll(snapshot(editor_is_focused=True), instance=target)
        next(iter(mod._nudge_states.values())).last_seen -= mod._NUDGE_STATE_TTL_S + 1
    elif pressure == "full":
        for index in range(mod._MAX_NUDGE_STATES):
            await poll(snapshot(editor_is_focused=True), instance=target, job=f"other-{index}")

    async def delayed(*args, **kwargs):
        started.set()
        await release.wait()
        return {"success": True, "data": snapshot(editor_is_focused=focused)}

    monkeypatch.setattr(mod, "get_unity_instance_from_context", AsyncMock(return_value=target))
    monkeypatch.setattr(mod.unity_transport, "send_job_observation", delayed)
    pending = asyncio.create_task(mod.get_test_job(SimpleNamespace(), "job"))
    try:
        await await_signal(started, "first active read", producers=(pending,))
        yield
        if pressure == "full":
            await poll({"status": "succeeded"}, instance=target, job="other-0")
        elif pressure == "expire_after":
            for state in mod._nudge_states.values():
                state.last_seen -= mod._NUDGE_STATE_TTL_S + 1
    finally:
        release.set()
        await pending
        await drain()
    assert not mod._pending_focus_reads


@pytest.mark.asyncio
@pytest.mark.parametrize("pressure", ["expired", "full"])
async def test_cleanup_survives_cancellation_of_another_reader(policy, monkeypatch, pressure):
    async with delayed_first_read(monkeypatch, "Game@hash", pressure=pressure):
        started = asyncio.Event()

        async def blocked(*args, **kwargs):
            started.set()
            await asyncio.Event().wait()

        monkeypatch.setattr(mod.unity_transport, "send_job_observation", blocked)
        other = asyncio.create_task(mod.get_test_job(SimpleNamespace(), "job"))
        try:
            await await_signal(started, "second active read", producers=(other,))
            params, reply = cleanup_command("run_tests", True)
            await mod.unity_transport.send_with_unity_instance(
                AsyncMock(return_value=reply), "hash", "run_tests", params
            )
        finally:
            other.cancel()
            with pytest.raises(asyncio.CancelledError):
                await other
        assert mod._pending_focus_reads
    policy.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("command", ["get_test_job", "cancel_test_job"])
@pytest.mark.parametrize("pressure", ["expired", "full"])
async def test_pending_read_outlives_passive_terminal_tombstone(
    policy, monkeypatch, command, pressure
):
    monkeypatch.setattr(mod, "_MAX_NUDGE_STATES", 1)
    async with delayed_first_read(monkeypatch, "Game@hash"):
        reply = {"success": True, "data": {"job_id": "job", "status": "cancelled"}}
        await mod.unity_transport.send_with_unity_instance(
            AsyncMock(return_value=reply), "hash", command, {"job_id": "job"}
        )
        key = next(iter(mod._terminal_nudge_jobs))
        if pressure == "expired":
            mod._terminal_nudge_jobs[key] -= mod._NUDGE_STATE_TTL_S + 1
        else:
            await poll({"status": "succeeded"}, job="other")
    assert key not in mod._terminal_nudge_jobs and key not in mod._nudge_states
    policy.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("pressure", [None, "full", "expire_after"])
@pytest.mark.parametrize("route", ["focus", "background", "clear", "newer_unfocused"])
async def test_passive_read_blocks_an_older_first_request(policy, monkeypatch, route, pressure):
    async with delayed_first_read(
        monkeypatch, "Game@hash", focused=route == "newer_unfocused", pressure=pressure
    ):
        if route == "clear":
            command, params, data = "run_tests", {"clear_stuck": True}, {"cleared": True}
        else:
            command, params, data = (
                "get_test_job",
                {"job_id": "job"},
                snapshot(
                    editor_is_focused=route == "focus", run_in_background=route == "background"
                ),
            )
        await mod.unity_transport.send_with_unity_instance(
            AsyncMock(return_value={"success": True, "data": data}), "hash", command, params
        )
    policy.assert_not_awaited()


def cleanup_command(operation, value, cleared=True):
    params = {"clear_stuck": value}
    data = {"cleared": cleared}
    if operation == "run_tests":
        return params, {"success": True, "data": data}
    from tests.test_batch_settlement import batch

    commands = [{"tool": "run_tests", "params": params}]
    params = {"commands": commands}
    if operation == "batch_apply_preview":
        params["preview"] = {"token": "fixture"}
    return params, batch(commands, data)


@pytest.mark.asyncio
@pytest.mark.parametrize("pressure", ["expired", "full"])
@pytest.mark.parametrize("mode", ["http", "stdio"])
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("tool", ["run_tests", "get_test_job", "cancel_test_job"])
@pytest.mark.parametrize("legacy", [True, False])
@pytest.mark.parametrize(
    "change",
    [
        "none",
        "omitted",
        "false_marker",
        "not_dispatched",
        "outer_refusal",
        "positive_refusal",
        "partial",
        "partial_refusal",
        "partial_unknown",
        "partial_transport_error",
        "partial_missing_status",
        "truncated",
    ],
)
async def test_passive_batch_agrees_with_first_and_retained_verdict(
    policy, monkeypatch, mode, operation, tool, legacy, change, pressure
):
    from services.batch_member_checks import check_raw_batch
    from transport.execution_receipts import _checked_rest_replay

    params, raw = cleanup_command(operation, True)
    data = raw["data"]
    member = data["results"][0]
    if tool != "run_tests":
        params["commands"][0] = {"tool": tool, "params": {"job_id": "job"}}
        member["tool"] = data["outcomes"][0]["tool"] = tool
        member["result"]["data"] = snapshot(editor_is_focused=True)
    partial = change.startswith("partial")
    if partial:
        params["commands"].append({"tool": "read_console", "params": {"action": "get"}})
        raw.update(success=False, error="One or more commands failed.")
        data.update(requestedCount=2, attemptedCount=2, callFailureCount=1)
        data["outcomes"].append(
            {"tool": "read_console", "index": 1, "state": "failed", "reason": "error"}
        )
        data["results"].append(
            {"tool": "read_console", "callSucceeded": False, "result": {"success": False}}
        )
        if change == "partial_refusal":
            raw["dispatch"] = "not_dispatched"
        elif change in ("partial_transport_error", "partial_missing_status"):
            del raw["success"]
            raw["dispatch"] = "not_dispatched"
            if change == "partial_transport_error":
                raw["status"] = "error"
    if legacy:
        raw["data"] = {
            key: data[key] for key in ("results", "callSuccessCount", "callFailureCount")
        }
    if change == "partial_unknown":
        raw["data"]["dispatch"] = "unknown"
    if change in ("omitted", "false_marker"):
        member["resultOmitted"] = change == "omitted"
    elif change in ("not_dispatched", "outer_refusal", "positive_refusal"):
        raw["success"] = change == "positive_refusal"
        if change == "outer_refusal":
            raw = {"status": "success", "result": raw}
        raw["execution_receipt"] = {"status": "not_dispatched"}
    elif change == "truncated":
        member["toolTruncated"] = True
    send = AsyncMock(return_value=raw)
    monkeypatch.setattr(mod.config, "transport_mode", mode)
    monkeypatch.setattr(mod.PluginHub, "send_command_for_instance", send)
    async with delayed_first_read(monkeypatch, "Game@hash", pressure=pressure):
        value = await mod.unity_transport.send_with_unity_instance(send, "hash", operation, params)
        result = check_raw_batch(value, params, "hash")
        for replay in (False, True):
            if replay:
                result = _checked_rest_replay(
                    operation, params, "hash", json.loads(json.dumps(result))
                )
            assert result["success"] is (change == "none")
            detail = result["data"]
            if change in ("not_dispatched", "outer_refusal", "positive_refusal"):
                assert detail == {"dispatch": "not_dispatched"}
            else:
                credited = change in ("none", "partial")
                assert detail["results"][0]["callSucceeded"] is credited
                assert (detail["callSuccessCount"], detail["callFailureCount"]) == (
                    int(credited),
                    int(partial) + int(not credited),
                )
    send.assert_awaited_once()
    assert policy.await_count == int(change not in ("none", "partial"))


@pytest.mark.asyncio
@pytest.mark.parametrize("command", ["get_test_job", "cancel_test_job"])
@pytest.mark.parametrize(
    "placement",
    [
        "row",
        "wrapper",
        "handler",
        "control",
        "row_control",
        "outer_control",
        "inner_control",
        "ambiguous",
        "undelivered",
        "not_started",
        "matching_release",
        "outcome",
        "outcome_data",
    ],
)
async def test_observed_member_and_focus_require_one_identity(
    policy, monkeypatch, command, placement
):
    from services.batch_member_checks import check_raw_batch
    from tests.test_batch_settlement import batch
    from transport.execution_receipts import _checked_rest_replay

    key = "jobId" if command == "get_test_job" else "job_id"
    commands = [{"tool": command, "params": {key: "job"}}]
    params = {"commands": commands}
    raw = batch(commands, snapshot(editor_is_focused=True))
    row = raw["data"]["results"][0]
    row["data"] = {"job_id": "other" if placement == "row" else "job"}
    wrapper = {"status": "success", "result": row["result"]}
    if placement == "wrapper":
        wrapper["data"] = {"job_id": "other"}
    elif placement == "handler":
        wrapper["result"]["data"]["job_id"] = "other"
    elif placement == "not_started":
        row["data"]["execution"] = "not_started"
    elif placement in ("outcome", "outcome_data"):
        outcome = raw["data"]["outcomes"][0]
        target = outcome if placement == "outcome" else outcome.setdefault("data", {})
        target["execution"] = "not_started"
    elif placement == "undelivered":
        from transport.command_resume import completed_delivery_error

        wrapper["data"] = completed_delivery_error(command, "result_payload_limit")["data"]
    elif placement != "control":
        wrapper["result"]["data"]["status"] = "succeeded"
        target = {"row_control": row, "outer_control": wrapper}.get(placement, wrapper["result"])
        target.setdefault("data", {})["native_control"] = {
            "job_id": "other" if placement.endswith("_control") else "job",
            "released": True,
            "ambiguous": placement == "ambiguous",
        }
    valid = placement in ("control", "matching_release")
    row["result"] = wrapper
    async with delayed_first_read(monkeypatch, "Game@hash", pressure="expired"):
        await mod.unity_transport.send_with_unity_instance(
            AsyncMock(return_value=raw), "hash", "batch_execute", params
        )
        checked = check_raw_batch(raw, params)
        for value in (
            checked,
            _checked_rest_replay("batch_execute", params, "hash", json.loads(json.dumps(checked))),
        ):
            assert value["success"] is valid
            assert value["data"]["results"][0]["callSucceeded"] is value["success"]
    assert policy.await_count == int(not valid)


def test_job_observation_and_focus_consumers_are_classified():
    # Include the standalone harness, transport wrappers and retained-result readers.
    root = Path(__file__).resolve().parents[2]
    pattern = re.compile(
        r"\b(?:checked_test_job_observation|confirmed_job_observation|normalize_requested_job|"
        r"normalize_job_probe|test_observation_member|capture_focus_observer|_passive_job_observer|"
        r'native_test_settlement|native_control_matches|test_settled)\b|\.get\("native_control"'
    )
    consumers = {
        path.relative_to(root).as_posix()
        for base in (root / "Server" / "src", root / "tools")
        for path in base.rglob("*.py")
        if "tests" not in path.relative_to(base).parts
        and pattern.search(path.read_text(encoding="utf-8"))
    }
    assert consumers == {
        "tools/local_harness.py",
        "Server/src/cli/commands/editor.py",
        "Server/src/cli/utils/connection.py",
        "Server/src/cli/utils/followup.py",
        "Server/src/models/unity_response.py",
        "Server/src/services/batch_member_checks.py",
        "Server/src/services/test_selectors.py",
        "Server/src/services/tools/cancel_test_job.py",
        "Server/src/services/tools/run_tests.py",
        "Server/src/services/tools/test_job_wait.py",
        "Server/src/services/tools/wait_for_operation.py",
        "Server/src/services/verification/reports.py",
        "Server/src/services/verification/runner.py",
        "Server/src/services/verification/selected_checks.py",
        "Server/src/services/verification/service.py",
        "Server/src/transport/execution_receipts.py",
        "Server/src/transport/http_routes.py",
        "Server/src/transport/legacy/unity_connection.py",
        "Server/src/transport/unity_transport.py",
    }


@pytest.mark.asyncio
@pytest.mark.parametrize("pressure", [None, "expired", "full"])
@pytest.mark.parametrize("mode", ["http", "stdio"])
@pytest.mark.parametrize("operation", ["run_tests", "batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize(
    "value, target, cleared, retires",
    [
        (True, "hash", True, True),
        ("TrUe", "hash", True, True),
        (" true ", "hash", True, True),
        ("false", "hash", True, False),
        (" true ", "other", True, False),
        (" true ", "hash", False, False),
    ],
)
async def test_cleanup_retires_only_older_reads_of_its_owner(
    policy, monkeypatch, mode, operation, value, target, cleared, retires, pressure
):
    params, reply = cleanup_command(operation, value, cleared)
    send = AsyncMock(return_value=reply)
    monkeypatch.setattr(mod.config, "transport_mode", mode)
    monkeypatch.setattr(mod.PluginHub, "send_command_for_instance", send)
    async with delayed_first_read(monkeypatch, "Game@hash", pressure=pressure):
        await mod.unity_transport.send_with_unity_instance(send, target, operation, params)
    send.assert_awaited_once()
    assert policy.await_count == int(not retires)
    if retires:
        assert (mode, "", "hash", "job") not in mod._nudge_states
        # A clear fences only prior reads. The next poll can still spend its own budget.
        await mod.get_test_job(SimpleNamespace(), "job")
        await drain()
        policy.assert_awaited_once()
        assert not mod._pending_focus_reads


@pytest.mark.asyncio
async def test_passive_batch_preserves_member_order_and_ignores_malformed_status(policy):
    started, release = asyncio.Event(), asyncio.Event()

    async def hold(**kwargs):
        started.set()
        await release.wait()

    policy.side_effect = hold
    await poll(wait=False)
    await await_activation(started, "activation")
    try:
        for flags in [[False, True], [True, False, True]]:
            jobs = [dict(snapshot(), status=[]), dict(snapshot(), status={})] + [
                snapshot(editor_is_focused=flag) for flag in flags
            ]
            reply = {
                "success": True,
                "data": {
                    "results": [
                        {
                            "tool": "get_test_job",
                            "result": {"success": True, "data": job},
                            "callSucceeded": True,
                        }
                        for job in jobs
                    ]
                },
            }
            params = {
                "commands": [{"tool": "get_test_job", "params": {"job_id": "job"}} for _ in jobs]
            }
            if len(flags) == 2:
                rejected = {"status": "success", "result": reply, "isError": True}
                await mod.unity_transport.send_with_unity_instance(
                    AsyncMock(return_value=rejected), "hash", "batch_execute", params
                )
                assert not policy.await_args.kwargs["retired"].is_set()
            assert (
                await mod.unity_transport.send_with_unity_instance(
                    AsyncMock(return_value=reply), "hash", "batch_execute", params
                )
                == reply
            )
            assert policy.await_args.kwargs["retired"].is_set()
            assert policy.await_args.kwargs["revoke_restore"].is_set() == (len(flags) == 3)
    finally:
        release.set()
        await drain()


async def await_activation(event, phase):
    activation = mod._active_nudge_task
    assert activation is not None, f"No active nudge before {phase}"
    await await_signal(event, phase, producers=(activation,))
    return activation


async def drain():
    if mod._background_tasks:
        await asyncio.gather(*mod._background_tasks, return_exceptions=True)


@pytest.mark.asyncio
async def test_separate_polls_share_three_attempt_limit(policy):
    for _ in range(6):
        data = await poll(wait=False)
        await drain()
    assert policy.await_count == 3
    assert data["progress"]["focus_nudge_attempts"] == 3
    assert data["progress"]["stuck_suspected"] is True
    assert data["progress"]["focus_nudge_status"] == "attempt_limit_reached"


@pytest.mark.parametrize(
    "change", [{"editor_is_focused": True}, {"run_in_background": True}, {"completed": 1}]
)
@pytest.mark.asyncio
async def test_queued_nudge_retires_before_desktop_work_without_spending_budget(policy, change):
    await poll(wait=False)
    await poll(snapshot(**change), wait=False)
    await drain()
    policy.assert_not_awaited()
    resumed = await poll(snapshot(completed=1 if "completed" in change else 0))
    policy.assert_awaited_once()
    assert resumed["progress"]["focus_nudge_attempts"] == 1


@pytest.mark.parametrize(
    ("change", "status"),
    [
        ({"editor_is_focused": True}, "editor_focused"),
        ({"run_in_background": True}, "background_execution_enabled"),
    ],
)
@pytest.mark.asyncio
async def test_recovered_editor_is_not_reported_stuck_by_the_attempt_limit(policy, change, status):
    for _ in range(3):
        await poll()
    recovered = await poll(snapshot(**change))
    assert recovered["progress"]["focus_nudge_status"] == status
    assert not recovered["progress"].get("stuck_suspected")
    native = await poll(snapshot(stuck_suspected=True, **change))
    assert native["progress"]["stuck_suspected"]
    assert (await poll())["progress"]["focus_nudge_status"] == "attempt_limit_reached"
    assert policy.await_count == 3


@pytest.mark.asyncio
async def test_new_focus_during_desktop_lookup_skips_activation_and_restore(
    available_desktop, monkeypatch
):
    import threading

    focus = available_desktop
    loop = asyncio.get_running_loop()
    started, release = asyncio.Event(), threading.Event()
    calls = []

    def lookup():
        loop.call_soon_threadsafe(started.set)
        assert release.wait(watchdog_timeout())
        return focus._FrontmostAppInfo("Original")

    monkeypatch.setattr(focus, "_get_frontmost_app", lookup)
    monkeypatch.setattr(focus, "_focus_app", lambda *args: calls.append(args))
    pending = asyncio.create_task(poll())
    try:
        await await_signal(started, "desktop lookup", producers=(pending,))
        await poll(snapshot(editor_is_focused=True), wait=False)
    finally:
        release.set()
        await pending
    assert not calls


@pytest.mark.asyncio
async def test_failed_attempts_are_also_bounded(policy):
    policy.return_value = False
    for _ in range(5):
        await poll()
    assert policy.await_count == 3


@pytest.mark.asyncio
async def test_stale_alternating_pollers_cannot_renew_spent_budget(policy):
    for update in (200, 100, 200, 100, 200, 100):
        data = await poll(snapshot(update))
    assert policy.await_count == 3
    assert data["progress"]["focus_nudge_status"] == "attempt_limit_reached"
    data = await poll(snapshot(300))
    assert policy.await_count == 4
    assert data["progress"]["focus_nudge_attempts"] == 1


@pytest.mark.parametrize(
    "progress",
    [
        {"completed": 1},
        {"current_test_started_unix_ms": 200},
        {"last_finished_unix_ms": 200},
    ],
)
@pytest.mark.asyncio
async def test_actual_test_progress_renews_only_its_job_budget(policy, progress):
    for _ in range(3):
        await poll(job="a")
        await poll(job="b")
    data = snapshot()
    data["progress"].update(progress)
    await poll(data, job="a")
    capped = await poll(job="b")
    assert policy.await_count == 7
    assert capped["progress"]["focus_nudge_status"] == "attempt_limit_reached"


@pytest.mark.asyncio
async def test_instance_and_user_budgets_are_isolated(policy):
    for _ in range(3):
        await poll(instance="Game@one", user="a")
    await poll(instance="Game@two", user="a")
    await poll(instance="Game@one", user="b")
    await poll(instance="one", user="a")  # Same canonical hash, same budget.
    assert policy.await_count == 5
    assert len(mod._nudge_states) == 3


@pytest.mark.asyncio
async def test_background_execution_skips_even_long_test_without_progress(policy):
    data = await poll(snapshot(run_in_background=True))
    policy.assert_not_awaited()
    assert data["progress"]["focus_nudge_status"] == "background_execution_enabled"
    assert data["progress"]["focus_nudge_attempts"] == 0


@pytest.mark.asyncio
async def test_default_polls_leave_desktop_untouched_even_when_test_looks_stalled(
    policy, monkeypatch
):
    monkeypatch.delenv("UNITY_MCP_ENABLE_FOCUS_NUDGE", raising=False)
    resolve_project = AsyncMock(return_value=r"C:\Project")
    monkeypatch.setattr(mod, "_get_unity_project_path", resolve_project)

    for _ in range(6):
        data = await poll()

    policy.assert_not_awaited()
    resolve_project.assert_not_awaited()
    assert data["progress"]["focus_nudge_attempts"] == 0
    assert data["progress"]["focus_nudge_status"] == "disabled"
    assert not data["progress"].get("stuck_suspected", False)


@pytest.mark.asyncio
async def test_opted_in_old_editor_without_background_field_retains_bounded_nudges(policy):
    await poll(snapshot())
    policy.assert_awaited_once()
    assert policy.call_args.kwargs["force"] is True
    assert policy.call_args.kwargs["focus_duration_s"] == mod.focus_nudge._DEFAULT_FOCUS_DURATION_S


@pytest.mark.asyncio
async def test_opt_out_does_not_spend_job_attempts(policy, monkeypatch):
    monkeypatch.setenv("UNITY_MCP_DISABLE_FOCUS_NUDGE", "1")
    data = await poll()
    policy.assert_not_awaited()
    assert data["progress"]["focus_nudge_attempts"] == 0


@pytest.mark.asyncio
async def test_missing_identity_or_path_never_activates(policy):
    await poll(instance=None)
    assert not mod._nudge_states
    mod._get_unity_project_path.return_value = None
    data = await poll()
    policy.assert_not_awaited()
    assert data["progress"]["focus_nudge_attempts"] == 0
    assert data["progress"]["focus_nudge_status"] == "project_path_unavailable"


@pytest.mark.asyncio
async def test_one_active_task_does_not_spend_other_pollers_budgets(policy):
    started, release = asyncio.Event(), asyncio.Event()

    async def wait_for_release(**kwargs):
        started.set()
        await release.wait()
        return True

    policy.side_effect = wait_for_release
    await poll(wait=False)
    await await_activation(started, "activation")
    try:
        same = await poll(wait=False)
        other = await poll(instance="Other@other", wait=False)
        assert same["progress"]["focus_nudge_attempts"] == 1
        assert other["progress"]["focus_nudge_attempts"] == 0
        assert policy.await_count == 1
    finally:
        release.set()
        await drain()
    await poll(instance="Other@other")
    assert policy.await_count == 2


@pytest.mark.parametrize("terminal", [True, False])
@pytest.mark.asyncio
async def test_desktop_worker_retires_before_child_receives_cancellation(policy, terminal):
    started = asyncio.Event()

    async def wait_for_cancel(**kwargs):
        started.set()
        await asyncio.Event().wait()

    policy.side_effect = wait_for_cancel
    waiter = asyncio.create_task(poll())
    await await_signal(started, "desktop worker", producers=(waiter,))
    retired = policy.await_args.kwargs["retired"]
    assert not retired.is_set()
    if terminal:
        await poll({"status": "succeeded"})
        assert retired.is_set()
        await waiter
    else:
        waiter.cancel()
        with pytest.raises(asyncio.CancelledError):
            await waiter
        assert retired.is_set()
    await drain()


@pytest.mark.asyncio
async def test_terminal_status_cancels_active_nudge_and_removes_state(policy):
    started, release = asyncio.Event(), asyncio.Event()

    async def wait_forever(**kwargs):
        started.set()
        await release.wait()

    policy.side_effect = wait_forever
    await poll(wait=False)
    task = await await_activation(started, "activation")
    await poll({"status": "succeeded"})
    await drain()
    assert task.cancelled()
    assert not mod._nudge_states


@pytest.mark.asyncio
async def test_terminal_poll_does_not_cancel_another_waiting_poll(policy):
    started, release = asyncio.Event(), asyncio.Event()

    async def wait_forever(**kwargs):
        started.set()
        await release.wait()

    policy.side_effect = wait_forever
    waiting_poll = asyncio.create_task(poll(wait=True))
    await await_signal(started, "activation", producers=(waiting_poll,))
    await poll({"status": "succeeded"})
    await waiting_poll
    assert not waiting_poll.cancelled()
    assert not mod._nudge_states


@pytest.mark.asyncio
async def test_caller_cancellation_still_cancels_nudge(policy):
    started, release = asyncio.Event(), asyncio.Event()

    async def wait_forever(**kwargs):
        started.set()
        await release.wait()

    policy.side_effect = wait_forever
    waiting_poll = asyncio.create_task(poll(wait=True))
    await await_signal(started, "activation", producers=(waiting_poll,))
    child = mod._active_nudge_task
    waiting_poll.cancel()
    with pytest.raises(asyncio.CancelledError):
        await waiting_poll
    assert child.cancelled()


@pytest.mark.asyncio
async def test_stale_running_reply_after_terminal_does_not_recreate_budget(policy):
    await poll({"status": "succeeded"})
    stale = await poll()
    policy.assert_not_awaited()
    assert not mod._nudge_states
    assert stale["progress"]["focus_nudge_status"] == "terminal_already_observed"


@pytest.mark.parametrize(
    ("reason", "cause"),
    [
        ("compiling", None),
        ("asset_import", None),
        ("editor_unfocused", "editor_compiling"),
        ("editor_unfocused", "editor_importing_assets"),
    ],
)
@pytest.mark.asyncio
async def test_busy_editor_retires_older_polls_until_a_fresh_idle_observation(
    policy, reason, cause
):
    data = snapshot(blocked_reason=reason)
    if cause:
        data["diagnostics"] = {"possible_causes": [cause]}
    await poll(data, observation_order=2)
    assert data["progress"]["focus_nudge_status"] == "editor_busy"
    await poll(snapshot(), observation_order=1)
    policy.assert_not_awaited()
    await poll(snapshot(), observation_order=3)
    policy.assert_awaited_once()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "stale", [{"editor_is_focused": True}, {"blocked_reason": "compiling"}, {}]
)
async def test_late_observation_cannot_authorize_another_project_lookup(policy, stale):
    mod._get_unity_project_path.side_effect = [None, "live"]
    await poll(observation_order=2)
    await poll(snapshot(**stale), observation_order=1)
    policy.assert_not_awaited()
    await poll(observation_order=3)
    policy.assert_awaited_once()


@pytest.mark.asyncio
async def test_newer_failed_lookup_retires_a_pending_activation(policy):
    started, release = asyncio.Event(), asyncio.Event()

    async def lookup(*args):
        if started.is_set():
            return None
        started.set()
        await release.wait()
        return "stale"

    mod._get_unity_project_path.side_effect = lookup
    first = asyncio.create_task(poll())
    try:
        await await_signal(started, "first lookup", producers=(first,))
        await poll()
    finally:
        release.set()
        await first
    policy.assert_not_awaited()


@pytest.mark.parametrize("fresh_flags", [{"run_in_background": True}, {"editor_is_focused": True}])
@pytest.mark.asyncio
async def test_stale_unfocused_reply_cannot_override_safe_fresh_observation(policy, fresh_flags):
    await poll(snapshot(200, **fresh_flags), observation_order=2)
    await poll(snapshot(100), observation_order=0)
    await poll(snapshot(200), observation_order=1)
    policy.assert_not_awaited()


@pytest.mark.parametrize("safe_flags", [{"editor_is_focused": True}, {"run_in_background": True}])
@pytest.mark.asyncio
async def test_new_sequential_unfocused_observation_can_nudge_without_test_progress(
    policy, safe_flags
):
    await poll(snapshot(200, **safe_flags))
    policy.assert_not_awaited()
    data = await poll(snapshot(200))
    policy.assert_awaited_once()
    assert data["progress"]["focus_nudge_attempts"] == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("pressure", [None, "full", "expired"])
async def test_actual_fetch_order_preserves_newer_flags_when_older_request_replies_late(
    policy, monkeypatch, pressure
):
    started, release = asyncio.Event(), asyncio.Event()
    fetch_count = 0

    async def send(*args, **kwargs):
        nonlocal fetch_count
        index = fetch_count
        fetch_count += 1
        if index == 0:
            started.set()
            await release.wait()
        return {"success": True, "data": snapshot(200, editor_is_focused=index == 1)}

    monkeypatch.setattr(mod, "get_unity_instance_from_context", AsyncMock(return_value="Game@hash"))
    monkeypatch.setattr(mod.unity_transport, "send_with_unity_instance", send)
    context = SimpleNamespace()
    older_request = asyncio.create_task(mod.get_test_job(context, "job"))
    try:
        await await_signal(started, "first fetch", producers=(older_request,))
        if pressure == "full":
            monkeypatch.setattr(mod, "_MAX_NUDGE_STATES", 1)
            await poll(snapshot(editor_is_focused=True), job="other")
        await mod.get_test_job(context, "job")
        if pressure == "full":
            await poll({"status": "succeeded"}, job="other")
        if pressure == "expired":
            next(iter(mod._nudge_states.values())).last_seen -= mod._NUDGE_STATE_TTL_S + 1
    finally:
        release.set()
        await older_request
    await drain()
    policy.assert_not_awaited()
    # A later sequential unfocused observation is valid even with the same
    # test-progress timestamp, and must not inherit the earlier focused flag.
    await mod.get_test_job(context, "job")
    await drain()
    policy.assert_awaited_once()


@pytest.mark.asyncio
async def test_inspection_retires_resolving_and_stale_polls(policy):
    started, release = asyncio.Event(), asyncio.Event()

    async def resolve(*args):
        started.set()
        await release.wait()
        return r"C:\Project"

    mod._get_unity_project_path.side_effect = resolve
    pending = asyncio.create_task(poll(observation_order=0))
    try:
        await await_signal(started, "resolving", producers=(pending,))
        recovery = snapshot(editor_is_focused=True)
        recovery.update(
            native_control={"released": False},
            recovery={
                "source": "tests",
                "mode": "restart_required",
                "job_id": "job",
                "phase": "native_cleanup",
                "reason": "test_ownership_evidence_lost",
                "message": "Native recovery evidence.",
            },
        )
        assert mod.native_test_settlement(recovery).requires_inspection
        await poll(recovery, observation_order=2)
    finally:
        release.set()
        await pending
    await poll(observation_order=1)
    policy.assert_not_awaited()
    await poll(observation_order=3)
    policy.assert_awaited_once()


@pytest.mark.asyncio
async def test_focus_roundtrip_does_not_revive_an_old_project_lookup(policy):
    started, release = asyncio.Event(), asyncio.Event()
    paths = iter(["old", None, "new"])

    async def resolve(*args):
        path = next(paths)
        if path == "old":
            started.set()
            await release.wait()
        return path

    mod._get_unity_project_path.side_effect = resolve
    pending = asyncio.create_task(poll())
    try:
        await await_signal(started, "old project", producers=(pending,))
        await poll(snapshot(editor_is_focused=True))
        await poll()
    finally:
        release.set()
        await pending
    policy.assert_not_awaited()
    await poll()
    policy.assert_awaited_once()
    assert policy.call_args.kwargs["unity_project_path"] == "new"


@pytest.mark.asyncio
async def test_staggered_concurrent_resolvers_cannot_bypass_budget_or_cooldown(policy, monkeypatch):
    monkeypatch.setattr(mod.focus_nudge, "_BASE_NUDGE_INTERVAL_S", 60)
    monkeypatch.setattr(mod.focus_nudge, "_MAX_NUDGE_INTERVAL_S", 60)
    ready = [asyncio.Event() for _ in range(5)]
    release = [asyncio.Event() for _ in range(5)]
    arrivals = 0

    async def delayed_resolve(*args):
        nonlocal arrivals
        index = arrivals
        arrivals += 1
        ready[index].set()
        await release[index].wait()
        return r"C:\Project"

    mod._get_unity_project_path.side_effect = delayed_resolve
    calls = [asyncio.create_task(poll()) for _ in range(5)]
    try:
        await asyncio.wait_for(
            asyncio.gather(*(event.wait() for event in ready)), watchdog_timeout()
        )
        for index, call in enumerate(calls):
            release[index].set()
            await call
    finally:
        for event in release:
            event.set()
        await asyncio.gather(*calls, return_exceptions=True)
    assert policy.await_count == 1
    assert next(iter(mod._nudge_states.values())).attempts == 1


@pytest.mark.asyncio
async def test_terminal_tombstones_are_bounded_and_expire(policy, monkeypatch):
    monkeypatch.setattr(mod, "_MAX_NUDGE_STATES", 2)
    for job in ("a", "b", "c"):
        await poll({"status": "succeeded"}, job=job)
    assert len(mod._terminal_nudge_jobs) == 2
    old_key = next(iter(mod._terminal_nudge_jobs))
    mod._terminal_nudge_jobs[old_key] -= mod._NUDGE_STATE_TTL_S + 1
    await poll(snapshot(run_in_background=True), job="other")
    assert old_key not in mod._terminal_nudge_jobs


@pytest.mark.asyncio
async def test_state_capacity_does_not_evict_and_renew_capped_jobs(policy, monkeypatch):
    monkeypatch.setattr(mod, "_MAX_NUDGE_STATES", 2)
    for _ in range(3):
        await poll(job="a")
    await poll(snapshot(run_in_background=True), job="b")
    rejected = await poll(job="c")
    assert rejected["progress"]["focus_nudge_status"] == "tracking_limit"
    assert len(mod._nudge_states) == 2
    await poll(job="a")
    assert policy.await_count == 3
    await poll({"status": "succeeded"}, job="b")
    await poll(job="c")
    assert policy.await_count == 4


@pytest.mark.asyncio
async def test_inactive_states_expire_without_unbounded_growth(policy):
    await poll(snapshot(run_in_background=True), job="old")
    old_key = next(iter(mod._nudge_states))
    mod._nudge_states[old_key].last_seen -= mod._NUDGE_STATE_TTL_S + 1
    await poll(snapshot(run_in_background=True), job="new")
    assert old_key not in mod._nudge_states
    assert len(mod._nudge_states) == 1


@pytest.mark.asyncio
async def test_per_job_cooldown_is_not_reset_by_external_poll_boundaries(policy, monkeypatch):
    monkeypatch.setattr(mod.focus_nudge, "_BASE_NUDGE_INTERVAL_S", 60)
    monkeypatch.setattr(mod.focus_nudge, "_MAX_NUDGE_INTERVAL_S", 60)
    await poll()
    await poll()
    assert policy.await_count == 1
    await poll(job="other")
    assert policy.await_count == 2


@pytest.mark.asyncio
async def test_resolution_race_with_terminal_status_does_not_schedule(policy):
    entered, release = asyncio.Event(), asyncio.Event()

    async def resolve(*args):
        entered.set()
        await release.wait()
        return r"C:\Project"

    mod._get_unity_project_path.side_effect = resolve
    task = asyncio.create_task(poll())
    await await_signal(entered, "resolving", producers=(task,))
    await poll({"status": "succeeded"})
    release.set()
    await task
    policy.assert_not_awaited()


@pytest.mark.asyncio
async def test_external_and_wait_timeout_paths_share_policy_and_response_fields(
    policy, monkeypatch
):
    context = SimpleNamespace()
    monkeypatch.setattr(mod, "get_unity_instance_from_context", AsyncMock(return_value="Game@hash"))
    send = AsyncMock(side_effect=lambda *args, **kwargs: {"success": True, "data": snapshot()})
    monkeypatch.setattr(mod.unity_transport, "send_with_unity_instance", send)
    for _ in range(3):
        await mod.get_test_job(context, "job")
        await drain()
    capped = await mod.get_test_job(context, "job")
    assert capped.data.progress.stuck_suspected is True
    assert capped.data.progress.focus_nudge_attempts == 3
    send.side_effect = [
        {"success": True, "data": snapshot()},
        {"success": True, "data": {"job_id": "job", "status": "succeeded"}},
    ]
    loop = asyncio.get_running_loop()
    real_time, real_sleep = loop.time, asyncio.sleep
    elapsed = 0.0

    async def advance_poll_time(delay):
        nonlocal elapsed
        elapsed += delay
        await real_sleep(0)

    # Polling must advance the same clock used by shared snapshot freshness.
    monkeypatch.setattr(loop, "time", lambda: real_time() + elapsed)
    poll_sleep = AsyncMock(side_effect=advance_poll_time)
    monkeypatch.setattr(mod.asyncio, "sleep", poll_sleep)
    previous_observations = send.await_count
    completed = await mod.get_test_job(context, "job", wait_timeout=30)
    assert completed.data.status == "succeeded"
    assert send.await_count - previous_observations == 2
    poll_sleep.assert_awaited_once_with(2.0)
    assert policy.await_count == 3
    assert not mod._nudge_states


@pytest.mark.parametrize(
    "path,expected",
    [
        (r"C:\Worktrees\Game\Assets", r"C:\Worktrees\Game"),
        ("/worktrees/Game/Assets/", "/worktrees/Game"),
        (r"C:\Game\MyAssets", r"C:\Game\MyAssets"),
        ("Game/Assets", None),
        (r"\Projects\Game\Assets", None),
    ],
)
@pytest.mark.asyncio
async def test_stdio_path_uses_exact_registry_entry_and_strips_only_assets(
    monkeypatch, path, expected
):
    from transport.legacy.stdio_port_registry import stdio_port_registry

    monkeypatch.setattr(mod.config, "transport_mode", "stdio")
    monkeypatch.setattr(
        stdio_port_registry,
        "get_instances",
        lambda: [
            SimpleNamespace(id="Game@wrong", hash="wrong", path=r"C:\Wrong\Assets"),
            SimpleNamespace(id="Game@right", hash="right", path=path),
        ],
    )
    assert await mod._get_unity_project_path("Game@right") == expected
    assert await mod._get_unity_project_path("right") == expected
    assert await mod._get_unity_project_path("Game") is None
    assert await mod._get_unity_project_path("rig") is None
    assert await mod._get_unity_project_path(None) is None


@pytest.mark.asyncio
async def test_http_path_uses_user_scope_and_never_name_fallback(monkeypatch):
    monkeypatch.setattr(mod.config, "transport_mode", "http")
    monkeypatch.setattr(mod.config, "http_remote_hosted", False)
    registry = SimpleNamespace(
        get_session_id_by_hash=AsyncMock(return_value="session"),
        get_session=AsyncMock(return_value=SimpleNamespace(project_path=None, project_name="Game")),
    )
    monkeypatch.setattr(mod.PluginHub, "_registry", registry)
    assert await mod._get_unity_project_path("Game@hash", "user") is None
    registry.get_session_id_by_hash.assert_awaited_once_with("hash", user_id="user")
    registry.get_session.return_value.project_path = "/work/Game"
    assert await mod._get_unity_project_path("Game@hash", "user") == "/work/Game"
    assert await mod._get_unity_project_path("Game@hash") == "/work/Game"


@pytest.mark.asyncio
@pytest.mark.parametrize("user", [None, "user"])
async def test_remote_path_does_not_read_host_registry(monkeypatch, user):
    monkeypatch.setattr(mod.config, "transport_mode", "http")
    monkeypatch.setattr(mod.config, "http_remote_hosted", True)
    registry = SimpleNamespace(get_session_id_by_hash=AsyncMock(), get_session=AsyncMock())
    monkeypatch.setattr(mod.PluginHub, "_registry", registry)

    assert await mod._get_unity_project_path("Game@hash", user) is None

    registry.get_session_id_by_hash.assert_not_awaited()
    registry.get_session.assert_not_awaited()


@pytest.mark.asyncio
async def test_remote_poll_does_not_resolve_or_nudge_local_desktop(policy, monkeypatch):
    monkeypatch.setattr(mod.config, "http_remote_hosted", True)

    await poll(user="user")

    # The policy fixture replaces this function with an AsyncMock.
    mod._get_unity_project_path.assert_not_awaited()  # pylint: disable=no-member
    policy.assert_not_awaited()
    assert not mod._nudge_states

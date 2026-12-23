"""Explicit performance limits and bounded console evidence preserve observed outcomes."""

from unittest.mock import AsyncMock

import pytest

from services.profiler_thresholds import ProfilerThreshold, evaluate_thresholds
from services.verification.reports import console_delta


@pytest.mark.parametrize(
    "complete,number,state",
    [
        (True, 5, "passed"),
        (True, 15, "issues_found"),
        (False, 5, "incomplete"),
        (False, 15, "issues_found"),
    ],
)
def test_profiler_limits_preserve_sampling_completeness(complete, number, state):
    response = {
        "success": True,
        "data": {
            "window_id": "window",
            "state": "completed",
            "complete": complete,
            "active_recorders": 0,
            "recorder_cleanup": "disposed",
            "markers": [
                {"name": "Frame", "status": "available", "unit": "TimeNanoseconds", "p95": number}
            ],
        },
    }
    limits = [
        ProfilerThreshold(marker="Frame", statistic="p95", unit="TimeNanoseconds", maximum=10)
    ]
    result = evaluate_thresholds(response, "window", limits)
    assert result["success"] is True
    assert result["data"]["verification"]["status"] == state
    assert result["data"]["verification"]["complete"] is complete
    assert "verification" not in response["data"]


@pytest.mark.parametrize("unit", [None, "Bytes"])
def test_profiler_unknown_metric_or_units_never_pass(unit):
    response = {
        "success": True,
        "data": {
            "window_id": "window",
            "complete": True,
            "markers": [{"name": "Frame", "status": "available", "unit": unit, "max": 0}],
        },
    }
    result = evaluate_thresholds(
        response,
        "window",
        [ProfilerThreshold(marker="Frame", statistic="max", unit="TimeNanoseconds", maximum=10)],
    )
    assert result["data"]["verification"]["status"] == "incomplete"
    assert result["data"]["verification"]["further_fixes_required"] is None


@pytest.mark.asyncio
async def test_profiler_thresholds_validate_before_dispatch_and_are_server_only(monkeypatch):
    import services.tools.manage_profiler as module

    send = AsyncMock(return_value={"success": True, "data": {"window_id": "window"}})
    monkeypatch.setattr(module, "send_with_unity_instance", send)
    monkeypatch.setattr(
        module, "get_unity_instance_from_context", AsyncMock(return_value="original")
    )
    limits = [{"marker": "Frame", "statistic": "max", "unit": "TimeNanoseconds", "maximum": 10}]
    refused = await module.manage_profiler(None, "window_start", thresholds=limits)
    assert refused["success"] is False
    send.assert_not_awaited()
    result = await module.manage_profiler(
        None, "window_result", window_id="window", thresholds=limits
    )
    assert result["data"]["verification"]["status"] == "incomplete"
    assert "thresholds" not in send.call_args.args[3]


def test_console_delta_keeps_loss_unknown_and_bounds_actual_findings():
    before = {"generation": "g", "filter_identity": "f"}
    after = {
        **before,
        "loss_unknown": True,
        "has_more": False,
        "coverage": {"observed_interval_rows": 40},
        "items": [{"entry": {"type": "Error", "message": "x" * 2000, "file": "A.cs", "line": 7}}]
        * 40,
    }
    result = console_delta(before, after)
    assert result["state"] == "failed"
    assert result["coverage"] == "unknown"
    assert len(result["findings"]) == 20
    assert len(result["findings"][0]["message"]) == 1024
    assert result["findings_truncated"] is True
    after["items"] = []
    assert console_delta(before, after)["state"] == "incomplete"
    after["loss_unknown"] = False
    assert console_delta(before, after)["state"] == "passed"
    after["filter_identity"] = "changed"
    assert console_delta(before, after)["state"] == "incomplete"


def test_scenario_summary_retains_primary_failure_and_bounded_step_counts():
    from services.workflow_summaries import scenario_summary

    data = {
        "job_id": "a" * 32,
        "status": "failed",
        "phase": "finished",
        "runner_resources_released": True,
        "failure": {"code": "late_failure", "message": "x" * 2000},
        "steps": [{"status": "passed"}] * 300,
        "cleanup_failures": [{"code": "cleanup_failure"}] * 20,
    }
    summary = scenario_summary(data)
    assert summary["status"] == "failed"
    assert summary["settled"] is True
    assert summary["step_counts_exact"] is False
    assert summary["inspected_steps"] == 256
    assert summary["step_counts"]["passed"] == 256
    assert summary["step_counts"]["unknown"] == 0
    assert summary["failure"]["code"] == "late_failure"
    assert len(summary["failure"]["message"]) == 1024
    assert len(summary["cleanup_failures"]) == 10
    assert summary["cleanup_failures_truncated"] is True
    data["runner_resources_released"] = False
    assert scenario_summary(data)["settled"] is False


@pytest.mark.asyncio
async def test_scenario_wrappers_attach_observed_summary_without_replay(monkeypatch):
    import services.tools.manage_play_scenario as play
    import services.tools.manage_scenario_recording as recording

    run = {
        "success": True,
        "data": {
            "job_id": "a" * 32,
            "status": "cancelled",
            "phase": "finished",
            "steps": [],
            "runner_resources_released": True,
        },
    }
    send = AsyncMock(return_value=run)
    monkeypatch.setattr(play, "get_unity_instance_from_context", AsyncMock(return_value="original"))
    monkeypatch.setattr(play, "send_with_unity_instance", send)
    result = await play.manage_play_scenario(None, "status", job_id="a" * 32)
    assert result["data"]["summary"]["status"] == "cancelled"
    assert result["success"] is True
    send.assert_awaited_once()
    draft = {
        "success": True,
        "data": {
            "recording_id": "b" * 32,
            "status": "stopped",
            "saved": True,
            "requires_review": True,
            "scenario": {"name": "recorded", "draft": True, "steps": [{}] * 5},
            "diagnostics": ["warning"] * 20,
            "limitations": ["observed only"],
        },
    }
    send = AsyncMock(return_value=draft)
    monkeypatch.setattr(
        recording, "get_unity_instance_from_context", AsyncMock(return_value="original")
    )
    monkeypatch.setattr(recording, "send_with_unity_instance", send)
    result = await recording.manage_scenario_recording(None, "stop", recording_id="b" * 32)
    assert result["data"]["summary"]["scenario_name"] == "recorded"
    assert result["data"]["summary"]["requires_review"] is True
    assert result["data"]["summary"]["step_count"] == 5
    assert result["data"]["summary"]["diagnostics_truncated"] is True
    assert "summary" not in draft["data"]
    send.assert_awaited_once()


# The step states PlayScenarioEngine writes; the inventory test below keeps this list current.
ENGINE_STEP_STATES = ("pending", "running", "passed", "failed", "timed_out", "cancelled", "skipped")
# The states PlayScenarioRecordingDraft writes after it stops observing input.
ENDED_RECORDING_STATES = ("stopped", "limit_reached", "interrupted", "cancelled")


def test_scenario_summary_counts_every_step_state_the_engine_writes():
    from services.workflow_summaries import scenario_summary

    steps = [
        {"step_index": index, "name": f"step-{index}", "status": state, "detail": state + " detail"}
        for index, state in enumerate(
            ("passed", "passed", "passed", *ENGINE_STEP_STATES[3:], "running", "pending")
        )
    ]
    summary = scenario_summary(
        {
            "job_id": "a" * 32,
            "status": "timed_out",
            "phase": "finished",
            "runner_resources_released": True,
            "steps": steps,
        }
    )
    assert summary["step_counts"] == {
        "passed": 3,
        "failed": 1,
        "timed_out": 1,
        "cancelled": 1,
        "skipped": 1,
        "running": 1,
        "pending": 1,
        "unknown": 0,
    }
    assert summary["step_counts_exact"] is True
    assert summary["failed_steps_truncated"] is False
    assert [(row["status"], row["step_index"]) for row in summary["failed_steps"]] == [
        ("failed", 3),
        ("timed_out", 4),
    ]


def test_scenario_summary_keeps_the_unknown_fallback_and_the_failure_sample_bound():
    from services.workflow_summaries import scenario_summary

    summary = scenario_summary({"steps": [{"status": "future_state"}, {"status": "passed"}, 7]})
    assert summary["step_counts"]["unknown"] == 2
    assert summary["step_counts"]["passed"] == 1
    assert summary["step_counts_exact"] is False
    assert summary["failed_steps_truncated"] is True
    many = scenario_summary(
        {
            "steps": [{"status": "failed"}] * 6
            + [{"status": "timed_out"}] * 6
            + [{"status": "passed"}]
        }
    )
    assert many["step_counts_exact"] is True
    assert len(many["failed_steps"]) == 10
    assert many["failed_steps_truncated"] is True


@pytest.mark.asyncio
@pytest.mark.parametrize("source", ["status", "wait"])
async def test_finished_run_with_passed_steps_reports_exact_counts(monkeypatch, source):
    import services.tools.manage_play_scenario as play
    from services.tools.wait_for_operation import terminal_summary

    data = {
        "job_id": "a" * 32,
        "status": "succeeded",
        "phase": "finished",
        "runner_resources_released": True,
        "steps": [{"step_index": index, "status": "passed"} for index in range(3)],
    }
    if source == "wait":
        summary = terminal_summary(data, "scenario")
    else:
        monkeypatch.setattr(
            play, "get_unity_instance_from_context", AsyncMock(return_value="original")
        )
        monkeypatch.setattr(
            play,
            "send_with_unity_instance",
            AsyncMock(return_value={"success": True, "data": data}),
        )
        result = await play.manage_play_scenario(None, "status", job_id="a" * 32)
        summary = result["data"]["summary"]
    assert summary["step_counts"]["passed"] == 3
    assert summary["step_counts"]["unknown"] == 0
    assert summary["step_counts_exact"] is True
    assert summary["failed_steps"] == []
    assert summary["failed_steps_truncated"] is False
    assert summary["settled"] is True


@pytest.mark.asyncio
@pytest.mark.parametrize("state", [*ENDED_RECORDING_STATES, "recording"])
async def test_recording_status_summarizes_every_ended_draft_state(monkeypatch, state):
    import services.tools.manage_scenario_recording as recording

    draft = {
        "success": True,
        "data": {
            "recording_id": "b" * 32,
            "status": state,
            "reason": "max_events" if state == "limit_reached" else "requested",
            "saved": False,
            "requires_review": True,
            "event_count": 31,
            "max_events": 31,
        },
    }
    monkeypatch.setattr(
        recording, "get_unity_instance_from_context", AsyncMock(return_value="original")
    )
    monkeypatch.setattr(recording, "send_with_unity_instance", AsyncMock(return_value=draft))
    result = await recording.manage_scenario_recording(None, "status", recording_id="b" * 32)
    if state == "recording":
        # An active draft still changes; only ended drafts get the bounded summary.
        assert "summary" not in result["data"]
    else:
        assert result["data"]["summary"]["status"] == state
        assert result["data"]["summary"]["event_count"] == 31
        assert result["data"]["summary"]["scope"] == "observed_recording_draft"


def test_summary_state_lists_match_the_states_the_editor_source_writes():
    """Fails when the C# engine or recorder gains a state these summaries do not know."""
    from pathlib import Path
    import re

    package = Path(__file__).resolve().parents[2] / "MCPForUnity"
    engine = (package / "Runtime/PlayScenarios/PlayScenarioEngine.cs").read_text(
        encoding="utf-8-sig"
    )
    results = (package / "Runtime/PlayScenarios/PlayScenarioRun.cs").read_text(encoding="utf-8-sig")
    step_type = results.split("public sealed class PlayScenarioStepResult", 1)[1]
    written = set(re.findall(r'public string Status = "(\w+)";', step_type))
    for statement in re.findall(r"\bresult\.Status = ([^;]+);", engine):
        written.update(re.findall(r'"(\w+)"', statement))
    # A running step takes the pending run outcome when the run ends early.
    written.update(re.findall(r'RequestOutcome\(\s*"(\w+)"', engine))
    written.update(re.findall(r'State\.PendingStatus = "(\w+)"', engine))
    assert written == set(ENGINE_STEP_STATES)

    services = package / "Editor/Services/PlayScenarios"
    recorder = "".join(
        (services / name).read_text(encoding="utf-8-sig")
        for name in ("PlayScenarioRecordingDraft.cs", "PlayScenarioRecordingService.cs")
    )
    states = set(re.findall(r'\bFinish\("(\w+)"', recorder))
    states.update(re.findall(r'\bStatus (?:\{ get; private set; \} )?= "(\w+)";', recorder))
    assert states == {*ENDED_RECORDING_STATES, "recording"}

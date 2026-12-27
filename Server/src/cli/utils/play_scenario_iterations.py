"""Parse native repetition ledgers and conservatively infer legacy iteration accounting."""

from typing import Annotated, Final

from models.play_scenario_limits import MAX_REPEATS
from pydantic import BaseModel, ConfigDict, Field, JsonValue, ValidationError
from unity_mcp_evidence.play_scenario_iterations import (
    IterationResult,
    IterationResultsError,
    validate_iteration_results,
)
from unity_mcp_evidence.play_scenario_report_json import structured_failure_conflict

__all__ = [
    "ATTEMPTED_KEYS",
    "STATE_KEYS",
    "IterationResult",
    "IterationResultsError",
    "add_iteration_counts",
    "iteration_counts",
    "validate_iteration_results",
    "validate_single_run_steps",
    "zero_iteration_counts",
]

Timestamp = Annotated[int, Field(strict=True, ge=0, le=2**63 - 1)]
STATE_KEYS: Final = (
    "pending",
    "running",
    "passed",
    "failed",
    "timed_out",
    "cancelled",
    "skipped",
    "unknown",
)
ATTEMPTED_KEYS: Final = ("running", "passed", "failed", "timed_out", "cancelled")


def validate_single_run_steps(raw, admitted):
    """Match the single iteration requested by a replay or pair to CreatePendingSteps."""
    from models.play_scenarios import PlayScenario, normalize_native_definition

    definition = PlayScenario.model_validate(normalize_native_definition(raw.get("scenario")))
    if (
        admitted != definition
        or type(raw.get("repeat_count")) is not int
        or raw["repeat_count"] != 1
    ):
        raise ValueError("reproduction_native_definition_mismatch")
    if raw.get("status") == "succeeded" and structured_failure_conflict(
        raw.get("failure"), raw.get("cleanup_failures")
    ):
        raise ValueError("reproduction_native_steps_unavailable")
    stages = (
        ("setup", definition.setup_steps),
        ("main", definition.steps),
        ("cleanup", definition.cleanup_steps),
    )
    rows = raw.get("steps")
    if not isinstance(rows, list) or len(rows) != sum(len(group) for _, group in stages):
        raise ValueError("reproduction_native_steps_unavailable")
    pending = iter(rows)
    stopped = False
    for stage, group in stages:
        # Cleanup can still execute after a failed setup or main action.
        if stage == "cleanup":
            stopped = False
        for index, step in enumerate(group):
            row = next(pending)
            if (
                not isinstance(row, dict)
                or row.get("stage") != stage
                or type(row.get("iteration")) is not int
                or row["iteration"] != 1
                or type(row.get("step_index")) is not int
                or row["step_index"] != index
                or row.get("name") != step.name
                or row.get("action") != step.action
                or row.get("status") not in ("passed", "failed", "timed_out", "skipped")
                or (raw.get("status") == "succeeded" and row["status"] != "passed")
                or (stopped and row["status"] != "skipped")
            ):
                raise ValueError("reproduction_native_steps_unavailable")
            if row["status"] == "skipped" or (stage != "cleanup" and row["status"] != "passed"):
                stopped = True
    ledger = validate_iteration_results(raw, 1, terminal=True)
    if ledger:
        state = ledger[0].status
        if (
            state == "skipped"
            and any(row["status"] != "skipped" for row in rows)
            or state == "passed"
            and any(row["status"] != "passed" for row in rows)
            or any(row["status"] in {"failed", "timed_out"} for row in rows)
            and state != raw.get("status")
        ):
            raise ValueError("reproduction_native_iteration_mismatch")
    return rows


def zero_iteration_counts() -> dict[str, int]:
    """Create an independent JSON-compatible counter for aggregation."""
    return {"planned": 0, "executed": 0, **dict.fromkeys(STATE_KEYS, 0)}


def add_iteration_counts(total: dict[str, int], added: dict[str, int]) -> dict[str, int]:
    """Return the sum of complete counters without mutating either input."""
    return {key: total[key] + added[key] for key in zero_iteration_counts()}


class _LegacyStep(BaseModel):
    """Read optional historical step evidence; malformed rows provide no proof."""

    model_config = ConfigDict(frozen=True, extra="ignore")
    iteration: Annotated[int, Field(strict=True, ge=1, le=MAX_REPEATS)]
    status: str
    started_unix_ms: Timestamp | None = None
    finished_unix_ms: Timestamp | None = None


def _legacy_states(report: dict[str, JsonValue], repeat_count: int) -> list[str]:
    """Infer attempted slots without treating preallocated skipped steps as execution.

    A previously admitted legacy success retains its complete-success semantics.
    Other outcomes require real starts. Unresolved earlier attempts remain running
    (legacy evidence only) so executed still records every proven attempt.
    """
    if report.get("status") == "succeeded":
        return ["passed"] * repeat_count
    groups: dict[int, list[_LegacyStep]] = {}
    raw_steps = report.get("steps")
    if isinstance(raw_steps, list):
        for raw in raw_steps:
            try:
                step = _LegacyStep.model_validate(raw)
            except ValidationError:
                continue
            if step.iteration <= repeat_count:
                groups.setdefault(step.iteration, []).append(step)
    attempted = [
        iteration
        for iteration, steps in groups.items()
        if any(step.started_unix_ms is not None and step.status != "skipped" for step in steps)
    ]
    last_attempted = max(attempted, default=0)
    states = ["unknown"] * repeat_count
    failure = report.get("failure")
    failure_iteration = failure.get("iteration") if isinstance(failure, dict) else None
    for iteration, steps in groups.items():
        state = "unknown"
        if iteration in attempted:
            state = "running"
            started = [step for step in steps if step.started_unix_ms is not None]
            failures = {step.status for step in started} & {"failed", "timed_out", "cancelled"}
            if failures:
                state = next(key for key in ("failed", "timed_out", "cancelled") if key in failures)
            elif iteration < last_attempted and all(
                step.status == "passed" and step.started_unix_ms is not None for step in steps
            ):
                state = "passed"
            if (
                (state == "running" and iteration == last_attempted)
                or (type(failure_iteration) is int and failure_iteration == iteration)
            ) and report.get("status") in {"failed", "timed_out", "cancelled"}:
                state = str(report["status"])
        elif all(step.status == "skipped" and step.started_unix_ms is None for step in steps):
            state = "skipped"
        states[iteration - 1] = state
    return states


def iteration_counts(report: dict[str, JsonValue], repeat_count: int) -> dict[str, int]:
    """Count explicit native states, falling back to documented historical inference."""
    rows = validate_iteration_results(report, repeat_count)
    states = (
        [row.status for row in rows] if rows is not None else _legacy_states(report, repeat_count)
    )
    counts = zero_iteration_counts()
    for state in states:
        counts[state] += 1
    counts["planned"] = sum(counts[key] for key in STATE_KEYS)
    counts["executed"] = sum(counts[key] for key in ATTEMPTED_KEYS)
    return counts

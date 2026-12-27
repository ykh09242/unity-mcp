"""Dependency-free native iteration evidence shared by the launcher and offline readers."""

from dataclasses import dataclass
from typing import Final, Literal, get_args

MAX_REPEATS: Final = 100
IterationStatus = Literal[
    "pending", "running", "passed", "failed", "timed_out", "cancelled", "skipped"
]
TERMINAL_RUN_STATES: Final = frozenset({"succeeded", "failed", "timed_out", "cancelled"})


class IterationResultsError(ValueError):
    """A report claims an iteration ledger that cannot establish truthful accounting."""


@dataclass(frozen=True, slots=True)
class IterationResult:
    """One strictly parsed native repetition with state-specific timestamp evidence."""

    iteration: int
    status: IterationStatus
    started_unix_ms: int | None
    finished_unix_ms: int | None

    def __post_init__(self):
        start, finish = self.started_unix_ms, self.finished_unix_ms
        if (
            type(self.iteration) is not int
            or not 1 <= self.iteration <= MAX_REPEATS
            or self.status not in get_args(IterationStatus)
            or any(
                value is not None and (type(value) is not int or not 0 <= value < 2**63)
                for value in (start, finish)
            )
        ):
            raise IterationResultsError("Iteration ledger fields are invalid")
        match self.status:
            case "pending":
                valid = start is None and finish is None
            case "skipped":
                valid = start is None
            case "running":
                valid = start is not None and finish is None
            case "passed" | "failed" | "timed_out" | "cancelled":
                valid = start is not None and finish is not None and finish >= start
        if not valid:
            raise IterationResultsError("Iteration status and timestamps disagree")


def validate_iteration_results(
    report: dict, repeat_count: int, *, terminal: bool = False
) -> tuple[IterationResult, ...] | None:
    """Return a native ledger, or None only when both additive fields are absent.

    JSON dictionaries are the shared report boundary; parsed rows are immutable records.
    Explicit terminal admission also rejects active rows even if run status is missing.
    """
    if type(repeat_count) is not int or not 1 <= repeat_count <= MAX_REPEATS:
        raise IterationResultsError("Iteration repeat_count must be an integer between 1 and 100")
    fields = {"iteration_results_version", "iteration_results"} & report.keys()
    if not fields:
        return None
    if len(fields) != 2:
        raise IterationResultsError("Iteration ledger requires both version and results")
    version = report["iteration_results_version"]
    data = report["iteration_results"]
    status = report.get("status")
    if (
        type(version) is not int
        or version != 1
        or not isinstance(data, list)
        or not 1 <= len(data) <= MAX_REPEATS
        or (status is not None and not isinstance(status, str))
    ):
        raise IterationResultsError("Iteration ledger fields are invalid")
    try:
        rows = tuple(IterationResult(**row) for row in data)
    except TypeError as exc:
        raise IterationResultsError("Iteration ledger fields are invalid") from exc
    if tuple(row.iteration for row in rows) != tuple(range(1, repeat_count + 1)):
        raise IterationResultsError("Iteration ledger must contain each planned ID in order")
    is_terminal = terminal or status in TERMINAL_RUN_STATES
    if is_terminal and any(row.status in {"pending", "running"} for row in rows):
        raise IterationResultsError("Terminal iteration ledger contains unfinished rows")
    if status == "succeeded" and any(row.status != "passed" for row in rows):
        raise IterationResultsError("Successful report contains non-passed iterations")
    start, finish = report.get("started_unix_ms"), report.get("finished_unix_ms")
    previous_finish = None
    for row in rows:
        if row.started_unix_ms is not None:
            if type(start) is int and row.started_unix_ms < start:
                raise IterationResultsError("Iteration begins before the report")
            if previous_finish is not None and row.started_unix_ms < previous_finish:
                raise IterationResultsError("Iteration intervals overlap or run backwards")
        if row.finished_unix_ms is not None:
            if type(finish) is int and row.finished_unix_ms > finish:
                raise IterationResultsError("Iteration finishes after the report")
            if type(start) is int and row.finished_unix_ms < start:
                raise IterationResultsError("Iteration finishes before the report")
        if row.started_unix_ms is not None:
            previous_finish = row.finished_unix_ms
    return rows

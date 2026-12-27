"""Read one bounded local JSON evidence document with no server dependencies."""

import json
import math
import os
import stat
from pathlib import Path
from typing import Final, TypeAlias

from .play_scenario_iterations import IterationResultsError, validate_iteration_results

REPORT_LIMIT: Final = 16 * 1024 * 1024
JsonValue: TypeAlias = str | int | float | bool | list["JsonValue"] | dict[str, "JsonValue"] | None


class QueryComparisonError(ValueError):
    """The supplied evidence cannot establish a comparable pair of completed runs."""


def publication_errors(
    report_error: str | None,
    persistence_error: dict[str, JsonValue] | str | None,
    progress_error: str | None,
) -> tuple[str, ...]:
    """Preserve native diagnostics in export order without changing the source report."""
    if isinstance(persistence_error, dict):
        persistence_error = (
            json.dumps(persistence_error, sort_keys=True)[:4096] if persistence_error else None
        )
    return tuple(error for error in (report_error, persistence_error, progress_error) if error)


def native_publication_errors(report: dict[str, JsonValue]) -> tuple[str, ...]:
    """Apply the same publication contract when reading a retained native JSON object."""
    export = report.get("report_error")
    persistence = report.get("persistence_error")
    progress = report.get("progress_error")
    if (
        (export is not None and not isinstance(export, str))
        or (persistence is not None and not isinstance(persistence, (dict, str)))
        or (progress is not None and not isinstance(progress, str))
    ):
        return ("Invalid native publication diagnostic",)
    return publication_errors(export, persistence, progress)


def structured_failure_conflict(failure, cleanup_failures) -> str | None:
    """A positive outcome cannot carry a primary or secondary failure."""
    if failure is not None:
        return "Successful report contains a primary failure."
    if cleanup_failures is not None and cleanup_failures != []:
        return "Successful report contains cleanup failures."
    return None


def successful_step_conflict(
    steps, repeats, *, failure=None, cleanup_failures=None, limit=None
) -> str | None:
    """Legacy reports can omit steps and positions, but cannot contradict success."""
    if conflict := structured_failure_conflict(failure, cleanup_failures):
        return conflict
    if not isinstance(steps, list):
        return "Successful report contains invalid step evidence."
    if repeats is not None and (type(repeats) is not int or repeats < 1):
        return "Invalid planned repeat_count."
    bound = repeats if repeats is not None else limit
    iterations: set[int] = set()
    for step in steps:
        if not isinstance(step, dict) or step.get("status", "passed") != "passed":
            return "Successful report contains a non-passed step."
        if "iteration" in step:
            iteration = step["iteration"]
            if type(iteration) is not int or iteration < 1 or (bound and iteration > bound):
                return "Step iteration is outside the planned repetitions."
            iterations.add(iteration)
    if iterations and repeats is not None and len(iterations) != repeats:
        return "Step results do not cover every planned repetition."
    return None


def native_step_conflict(report: dict[str, JsonValue]) -> str | None:
    """Inspect the native claim, not the parent soak or launcher outcome."""
    repeats = report.get("repeat_count")
    if "iteration_results" in report or "iteration_results_version" in report:
        try:
            validate_iteration_results(report, repeats)
        except IterationResultsError as exc:
            return str(exc)
    if report.get("status") != "succeeded":
        return None
    return successful_step_conflict(
        report.get("steps", []),
        repeats,
        failure=report.get("failure"),
        cleanup_failures=report.get("cleanup_failures"),
    )


def _object(pairs: list[tuple[str, JsonValue]]) -> dict[str, JsonValue]:
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate JSON object keys")
        result[key] = value
    return result


def _finite_float(value: str) -> float:
    number = float(value)
    if not math.isfinite(number):
        raise ValueError("Non-finite JSON number")
    return number


def _reject_constant(_value: str) -> None:
    raise ValueError("Non-finite JSON constant")


def _check_depth(encoded: str) -> None:
    """Bound nesting before JSON recursion, respecting escaped characters inside strings."""
    depth, quoted, escaped = 0, False, False
    for char in encoded:
        if quoted:
            if escaped:
                escaped = False
            elif char == "\\":
                escaped = True
            elif char == '"':
                quoted = False
        elif char == '"':
            quoted = True
        elif char in "[{":
            depth += 1
            if depth > 32:
                raise ValueError("JSON nesting exceeds 32 levels")
        elif char in "]}":
            depth -= 1


def _reject_remote_namespace(source: Path) -> None:
    """Reject Windows remote/device syntax before even a filesystem metadata lookup."""
    if os.fspath(source).replace("\\", "/").startswith(("//", "/??/")):
        raise ValueError("Remote or device input namespace")


def read_report(source: Path, label: str) -> dict[str, JsonValue]:
    """Read one bounded regular file; never follow links or paths embedded in reports."""
    try:
        _reject_remote_namespace(source)
        path = Path(os.path.abspath(source))
        _reject_remote_namespace(path)
        for ancestor in (*reversed(path.parents), path):
            attributes = ancestor.lstat()
            if stat.S_ISLNK(attributes.st_mode) or (
                getattr(attributes, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
            ):
                raise ValueError("Linked or reparse input path")
        before = path.lstat()
        if not stat.S_ISREG(before.st_mode) or before.st_size > REPORT_LIMIT:
            raise ValueError("Input is not a regular file within 16 MiB")
        flags = (
            os.O_RDONLY
            | getattr(os, "O_BINARY", 0)
            | getattr(os, "O_NOFOLLOW", 0)
            | getattr(os, "O_NONBLOCK", 0)
        )
        with os.fdopen(os.open(path, flags), "rb") as stream:
            opened = os.fstat(stream.fileno())
            if not stat.S_ISREG(opened.st_mode) or (opened.st_dev, opened.st_ino) != (
                before.st_dev,
                before.st_ino,
            ):
                raise ValueError("Input changed before reading")
            if opened.st_size > REPORT_LIMIT:
                raise ValueError("Opened input exceeds 16 MiB")
            encoded = stream.read(opened.st_size + 1)
        if len(encoded) != opened.st_size:
            raise ValueError("Input changed while reading")
        return parse_report(encoded)
    except (OSError, ValueError, RecursionError) as exc:
        raise QueryComparisonError(
            f"{label} report must be a readable, unlinked regular UTF-8 JSON file "
            "within 16 MiB and 32 levels"
        ) from exc


def parse_report(encoded: bytes) -> dict[str, JsonValue]:
    """Decode the admitted original UTF-8 bytes of one bounded JSON object."""
    if len(encoded) > REPORT_LIMIT:
        raise ValueError("Input exceeds 16 MiB")
    return parse_bounded_object(encoded)


def parse_bounded_object(encoded: bytes) -> dict[str, JsonValue]:
    """Decode a document whose caller has already applied the artifact's own byte bound."""
    decoded = encoded.decode("utf-8-sig")
    _check_depth(decoded)
    value = json.loads(
        decoded,
        object_pairs_hook=_object,
        parse_float=_finite_float,
        parse_constant=_reject_constant,
    )
    if not isinstance(value, dict):
        raise ValueError("A single native report object is required")
    return value

"""Bounded foreground sessions compare shared batches with fresh owned Player processes."""

from models.play_scenario_limits import MAX_REPEATS

from collections import deque
from hashlib import sha256
import json
from unity_mcp_evidence.play_scenario_report_json import native_step_conflict, parse_report
import os
import stat
from pathlib import Path
import re
import time
from typing import Annotated, BinaryIO, Final, Literal
from uuid import uuid4
from xml.etree import ElementTree

from models.play_scenarios import JobId, PlayScenarioCommand
from pydantic import BaseModel, ConfigDict, Field, JsonValue, field_validator, model_validator
from cli.utils.play_scenario_soak_environment import ENVIRONMENT_FIELDS, RecordedEnvironment
from cli.utils.play_scenario_clock import scenario_unix_ms
from cli.utils.play_scenario_player import (
    LAUNCHER_EVIDENCE_LIMIT,
    encode_launcher_evidence,
    PlayerLaunchError,
    PlayerRunOptions,
    run_player,
)
from cli.utils.play_scenario_player_payload import PlayerPayloadError
from cli.utils.play_scenario_iterations import (
    add_iteration_counts,
    iteration_counts,
    zero_iteration_counts,
)
from cli.utils.play_scenario_reports import _xml_text, write_player_artifacts
from cli.utils.play_scenario_artifact_io import COMPLETION_MANIFEST, REPORT_EXPORT_GUARD
from cli.utils.play_scenario_checkpoint_artifacts import (
    admit_checkpoint_artifacts,
)

OUTCOME_LIMIT: Final = 4096
OUTCOME_FILE_LIMIT: Final = 8 * 1024**2
SUMMARY_LIMIT: Final = LAUNCHER_EVIDENCE_LIMIT
CHILD_ARTIFACT_LIMIT: Final = 32 * 1024**2
OWNED_FILES: Final = frozenset(
    {
        "request.json",
        "definition.json",
        "run.json",
        "junit.xml",
        COMPLETION_MANIFEST,
        REPORT_EXPORT_GUARD,
        "player.log",
        "progress.json",
        "process.json",
        "diagnostics.json",
        "cancel",
        "run.json.tmp",
        "progress.json.tmp",
    }
)


class PlayerSessionOptions(BaseModel):
    """Strict local admission, retention and runtime bounds for one finite session."""

    model_config = ConfigDict(frozen=True, extra="forbid")
    build_directory: Path
    output_directory: Path
    mode: Literal["shared-batches", "fresh-process", "compare"] = "shared-batches"
    iterations: Annotated[int, Field(strict=True, ge=1, le=1000)] = 100
    batch_size: Annotated[int, Field(strict=True, ge=2, le=MAX_REPEATS)] = 10
    max_runtime_seconds: Annotated[int, Field(strict=True, ge=1, le=86400)] = 3600
    timeout_seconds: Annotated[int, Field(strict=True, ge=1, le=86400)] = 300
    cleanup_wait_seconds: Annotated[int, Field(strict=True, ge=1, le=3600)] = 1860
    interval_seconds: Annotated[float, Field(strict=True, ge=0, le=60, allow_inf_nan=False)] = 0.5
    failure_policy: Literal["stop", "continue"] = "stop"
    retain_reports: Annotated[int, Field(strict=True, ge=1, le=64)] = 16
    source_revision: Annotated[str, Field(strict=True, max_length=128)] | None = None
    expected_build_revision: Annotated[str, Field(strict=True, max_length=128)] | None = None
    expected_build_id: JobId | None = None
    graphical: Annotated[bool, Field(strict=True)] = False

    @field_validator("source_revision", "expected_build_revision")
    @classmethod
    def bounded_revision(cls, value: str | None) -> str | None:
        return PlayScenarioCommand.check_revision(value)


class PlayerProcessReceipt(BaseModel):
    """Bounded launcher-owned lifetime evidence retained even after child artifact eviction."""

    model_config = ConfigDict(frozen=True, extra="ignore")
    schema_version: Annotated[int, Field(strict=True, ge=1, le=1)]
    job_id: JobId
    process_id: Annotated[int, Field(strict=True, ge=1, le=2**32 - 1)]
    actual_exit_code: Annotated[int, Field(strict=True, ge=-(2**31), le=2**32 - 1)] | None
    process_ended: Annotated[bool, Field(strict=True)]
    forced_termination: Annotated[bool, Field(strict=True)]
    started_unix_ms: Annotated[int, Field(strict=True, ge=0, le=2**63 - 1)]
    finished_unix_ms: Annotated[int, Field(strict=True, ge=0, le=2**63 - 1)]
    request_sha256: Annotated[str, Field(strict=True, pattern=r"^[0-9a-f]{64}$")]

    @model_validator(mode="after")
    def valid_lifetime(self) -> "PlayerProcessReceipt":
        if self.finished_unix_ms < self.started_unix_ms:
            raise ValueError("Process receipt interval is reversed")
        if self.process_ended != (self.actual_exit_code is not None):
            raise ValueError("Process exit observation and finalization disagree")
        return self

    def outcome_fields(self) -> dict[str, JsonValue]:
        """Distinguish process lifetime timestamps from native scenario execution timestamps."""
        return {
            "process_id": self.process_id,
            "actual_exit_code": self.actual_exit_code,
            "process_ended": self.process_ended,
            "forced_termination": self.forced_termination,
            "process_started_unix_ms": self.started_unix_ms,
            "process_finished_unix_ms": self.finished_unix_ms,
            "request_sha256": self.request_sha256,
        }


def _read_small(path: Path) -> dict[str, JsonValue]:
    if not path.is_file() or path.is_symlink():
        return {}
    with path.open("rb") as stream:
        encoded = stream.read(SUMMARY_LIMIT + 1)
    if len(encoded) > SUMMARY_LIMIT:
        raise PlayerLaunchError("Session child evidence exceeds its byte bound", path.parent)
    return parse_report(encoded)


def _retained_entries(directory: Path) -> tuple[Path, ...]:
    """Validate the entire bounded owned inventory before any eviction deletion."""
    captures = (
        admit_checkpoint_artifacts(directory, (directory / "run.json",))
        if (directory / "run.json").exists()
        else ()
    )
    checkpoint_names = {capture.filename for capture in captures}
    cancellation = f"cancel.{directory.name}"
    allowed_files = OWNED_FILES | checkpoint_names | {cancellation}
    entries = []
    with os.scandir(directory) as discovered:
        for entry in discovered:
            if len(entries) >= len(allowed_files):
                raise PlayerLaunchError("Session child contains too many artifacts", directory)
            entries.append(Path(entry.path))
    total_bytes = 0
    for entry in entries:
        info = entry.lstat()
        if (
            entry.name not in allowed_files
            or not stat.S_ISREG(info.st_mode)
            or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
            or (
                entry.name in {REPORT_EXPORT_GUARD, cancellation}
                and (info.st_size or info.st_nlink != 1)
            )
        ):
            raise PlayerLaunchError(
                "Session child contains unexpected or linked artifacts", directory
            )
        if entry.name not in checkpoint_names:
            total_bytes += info.st_size
    if total_bytes > CHILD_ARTIFACT_LIMIT:
        raise PlayerLaunchError("Session child artifacts exceed their byte bound", directory)
    return tuple(entries)


def _retain(directory: Path, kept: deque[Path], pinned: str | None, limit: int) -> None:
    """Evict only bounded, finalized owned child files beneath this session's runs directory."""
    if not directory.exists():
        return
    if (
        directory.is_symlink()
        or getattr(directory.lstat(), "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
        or not re.fullmatch(r"[0-9a-f]{32}", directory.name)
    ):
        raise PlayerLaunchError("Session artifact directory identity is invalid")
    info = _read_small(directory / "process.json")
    if not info.get("process_ended"):
        raise PlayerLaunchError(
            "Session cannot retain/evict an unconfirmed owned process", directory
        )
    _retained_entries(directory)
    kept.append(directory)
    while len(kept) > limit:
        candidate = next(entry for entry in kept if entry.name != pinned)
        if candidate.resolve().parent != directory.resolve().parent:
            raise PlayerLaunchError("Session eviction target leaves the owned runs directory")
        # The session owns the whole finalized child directory. Retire its guard
        # along with its reports when the directory is evicted.
        for entry in _retained_entries(candidate):
            entry.unlink()
        candidate.rmdir()
        kept.remove(candidate)


def _summary_file(
    summary: dict[str, JsonValue], directory: Path, filename: str = "session.json"
) -> None:
    encoded = encode_launcher_evidence(summary, "Player session summary", directory)
    temporary = directory / (filename + ".tmp")
    if temporary.write_bytes(encoded) != len(encoded):
        raise OSError("Player session summary write was incomplete")
    temporary.replace(directory / filename)


def _write_complete(stream: BinaryIO, encoded: bytes) -> None:
    if stream.write(encoded) != len(encoded):
        raise OSError("Player session artifact write was incomplete")


def _append_record(stream: BinaryIO, record: dict[str, JsonValue]) -> bytes:
    """Flush each bounded admission/outcome before exposing the next process boundary."""
    encoded = json.dumps(record, ensure_ascii=True, separators=(",", ":")).encode("utf-8") + b"\n"
    if len(encoded) > OUTCOME_LIMIT or stream.tell() + len(encoded) > OUTCOME_FILE_LIMIT:
        raise PlayerLaunchError("Player session journal exceeds its fixed bounds")
    offset = stream.tell()
    try:
        _write_complete(stream, encoded)
        stream.flush()
        os.fsync(stream.fileno())
    except OSError as exc:
        # Only remove this failed append; the previously durable prefix is immutable.
        try:
            stream.seek(offset)
            stream.truncate()
            stream.flush()
            os.fsync(stream.fileno())
        except OSError as rollback_error:
            exc.add_note("Session journal tail rollback failed: " + type(rollback_error).__name__)
        raise
    return encoded


def _compact_failure_text(value: str) -> str:
    """Bound escaped JSON bytes so Unicode previews cannot exhaust a journal row."""
    lower, upper = 0, min(len(value), 512)
    while lower < upper:
        middle = (lower + upper + 1) // 2
        if len(json.dumps(value[:middle], ensure_ascii=True)) <= 512:
            lower = middle
        else:
            upper = middle - 1
    return value[:lower]


def _compact_reproduction(reproduction: dict[str, JsonValue]) -> dict[str, JsonValue]:
    """Retain only already-recorded environment facts; malformed optional facts stay unknown."""
    snapshot = None
    raw = reproduction.get("environment")
    if isinstance(raw, dict):
        try:
            snapshot = RecordedEnvironment.model_validate(
                {key: raw.get(key) for key in ("schema_version", *ENVIRONMENT_FIELDS)}
            ).model_dump(mode="json")
        except ValueError:
            # Environment evidence is optional and must not erase a valid completion row.
            snapshot = None
    result: dict[str, JsonValue] = {"environment": snapshot}
    for key in ("unity_version", "package_version"):
        value = reproduction.get(key)
        result[key] = (
            value
            if isinstance(value, str)
            and 0 < len(json.dumps(value, ensure_ascii=True)) <= 128
            and not any(ord(character) < 32 for character in value)
            else None
        )
    return result


def _bound_record_environment(record: dict[str, JsonValue]) -> None:
    """Drop optional attribution if its exact escaped bytes exhaust the fixed journal row."""
    encoded = json.dumps(record, ensure_ascii=True, separators=(",", ":")).encode("utf-8")
    if len(encoded) + 1 > OUTCOME_LIMIT:
        for key in ("environment", "unity_version", "package_version"):
            record.pop(key, None)


def _compact_failure(report: dict[str, JsonValue]) -> dict[str, JsonValue] | None:
    failure = report.get("failure")
    if not isinstance(failure, dict):
        return None
    return {
        key: _compact_failure_text(value) if isinstance(value, str) else value
        for key, value in failure.items()
        if key in {"code", "message", "stage", "iteration", "step_index"}
        and isinstance(value, (str, int))
        and not isinstance(value, bool)
    }


def _arm_complete(counted: dict[str, int]) -> bool:
    return counted["executed"] == counted["planned"] and not any(
        counted[key] for key in ("pending", "running", "unknown")
    )


def _write_session_junit(summary: dict[str, JsonValue], directory: Path) -> None:
    """Stream compact child outcomes; raw native reports are never collected in memory."""
    counts = summary["outcome_counts"]
    incomplete = (
        summary["status"] in ("cancelled", "timed_out")
        or summary.get("session_error") is not None
        or not all(summary["arms_complete"].values())
    )
    header = ElementTree.Element(
        "testsuite",
        {
            "name": "player-session",
            "tests": str(summary["outcomes_recorded"] + int(incomplete)),
            "failures": str(counts["failures"]),
            "errors": str(counts["errors"] + int(incomplete)),
            "skipped": "0",
            "time": f"{max(0, summary['finished_unix_ms'] - summary['started_unix_ms']) / 1000:.3f}",
        },
    )
    opening = ElementTree.tostring(header, encoding="utf-8").replace(b" />", b">")
    temporary = directory / "junit.xml.tmp"
    with (
        temporary.open("wb") as output,
        (directory / "outcomes.jsonl").open("rb") as inputs,
    ):
        _write_complete(output, b'<?xml version="1.0" encoding="utf-8"?>\n' + opening)
        totals = summary.get("iteration_counts", {})
        if totals:
            properties = ElementTree.Element("properties")
            for mode, states in totals.items():
                for state, count in states.items():
                    ElementTree.SubElement(
                        properties, "property", name=f"iteration.{mode}.{state}", value=str(count)
                    )
            _write_complete(output, ElementTree.tostring(properties, encoding="utf-8"))
        outcomes_hash = sha256()
        for _index in range(2000):
            encoded = inputs.readline(OUTCOME_LIMIT + 1)
            if not encoded:
                break
            if len(encoded) > OUTCOME_LIMIT or not encoded.endswith(b"\n"):
                raise PlayerLaunchError("Player session outcome journal is truncated or oversized")
            outcomes_hash.update(encoded)
            entry = parse_report(encoded)
            start, finish = entry.get("started_unix_ms"), entry.get("finished_unix_ms")
            duration = (
                max(0, finish - start) / 1000
                if isinstance(start, int) and isinstance(finish, int)
                else 0
            )
            case = ElementTree.Element(
                "testcase",
                name=str(entry["job_id"]),
                classname=str(entry["mode"]),
                time=f"{duration:.3f}",
            )
            properties = ElementTree.SubElement(case, "properties")
            for key in (
                "mode",
                "process_scope",
                "repeat_count",
                "native_report_available",
                "native_report_sha256",
                "artifact_directory",
                "definition_hash",
                "build_id",
                "build_source_revision",
                "payload_hash",
                "payload_verification",
            ):
                ElementTree.SubElement(
                    properties, "property", name=key, value=_xml_text(str(entry.get(key, "")))
                )
            for state, count in entry.get("iteration_counts", {}).items():
                ElementTree.SubElement(
                    properties, "property", name=f"iteration.{state}", value=str(count)
                )
            if entry["status"] == "failed" and not entry.get("client_error"):
                ElementTree.SubElement(
                    case, "failure", type="scenario_failed"
                ).text = "Native Player scenario failed"
            elif (
                entry["status"] != "succeeded"
                or entry["exit_code"] != 0
                or entry.get("client_error")
            ):
                ElementTree.SubElement(case, "error", type="player_child_error").text = _xml_text(
                    str(entry.get("client_error") or entry["status"])
                )
            _write_complete(output, ElementTree.tostring(case, encoding="utf-8"))
        if (
            summary.get("outcomes_sha256") is not None
            and summary["outcomes_sha256"] != outcomes_hash.hexdigest()
        ):
            raise PlayerLaunchError("Player session outcome journal differs from durable writes")
        if inputs.read(1):
            raise PlayerLaunchError("Player session outcome journal exceeds its child bound")
        if incomplete:
            case = ElementTree.Element(
                "testcase", name="session_completion", classname="player-session", time="0.000"
            )
            ElementTree.SubElement(case, "error", type="session_incomplete").text = str(
                summary["status"]
            )
            _write_complete(output, ElementTree.tostring(case, encoding="utf-8"))
        _write_complete(output, b"</testsuite>")
        output.flush()
        os.fsync(output.fileno())
    temporary.replace(directory / "junit.xml")


def run_player_session(options: PlayerSessionOptions) -> tuple[dict[str, JsonValue], Path, int]:
    """Run finite batches serially, preserve the first failure, and stop admission on cancellation."""
    session_id = uuid4().hex
    options.output_directory.mkdir(parents=True, exist_ok=True)
    directory = options.output_directory.resolve() / session_id
    if directory.is_relative_to(options.build_directory.resolve()):
        raise PlayerLaunchError(
            "Player sessions must store artifacts outside the immutable build directory"
        )
    directory.mkdir(exist_ok=False)
    runs = directory / "runs"
    runs.mkdir()
    modes = ("shared-batches", "fresh-process") if options.mode == "compare" else (options.mode,)
    completed = {mode: 0 for mode in modes}
    scheduled = {mode: 0 for mode in modes}
    counts = {"failures": 0, "errors": 0}
    admissions_hash, outcomes_hash = sha256(), sha256()
    iteration_totals = {mode: zero_iteration_counts() for mode in modes}
    for total in iteration_totals.values():
        total["planned"] = total["pending"] = options.iterations
    summary: dict[str, JsonValue] = {
        "schema_version": 2,
        "session_id": session_id,
        "status": "running",
        "mode": options.mode,
        "process_scope": "batch",
        "iterations_per_process": {
            mode: options.batch_size if mode == "shared-batches" else 1 for mode in modes
        },
        "requested_iterations": options.iterations,
        "completed_iterations": completed,
        "iteration_counts": iteration_totals,
        "active_child": None,
        "scheduled_iterations": scheduled,
        "children_started": 0,
        "children_finalized": 0,
        "outcomes_recorded": 0,
        "first_failure": None,
        "session_error": None,
        "arms_complete": {mode: False for mode in modes},
        "started_unix_ms": scenario_unix_ms(),
        "finished_unix_ms": None,
        "last_outcomes": [],
        "retained_job_ids": [],
        "outcome_counts": counts,
        "source_revision": options.source_revision,
        "expected_build_revision": options.expected_build_revision,
        "expected_build_id": options.expected_build_id,
    }
    recent: deque[dict[str, JsonValue]] = deque(maxlen=32)
    kept: deque[Path] = deque()
    pinned: str | None = None
    deadline = time.monotonic() + options.max_runtime_seconds
    stopped = False
    exit_code = 0
    try:
        _summary_file(summary, directory)
        _summary_file(summary, directory, "session-start.json")
        with (
            (directory / "outcomes.jsonl").open("xb") as journal,
            (directory / "admissions.jsonl").open("xb") as admissions,
        ):
            for mode in modes:
                while scheduled[mode] < options.iterations and not stopped:
                    remaining = deadline - time.monotonic()
                    if remaining < 1:
                        summary["status"] = "timed_out"
                        exit_code = 1
                        stopped = True
                        break
                    repeats = min(
                        options.batch_size if mode == "shared-batches" else 1,
                        options.iterations - scheduled[mode],
                    )
                    job_id = uuid4().hex
                    child_directory = runs / job_id
                    admission: dict[str, JsonValue] = {
                        "schema_version": 1,
                        "session_id": session_id,
                        "sequence": summary["outcomes_recorded"] + 1,
                        "mode": mode,
                        "job_id": job_id,
                        "repeat_count": repeats,
                    }
                    admissions_hash.update(_append_record(admissions, admission))
                    scheduled[mode] += repeats
                    iteration_totals[mode]["pending"] -= repeats
                    iteration_totals[mode]["unknown"] += repeats
                    summary["active_child"] = admission
                    _summary_file(summary, directory)
                    child_counts = zero_iteration_counts()
                    child_counts["planned"] = child_counts["unknown"] = repeats
                    record: dict[str, JsonValue] = {
                        "schema_version": 2,
                        "session_id": session_id,
                        "sequence": summary["outcomes_recorded"] + 1,
                        "mode": mode,
                        "process_scope": "batch",
                        "job_id": job_id,
                        "repeat_count": repeats,
                        "status": "infrastructure_error",
                        "exit_code": 1,
                        "native_report_available": False,
                        "native_report_sha256": None,
                        "artifact_directory": f"runs/{job_id}",
                        "started_unix_ms": None,
                        "finished_unix_ms": None,
                        "client_error": None,
                        "process_id": None,
                        "actual_exit_code": None,
                        "process_ended": False,
                        "forced_termination": False,
                        "process_started_unix_ms": None,
                        "process_finished_unix_ms": None,
                        "request_sha256": None,
                        "iteration_counts": child_counts,
                        "iteration_results_source": "unavailable",
                        "failure": None,
                    }
                    expected_native_exit = None
                    try:
                        outcome = run_player(
                            PlayerRunOptions(
                                build_directory=options.build_directory,
                                output_directory=runs,
                                repeat_count=repeats,
                                graphical=options.graphical,
                                timeout_seconds=options.timeout_seconds,
                                source_revision=options.source_revision,
                                cleanup_wait_seconds=options.cleanup_wait_seconds,
                                deadline_monotonic=deadline,
                                expected_build_revision=options.expected_build_revision,
                                expected_build_id=options.expected_build_id,
                                require_verified_payload=True,
                                player_job_id=job_id,
                            )
                        )
                        child_directory = outcome.directory
                        expected_native_exit = outcome.report["exit_code"]
                        artifact_failed = outcome.report.get("report_error") or outcome.report.get(
                            "persistence_error"
                        )
                        record.update(
                            {
                                "status": outcome.report["status"],
                                "exit_code": outcome.exit_code,
                                "native_report_available": True,
                                "native_report_sha256": sha256(
                                    (child_directory / "run.json").read_bytes()
                                ).hexdigest(),
                                "started_unix_ms": outcome.report.get("started_unix_ms"),
                                "finished_unix_ms": outcome.report.get("finished_unix_ms"),
                                "client_error": _compact_failure_text(outcome.client_error)
                                if outcome.client_error
                                else (
                                    "player_native_report_export_failed"
                                    if artifact_failed
                                    else None
                                ),
                                **{
                                    key: outcome.report["reproduction"].get(key)
                                    for key in (
                                        "definition_hash",
                                        "build_id",
                                        "build_source_revision",
                                        "payload_hash",
                                        "payload_verification",
                                    )
                                },
                            }
                        )
                        if native_step_conflict(outcome.report):
                            # Keep the native bytes and process result, but never project
                            # contradictory steps as completed passes into a durable journal.
                            record["status"] = "infrastructure_error"
                        else:
                            child_counts = iteration_counts(outcome.report, repeats)
                            record["iteration_counts"] = child_counts
                            record["iteration_results_source"] = (
                                "native"
                                if "iteration_results_version" in outcome.report
                                else "legacy_steps"
                            )
                        record["failure"] = _compact_failure(outcome.report)
                        record.update(_compact_reproduction(outcome.report["reproduction"]))
                        if artifact_failed:
                            summary["session_error"] = (
                                summary["session_error"] or "session_child_artifact_failed"
                            )
                            stopped = True
                        write_player_artifacts(
                            outcome.report, child_directory, outcome.client_error
                        )
                        del outcome
                    except KeyboardInterrupt:
                        record["status"], record["exit_code"], record["client_error"] = (
                            "cancelled",
                            130,
                            "Session interrupted before child admission",
                        )
                    except OSError as exc:
                        record["exit_code"] = 1
                        record["client_error"] = record["client_error"] or (
                            type(exc).__name__ + ": player child admission or export failed"
                        )
                        summary["session_error"] = (
                            summary["session_error"] or "session_child_artifact_failed"
                        )
                        stopped = True
                    except (PlayerLaunchError, PlayerPayloadError, ValueError) as exc:
                        record["exit_code"] = 1
                        record["client_error"] = record["client_error"] or (
                            type(exc).__name__ + ": player child admission or export failed"
                        )
                        if isinstance(exc.__cause__, OSError):
                            summary["session_error"] = (
                                summary["session_error"] or "session_child_artifact_failed"
                            )
                            stopped = True
                    process: dict[str, JsonValue] = {}
                    try:
                        encoded_process = _read_small(child_directory / "process.json")
                        if encoded_process:
                            receipt = PlayerProcessReceipt.model_validate(encoded_process)
                            if receipt.job_id != job_id or (
                                expected_native_exit is not None
                                and receipt.actual_exit_code != expected_native_exit
                            ):
                                raise ValueError("Process receipt does not match the owned child")
                            process = receipt.model_dump(mode="json")
                            record.update(receipt.outcome_fields())
                        elif record["native_report_available"]:
                            raise ValueError("Process lifetime receipt is missing")
                    except (PlayerLaunchError, OSError, ValueError):
                        record["exit_code"] = 1
                        record["client_error"] = (
                            record["client_error"] or "session_process_evidence_invalid"
                        )

                    if process.get("process_id") is not None:
                        summary["children_started"] += 1
                    if process.get("process_ended") is True:
                        summary["children_finalized"] += 1
                    try:
                        diagnostics = _read_small(child_directory / "diagnostics.json")
                    except (PlayerLaunchError, OSError, ValueError):
                        diagnostics = {}
                        record["exit_code"] = 1
                        record["client_error"] = (
                            record["client_error"] or "session_diagnostics_unavailable"
                        )
                        summary["session_error"] = (
                            summary["session_error"] or "session_diagnostics_unavailable"
                        )
                        stopped = True
                    if diagnostics.get("interrupted") is True:
                        record["exit_code"], record["status"] = 130, "cancelled"
                    elif (
                        diagnostics.get("deadline_reached") is True and time.monotonic() >= deadline
                    ):
                        summary["status"] = "timed_out"
                        stopped = True
                    _bound_record_environment(record)
                    failed = record["exit_code"] != 0
                    if failed:
                        exit_code = 130 if record["exit_code"] == 130 else max(1, exit_code)
                        if summary["first_failure"] is None:
                            summary["first_failure"] = dict(record)
                            pinned = job_id
                    # Advance admission once, including a failed child; no retry can erase it.
                    if process.get("process_ended") is not True and child_directory.exists():
                        stopped = True
                    if summary["outcomes_recorded"] >= 2000:
                        raise PlayerLaunchError("Player session exceeds its child bound")
                    outcomes_hash.update(_append_record(journal, record))
                    if failed:
                        counts[
                            "failures"
                            if record["status"] == "failed" and not record["client_error"]
                            else "errors"
                        ] += 1
                    # Resolve only a durable outcome; an unsuccessful append stays unknown.
                    iteration_totals[mode]["unknown"] -= repeats
                    contribution = dict(child_counts)
                    contribution["planned"] = 0
                    iteration_totals[mode] = add_iteration_counts(
                        iteration_totals[mode], contribution
                    )
                    completed[mode] = iteration_totals[mode]["executed"]
                    summary["active_child"] = None
                    summary["outcomes_recorded"] += 1
                    recent.append(record)
                    while len(json.dumps(list(recent), ensure_ascii=True).encode("utf-8")) > 49152:
                        recent.popleft()
                    if process.get("process_ended") is True:
                        try:
                            _retain(child_directory, kept, pinned, options.retain_reports)
                        except (PlayerLaunchError, OSError, ValueError):
                            summary["session_error"] = (
                                summary["session_error"] or "session_retention_failed"
                            )
                            stopped, exit_code = True, max(1, exit_code)
                    summary["last_outcomes"] = list(recent)
                    summary["retained_job_ids"] = [entry.name for entry in kept]
                    summary["arms_complete"] = {
                        arm: _arm_complete(iteration_totals[arm]) for arm in modes
                    }
                    _summary_file(summary, directory)
                    if record["exit_code"] == 130:
                        summary["status"] = "cancelled"
                        stopped = True
                    elif failed and options.failure_policy == "stop":
                        stopped = True
                    if not stopped and scheduled[mode] < options.iterations:
                        try:
                            time.sleep(
                                min(options.interval_seconds, max(0, deadline - time.monotonic()))
                            )
                        except KeyboardInterrupt:
                            summary["status"] = "cancelled"
                            exit_code, stopped = 130, True
    except (PlayerLaunchError, OSError, ValueError) as exc:
        summary["session_error"] = summary["session_error"] or (
            "session_persistence_failed: " + type(exc).__name__
        )
        exit_code = max(1, exit_code)
    except KeyboardInterrupt:
        summary["status"] = "cancelled"
        exit_code = 130
    if summary["status"] == "running":
        summary["status"] = (
            "failed"
            if summary["first_failure"] is not None or summary["session_error"] is not None
            else "succeeded"
        )
    for total in iteration_totals.values():
        total["skipped"] += total["pending"]
        total["pending"] = 0
    summary["arms_complete"] = {
        mode: _arm_complete(total) for mode, total in iteration_totals.items()
    }
    summary["admissions_sha256"] = admissions_hash.hexdigest()
    summary["outcomes_sha256"] = outcomes_hash.hexdigest()
    summary["finished_unix_ms"] = scenario_unix_ms()
    summary["active_child"] = None
    try:
        _summary_file(summary, directory)
    except (PlayerLaunchError, OSError, ValueError) as exc:
        summary["session_error"] = summary["session_error"] or (
            "session_final_checkpoint_failed: " + type(exc).__name__
        )
        summary["status"] = "cancelled" if exit_code == 130 else "failed"
        exit_code = max(1, exit_code)
    try:
        _write_session_junit(summary, directory)
    except (PlayerLaunchError, OSError, ValueError) as exc:
        summary["session_error"] = summary["session_error"] or (
            "session_junit_failed: " + type(exc).__name__
        )
        summary["status"] = "cancelled" if exit_code == 130 else "failed"
        exit_code = max(1, exit_code)
    if summary["session_error"] is not None:
        # One bounded retry can publish the final failure after a transient disk fault.
        try:
            _summary_file(summary, directory)
        except (PlayerLaunchError, OSError, ValueError) as exc:
            summary["finalization_error"] = (
                "session_final_checkpoint_unavailable: " + type(exc).__name__
            )
    return summary, directory, exit_code

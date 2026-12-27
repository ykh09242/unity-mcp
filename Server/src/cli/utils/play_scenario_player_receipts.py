"""Reconcile live and retained Player evidence without changing the native report."""

from pydantic import BaseModel, ConfigDict, model_validator

from cli.utils.play_scenario_iterations import Timestamp
from cli.utils.play_scenario_player_progress import (
    PROGRESS_HISTORY_LIMIT,
    ProgressSample,
    parse_progress,
)
from cli.utils.play_scenario_soak import SoakRequest
from models.play_scenario_limits import MAX_REPEATS
from unity_mcp_evidence.play_scenario_report_json import (
    native_publication_errors,
    native_step_conflict,
)


def validate_replay_settings(request, raw, scenario=None):
    """Bind applied controls to the launch. Older unseeded Players omit both values."""
    reproduction = raw.get("reproduction", {})
    seed, delay = request.get("replay_seed"), request.get("start_delay_frames")
    if "replay_seed" not in request and "start_delay_frames" not in request:
        if (
            reproduction.get("replay_seed") is not None
            or type(reproduction.get("start_delay_frames", 0)) is not int
            or reproduction.get("start_delay_frames", 0) != 0
            or {"requested_replay_seed", "requested_start_delay_frames", "replay_seed_applied"}
            & reproduction.keys()
        ):
            raise ValueError("Unexpected Player replay settings")
        return
    if (
        type(seed) is not int
        or not -(2**31) <= seed < 2**31
        or type(delay) is not int
        or not 0 <= delay <= 120
        or request.get("schema_version") != 2
        or request.get("repeat_count") != 1
        or raw.get("repeat_count") != 1
        or "soak" in request
    ):
        raise ValueError("Invalid controlled Player replay request")
    requested = {"requested_replay_seed": seed, "requested_start_delay_frames": delay}
    if "replay_seed_applied" in reproduction or requested.keys() & reproduction.keys():
        if (
            any(
                type(reproduction.get(key)) is not int or reproduction[key] != value
                for key, value in requested.items()
            )
            or type(reproduction.get("replay_seed_applied")) is not bool
        ):
            raise ValueError("Player replay request identity mismatch")
        if reproduction["replay_seed_applied"] is False:
            if scenario is None:
                # Only the launcher can admit a cancellation against its frozen plan.
                raise ValueError("Player replay was not applied")
            observed_delay = reproduction.get("start_delay_frames")
            steps = raw.get("steps")
            planned_steps = (
                len(scenario.setup_steps) + len(scenario.steps) + len(scenario.cleanup_steps)
            )
            ledger = raw.get("iteration_results")
            if (
                raw.get("status") == "cancelled"
                and raw.get("exit_code") == 1
                and "replay_seed" not in reproduction
                and type(observed_delay) is int
                and 0 <= observed_delay <= delay
                and isinstance(ledger, list)
                and all(isinstance(row, dict) and row.get("status") == "skipped" for row in ledger)
                and isinstance(steps, list)
                and len(steps) == planned_steps
                and all(
                    isinstance(step, dict)
                    and step.get("status") == "skipped"
                    and step.get("started_unix_ms") is None
                    for step in steps
                )
            ):
                return
            raise ValueError("Player report lacks evidence of cancellation before replay")
    # Older Players record only the applied values.
    if any(
        type(reproduction.get(key)) is not int or reproduction[key] != value
        for key, value in (("replay_seed", seed), ("start_delay_frames", delay))
    ):
        raise ValueError("Player did not apply the requested replay seed and frame delay")


class PlayerLifetime(BaseModel):
    """Process times are separate from the native report's execution interval."""

    model_config = ConfigDict(frozen=True, extra="ignore")
    started_unix_ms: Timestamp
    finished_unix_ms: Timestamp

    @model_validator(mode="after")
    def ordered_interval(self):
        if self.finished_unix_ms < self.started_unix_ms:
            raise ValueError("Player receipt interval is reversed")
        return self


def validate_interval(record, *, required=False):
    """Older receipts can omit the interval. Never accept partial or reversed timestamps."""
    if required or "started_unix_ms" in record or "finished_unix_ms" in record:
        return PlayerLifetime.model_validate(record)
    return None


def validate_report_interval(process, raw, *, required=False):
    """Both clocks publish UTC milliseconds. A retained report must fit its launch."""
    lifetime = validate_interval(process, required=required)
    report = validate_interval(raw, required=required)
    if (
        lifetime is not None
        and report is not None
        and not (
            lifetime.started_unix_ms
            <= report.started_unix_ms
            <= report.finished_unix_ms
            <= lifetime.finished_unix_ms
        )
    ):
        raise ValueError("Report lifetime is stale or unfinished")


def validate_heartbeat(sample, lifetime):
    if (
        sample.has_heartbeat
        and lifetime is not None
        and not lifetime.started_unix_ms <= sample.heartbeat_unix_ms <= lifetime.finished_unix_ms
    ):
        raise ValueError("Player heartbeat is outside its process lifetime")


def validate_progress_history(history, receipt=None, *, process=None):
    """Return whether the compact process samples independently show main-loop activity."""
    if not isinstance(history, list) or len(history) > PROGRESS_HISTORY_LIMIT:
        raise ValueError("Invalid progress history")
    if process is not None and process.get("progress_error") not in (None, ""):
        raise ValueError("Launcher observed invalid Player progress")
    lifetime = validate_interval(process) if process is not None else None
    if receipt is not None:
        validate_heartbeat(receipt, lifetime)
    previous = None
    for row in history:
        sample = ProgressSample.model_validate(row)
        validate_heartbeat(sample, lifetime)
        if previous is not None and (
            sample.sequence == previous.sequence or sample.regressed_from(previous)
        ):
            raise ValueError("Progress history regressed")
        previous = sample
    # The launcher writes process.json before one last progress read. That
    # read can advance, but cannot contradict an earlier observation.
    if previous is None:
        return False
    if receipt is not None and ProgressSample.model_validate(receipt.sample()).regressed_from(
        previous
    ):
        raise ValueError("Final progress regressed")
    return previous.has_heartbeat


def _progress_matches(request, raw, process, diagnostics):
    history = process.get("progress_observations", [])
    progress = diagnostics.get("last_progress")
    if progress is None:
        if history != [] or process.get("progress_error") not in (None, ""):
            return False
        # Legacy captures may have no progress instrumentation at all.
        if "last_progress" not in diagnostics:
            heartbeat = diagnostics.get("heartbeat_observed", True)
            return type(heartbeat) is bool and (raw.get("status") != "succeeded" or heartbeat)
        return (
            raw.get("status") != "succeeded"
            and diagnostics.get("heartbeat_observed", False) is False
        )

    bound = raw.get("repeat_count", MAX_REPEATS)
    if type(bound) is not int or not 1 <= bound <= MAX_REPEATS:
        return False
    if "soak" in request or "soak" in raw:
        soak = raw.get("soak")
        options = SoakRequest.model_validate(request.get("soak"))
        if (
            bound != 1
            or "iterations" not in options.model_fields_set
            or not isinstance(soak, dict)
            or type(soak.get("requested_iterations")) is not int
            or soak["requested_iterations"] != options.iterations
        ):
            return False
        bound = options.iterations
    receipt = parse_progress(progress, bound)
    if (
        receipt.job_id != raw["job_id"]
        or receipt.process_id != process.get("process_id")
        or any(
            getattr(receipt, key) != raw.get("reproduction", {}).get(key)
            for key in ("build_id", "build_source_revision", "payload_hash", "definition_hash")
        )
        or diagnostics.get("heartbeat_observed", receipt.has_heartbeat) is not receipt.has_heartbeat
        or (raw.get("status") == "succeeded" and not receipt.has_heartbeat)
    ):
        return False
    validate_progress_history(history, receipt, process=process)
    return True


def native_finalized(raw, process, diagnostics, *, request=None, compact=False):
    """Match an owned process to its native result, allowing old pixel receipts by opt-in."""
    job = raw.get("job_id")
    reproduction = raw.get("reproduction", {})
    if (
        not isinstance(job, str)
        or not job
        or process.get("job_id") != job
        or diagnostics.get("job_id") != job
        or any(
            type(receipt["schema_version"]) is not int or receipt["schema_version"] != 1
            for receipt in (process, diagnostics)
            if "schema_version" in receipt
        )
        or not isinstance(reproduction, dict)
        or reproduction.get("job_id", job) != job
        or reproduction.get("payload_verification", "launcher_admission") != "launcher_admission"
    ):
        return False
    # The reproduction pair runner never sends replay controls. Other readers
    # retain the original request and validate its exact bytes separately.
    request = request if request is not None else {}
    try:
        validate_replay_settings(request, raw)
        validate_report_interval(process, raw)
        if not _progress_matches(request, raw, process, diagnostics):
            return False
    except ValueError:
        return False
    # Compact observations may lack both PIDs and some redundant terminal fields.
    # A present field, even null, must agree with the other receipts.
    if not compact or "process_id" in process or "process_id" in diagnostics:
        pid = process.get("process_id")
        if (
            type(pid) is not int
            or pid <= 0
            or type(diagnostics.get("process_id")) is not int
            or diagnostics["process_id"] != pid
        ):
            return False
    actual = process.get("actual_exit_code")
    native = raw.get("exit_code", actual if compact else None)
    observed = diagnostics.get("process_exit_code", actual if compact else None)
    return (
        raw.get("execution_environment") == "player"
        and raw.get("finalization_state") == "completed"
        and raw.get("runner_resources_released", compact) is True
        and not native_publication_errors(raw)
        and not native_step_conflict(raw)
        and diagnostics.get("cleanup_state") == "native_finalized"
        and diagnostics.get("failure_code") in (None, "")
        and diagnostics.get("payload_verification") == "launcher_admission"
        and diagnostics.get("deadline_reached", False if compact else None) is False
        and diagnostics.get("caller_deadline_reached", False) is False
        and diagnostics.get("interrupted", False) is False
        and diagnostics.get("progress_error") in (None, "")
        and process.get("process_ended") is True
        and process.get("forced_termination") is False
        and type(actual) is int
        and type(native) is int
        and type(observed) is int
        and actual == observed == native
    )

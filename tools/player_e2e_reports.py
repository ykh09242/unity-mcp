"""Native report and progress proof for Player assurance gates."""

from pathlib import Path
import re
import json
import sys
from xml.etree import ElementTree

from player_e2e_artifacts import read_json, read_request

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Server/src"))
from unity_mcp_evidence.play_scenario_report_json import native_step_conflict
from cli.utils.play_scenario_player_progress import ProgressSample, parse_progress
from cli.utils.play_scenario_player_receipts import (
    validate_replay_settings,
    validate_report_interval,
    validate_heartbeat,
    validate_interval,
    validate_progress_history,
)
from cli.utils.play_scenario_soak import SoakRequest
from models.play_scenario_limits import MAX_REPEATS


def require(condition: bool, message: str) -> None:
    """Fail closed with a criterion-specific diagnostic."""
    if not condition:
        raise ValueError(message)


def require_published(report: dict) -> None:
    """Require consistent success evidence and absent or null publication diagnostics."""
    if conflict := native_step_conflict(report):
        raise ValueError(conflict)
    require(
        all(
            report.get(key) is None
            for key in ("report_error", "persistence_error", "progress_error")
        ),
        "Native report contains a publication error",
    )


def check_progress(
    observations: list, request: dict, pid: int, *, final=None, process=None, require_heartbeat=True
):
    """Check real native snapshots. The outer soak sampler keeps one per iteration."""
    soak = request.get("soak")
    bound = request.get("repeat_count", MAX_REPEATS)
    require(type(bound) is int and 1 <= bound <= MAX_REPEATS, "Invalid progress repeat count")
    if soak is not None:
        options = SoakRequest.model_validate(soak)
        require(bound == 1 and "iterations" in options.model_fields_set, "Invalid progress soak")
        bound = options.iterations
    limit = 1024 if soak is not None else 256
    require(
        isinstance(observations, list) and 1 <= len(observations) <= limit,
        "Missing bounded progress observations",
    )

    lifetime = validate_interval(process) if process is not None else None

    def snapshot(value):
        receipt = parse_progress(value, bound)
        validate_heartbeat(receipt, lifetime)
        for key in (
            "job_id",
            "definition_hash",
            "build_id",
            "payload_hash",
            "build_source_revision",
        ):
            require(getattr(receipt, key) == request.get(key), "Progress identity mismatch: " + key)
        require(
            type(pid) is int and receipt.process_id == pid, "Progress process identity mismatch"
        )
        return receipt

    previous = None
    for progress in observations:
        observed = snapshot(progress)
        if previous is not None:
            require(
                observed.sequence > previous.sequence and not observed.regressed_from(previous),
                "Progress sequence repeated or counters regressed",
            )
        previous = observed
    if require_heartbeat:
        require(observed.has_heartbeat, "Initial snapshot is not actual main-loop liveness")
    if final is not None:
        observed = snapshot(final)
        require(not observed.regressed_from(previous), "Final global progress regressed")
    return observed


def _check_publication_copies(external, history, diagnostic, final):
    """One owned process publishes each sequence once. Samplers may skip different updates."""
    publications = {}
    for row in (*external, *history, diagnostic, final):
        if row is None:
            continue
        previous = publications.setdefault(row["sequence"], {})
        require(
            all(row[key] == previous[key] for key in row.keys() & previous.keys()),
            "Conflicting copies of a Player progress publication",
        )
        previous.update(row)

    # The CLI and the outer sampler can each miss a regression visible only in their union.
    fields = set(ProgressSample.model_fields)
    prior = None
    for sequence in sorted(publications):
        merged = publications[sequence]
        sample = ProgressSample.model_validate({key: merged[key] for key in fields})
        if prior is not None:
            require(not sample.regressed_from(prior), "Player progress publications regressed")
        prior = sample


def check_recorded_progress(
    directory,
    request,
    process,
    diagnostics,
    *,
    external=None,
    require_history=False,
    incomplete=False,
):
    """Validate supplied evidence even when the expected native result is an interruption."""
    pid = process["process_id"]
    path = directory / "progress.json"
    final = read_json(path, 16384) if not incomplete or path.exists() else None

    def checked(rows, *, terminal=None):
        return check_progress(
            rows, request, pid, process=process, final=terminal, require_heartbeat=not incomplete
        )

    receipt = checked([final]) if final is not None else None
    if external is not None and (not incomplete or external != []):
        checked(external, terminal=final)
    for key, expected in (
        ("job_id", request["job_id"]),
        ("process_id", pid),
        ("process_exit_code", process["actual_exit_code"]),
    ):
        if key in diagnostics:
            require(
                type(diagnostics[key]) is type(expected) and diagnostics[key] == expected,
                "Diagnostics identity or exit mismatch: " + key,
            )
    require(diagnostics.get("progress_error") in (None, ""), "Invalid launcher progress")
    last = receipt
    if diagnostics.get("last_progress") is not None:
        last = checked([diagnostics["last_progress"]])
        if receipt is not None:
            require(not receipt.regressed_from(last), "Final progress contradicts diagnostics")
    if "heartbeat_observed" in diagnostics:
        require(
            diagnostics["heartbeat_observed"] is (last is not None and last.has_heartbeat),
            "Diagnostics heartbeat differs from recorded progress",
        )
    history = process.get("progress_observations", [])
    live = validate_progress_history(history, last, process=process)
    _check_publication_copies(external or [], history, diagnostics.get("last_progress"), final)
    if require_history:
        require(live, "CLI progress samples lack main-loop liveness")


def check_request_scenario(request, bundle):
    """Legacy requests can omit the name. A supplied name must identify the frozen scenario."""
    if "scenario_name" in request:
        name = bundle.get("definition", {}).get("name")
        require(
            isinstance(name, str) and name and request["scenario_name"] == name,
            "Request frozen scenario mismatch",
        )


def check_unstarted_body(report: dict, definition: dict, repeat_count: int) -> None:
    """A failure before the first step must finalize every planned iteration and step as skipped."""
    finished = report["finished_unix_ms"]
    ledger = report.get("iteration_results")
    steps = report.get("steps")
    expected_steps = repeat_count * sum(
        len(definition.get(field, [])) for field in ("setup_steps", "steps", "cleanup_steps")
    )

    def skipped(row: dict) -> bool:
        return (
            row.get("status") == "skipped"
            and row.get("started_unix_ms") is None
            and row.get("finished_unix_ms") == finished
        )

    require(
        report.get("iteration_results_version") == 1
        and isinstance(ledger, list)
        and [row.get("iteration") for row in ledger] == list(range(1, repeat_count + 1))
        and all(skipped(row) for row in ledger),
        "Startup failure contains unfinished or fabricated attempted iterations",
    )
    require(
        isinstance(steps, list)
        and len(steps) == expected_steps
        and all(skipped(step) for step in steps),
        "Startup failure dispatched scenario steps",
    )


def check_report(
    directory: Path,
    bundle: dict,
    process: dict,
    *,
    cleanup_failure: bool = False,
    before_first_step: bool = False,
    require_cleanup: bool = True,
) -> dict:
    """Require identity, terminal state, cleanup and actual native exit agreement."""
    return check_requested_report(
        directory,
        bundle,
        process,
        read_request(directory, process),
        cleanup_failure=cleanup_failure,
        before_first_step=before_first_step,
        require_cleanup=require_cleanup,
    )


def check_requested_report(
    directory: Path,
    bundle: dict,
    process: dict,
    request: dict,
    *,
    cleanup_failure=False,
    before_first_step=False,
    require_cleanup=True,
) -> dict:
    report = read_json(directory / "run.json")
    check_request_scenario(request, bundle)
    if "build_target" in bundle:
        environment = report.get("reproduction", {}).get("environment", {})
        require(
            bundle.get("build_target") == "windows64"
            and environment.get("platform") == "WindowsPlayer"
            and environment.get("scripting_backend") == bundle.get("scripting_backend")
            and environment.get("operating_system")
            and environment.get("architecture"),
            "Actual native Windows platform/backend attribution differs from build",
        )
    require(
        re.fullmatch(r"[0-9a-f]{32}", str(request.get("job_id"))) is not None,
        "Invalid job identity",
    )
    for key in ("build_id", "payload_hash", "build_source_revision", "definition_hash"):
        require(request.get(key) == bundle.get(key), "Request/build mismatch: " + key)
        require(
            report.get("reproduction", {}).get(key) == bundle.get(key),
            "Report/build mismatch: " + key,
        )
    require(
        report.get("reproduction", {}).get("source_revision") == request.get("source_revision"),
        "Report caller reproduction label differs from request",
    )
    for key in ("job_id", "repeat_count", "timeout_seconds"):
        require(report.get(key) == request.get(key), "Report/request mismatch: " + key)
    require(report.get("scenario") == bundle.get("definition"), "Report frozen scenario mismatch")
    require(
        report.get("execution_environment") == "player"
        and report.get("player_schema_version") == 2,
        "Report is not verified v2 Player evidence",
    )
    require(
        report.get("reproduction", {}).get("payload_verification") == "launcher_admission",
        "Payload verification scope is missing",
    )
    require_published(report)
    require(
        report.get("finalization_state") == "completed"
        and report.get("runner_resources_released") is True,
        "Report did not complete/release",
    )
    require(
        process.get("process_ended") is True and process.get("forced_termination") is False,
        "Native process did not finalize naturally",
    )
    require(
        report.get("exit_code") == process.get("actual_exit_code"), "Native exit/report mismatch"
    )
    require(
        (report.get("status") == "succeeded") == (process.get("actual_exit_code") == 0),
        "Native success/exit disagreement",
    )
    validate_report_interval(process, report, required=True)
    validate_replay_settings(request, report)
    if before_first_step:
        check_unstarted_body(report, bundle["definition"], request["repeat_count"])
        return report
    steps = report.get("steps", [])
    cleanup = [step for step in steps if step.get("stage") == "cleanup"]
    if require_cleanup or cleanup or bundle["definition"].get("cleanup_steps"):
        require(
            cleanup
            and (
                cleanup_failure
                or (
                    any(step.get("status") == "passed" for step in cleanup)
                    and all(step.get("status") in ("passed", "skipped") for step in cleanup)
                )
            ),
            "Native cleanup body did not pass",
        )
    if report["status"] == "succeeded":
        main = [step for step in steps if step.get("stage") == "main"]
        require(
            main and all(step.get("status") == "passed" for step in main),
            "Native main body did not pass",
        )
        for iteration in range(1, request["repeat_count"] + 1):
            for stage, field in (
                ("setup", "setup_steps"),
                ("main", "steps"),
                ("cleanup", "cleanup_steps"),
            ):
                definition = bundle["definition"].get(field, [])
                observed = [
                    step
                    for step in steps
                    if step.get("stage") == stage and step.get("iteration") == iteration
                ]
                require(len(observed) == len(definition), "Native repeated body step count differs")
                require(
                    [step.get("step_index") for step in observed] == list(range(len(definition))),
                    "Native repeated body step indices differ",
                )
                require(
                    all(step.get("status") == "passed" for step in observed),
                    "Native repeated body did not pass",
                )
                for authored, actual in zip(definition, observed):
                    require(
                        authored.get("action") == actual.get("action")
                        and authored.get("name") == actual.get("name"),
                        "Native repeated body differs from its frozen definition",
                    )
        require(
            any(step.get("action") == "wait_state" for step in main),
            "Readonly state-provider body was not observed",
        )
    return report


def check_preflight(directory: Path, bundle: dict, process: dict) -> None:
    """A parsed wrong-build request receives an attributed, wholly skipped native report."""
    request = read_request(directory, process)
    check_request_scenario(request, bundle)
    report = read_json(directory / "run.json")
    require(request.get("build_id") != bundle.get("build_id"), "Wrong-build request did not differ")
    require(
        report.get("job_id") == request.get("job_id")
        and report.get("scenario") == bundle.get("definition")
        and report.get("repeat_count") == request.get("repeat_count")
        and report.get("timeout_seconds") == request.get("timeout_seconds"),
        "Preflight report attribution differs",
    )
    require(
        report.get("status") == "failed"
        and report.get("exit_code") == 2
        and report.get("failure", {}).get("code") == "player_preflight_failed"
        and report.get("execution_environment") == "player"
        and report.get("player_schema_version") == 2,
        "Wrong-build native preflight failure is missing",
    )
    require_published(report)
    require(
        report.get("finalization_state") == "completed"
        and report.get("runner_resources_released") is True,
        "Preflight report did not finalize naturally",
    )
    require(
        process["actual_exit_code"] == 2
        and not process["forced_termination"]
        and not process["progress_observations"],
        "Preflight started a main loop or did not exit naturally",
    )
    require(
        process["started_unix_ms"]
        <= report.get("started_unix_ms", 0)
        <= report.get("finished_unix_ms", 0)
        <= process["finished_unix_ms"],
        "Preflight report lifetime is stale",
    )
    for key in (
        "build_id",
        "build_source_revision",
        "definition_hash",
        "payload_hash",
        "unity_version",
        "package_version",
    ):
        require(
            report.get("reproduction", {}).get(key) == bundle.get(key),
            "Preflight embedded identity mismatch: " + key,
        )
    require(
        report.get("reproduction", {}).get("source_revision") == request.get("source_revision"),
        "Preflight caller label differs",
    )
    steps = report.get("steps")
    expected_steps = (
        sum(
            len(bundle["definition"].get(field, []))
            for field in ("setup_steps", "steps", "cleanup_steps")
        )
        * request["repeat_count"]
    )
    require(
        isinstance(steps, list)
        and len(steps) == expected_steps
        and all(step.get("status") == "skipped" for step in steps),
        "Wrong-build preflight executed scenario steps",
    )


def check_startup_progress_failure(directory: Path, bundle: dict, process: dict) -> None:
    """Require real CLI admission of a naturally failed, wholly unattempted native startup."""
    children = list((directory / "cli-output").iterdir())
    require(len(children) == 1 and children[0].is_dir(), "Startup case requires one native child")
    child = children[0]
    native = read_json(child / "process.json", 65536)
    request = read_request(child, native)
    check_request_scenario(request, bundle)
    report = read_json(child / "run.json")
    diagnostics = read_json(child / "diagnostics.json", 65536)
    check_recorded_progress(child, request, native, diagnostics, incomplete=True)
    output = json.loads((directory / "process.log").read_text(encoding="utf-8"))
    require(
        process["actual_exit_code"] == 1
        and not process["forced_termination"]
        and output.get("success") is False
        and output.get("data") == report
        and diagnostics.get("cleanup_state") == "native_finalized"
        and diagnostics.get("failure_code") is None,
        "Real CLI rejected or changed the native startup failure",
    )
    require(
        native.get("actual_exit_code") == report.get("exit_code") == 2
        and native.get("process_ended") is True
        and not native.get("forced_termination")
        and not native.get("progress_observations")
        and diagnostics.get("last_progress") is None,
        "Startup failure did not exit naturally before the main loop",
    )
    require(
        report.get("job_id") == request.get("job_id") == child.name
        and report.get("scenario") == bundle.get("definition")
        and report.get("repeat_count") == request.get("repeat_count") == 3
        and report.get("timeout_seconds") == request.get("timeout_seconds")
        and report.get("status") == "failed"
        and report.get("phase") == "finished"
        and report.get("finalization_state") == "completed"
        and report.get("runner_resources_released") is True,
        "Startup failure identity or finalization differs",
    )
    for key in ("build_id", "build_source_revision", "payload_hash", "definition_hash"):
        require(
            request.get(key) == bundle.get(key)
            and report.get("reproduction", {}).get(key) == bundle.get(key),
            "Startup failure build identity differs: " + key,
        )
    require(
        native["started_unix_ms"]
        <= report.get("started_unix_ms", 0)
        <= report.get("finished_unix_ms", 0)
        <= native["finished_unix_ms"],
        "Startup failure report lifetime is stale",
    )
    check_unstarted_body(report, bundle["definition"], request["repeat_count"])
    error, progress_error = report.get("error"), report.get("progress_error")
    require(
        isinstance(error, str)
        and "progress.json.tmp" in error
        and isinstance(progress_error, str)
        and error in progress_error
        and report.get("report_error") == progress_error
        and report.get("failure", {}).get("code") == "player_progress_failed"
        and report.get("failure", {}).get("message") == progress_error,
        "Original initialization write error was lost",
    )
    junit = ElementTree.parse(child / "junit.xml").getroot()
    require(
        any(error in (failure.text or "") for failure in junit.iter("failure")),
        "JUnit did not retain the original initialization error",
    )

"""Execute one bounded profile and retain independent, fail-closed regression decisions."""

from collections.abc import Callable
from functools import cache
from hashlib import sha256
import json
from pathlib import Path
from typing import Literal

from pydantic import BaseModel, ConfigDict, Field, JsonValue

from cli.utils.play_scenario_analysis_io import read_bytes, safe_local_path, write_new
from cli.utils.play_scenario_flakiness import analyze_flakiness
from cli.utils.play_scenario_html import export_html
from cli.utils.play_scenario_html_assets import IMAGE_LIMIT
from cli.utils.play_scenario_player import PlayerLaunchError, PlayerRunOptions, run_player
from cli.utils.play_scenario_player_session import PlayerSessionOptions, run_player_session
from cli.utils.play_scenario_regression_profile import load_profile, profile_path
from cli.utils.play_scenario_reports import replay_context, write_player_artifacts
from cli.utils.play_scenario_soak_baselines import read_registry, validate_entry
from cli.utils.play_scenario_soak_budget import check_soak_budget
from cli.utils.play_scenario_soak_compare_evidence import SavedSoak, read_saved_soak
from cli.utils.play_scenario_soak_budget_policy import parse_budget_policy
from cli.utils.play_scenario_soak_reports import run_player_soak, soak_report_digest
from cli.utils.play_scenario_visual_compare import compare_visual, load_visual_policy
from unity_mcp_evidence.play_scenario_report_json import REPORT_LIMIT
from cli.utils.play_scenario_visual_reports import pair_visual_reports


class RegressionGate(BaseModel):
    model_config = ConfigDict(frozen=True)
    name: str
    status: Literal["passed", "failed", "unavailable"]
    detail: dict[str, JsonValue] = Field(default_factory=dict)


class RegressionResult(BaseModel):
    model_config = ConfigDict(frozen=True)
    schema_version: Literal[1] = 1
    name: str
    profile: dict[str, JsonValue]
    execution_directory: str | None
    execution_exit_code: int | None
    exit_code: Literal[0, 1, 2, 130]
    gates: list[RegressionGate]


def _gate(name: str, operation: Callable[[], dict[str, JsonValue]]) -> RegressionGate:
    """Evidence exceptions are unavailable decisions, never successful comparisons."""
    try:
        detail = operation()
        status = detail.get("status")
        verdict: Literal["passed", "failed", "unavailable"] = "unavailable"
        if status in ("within_budget", "analyzed", "exported", "same"):
            verdict = "passed"
        elif status in ("budget_exceeded", "exceeded", "failed", "changed"):
            verdict = "failed"
        return RegressionGate(name=name, status=verdict, detail=detail)
    except (OSError, ValueError, RuntimeError, RecursionError) as exc:
        return RegressionGate(name=name, status="unavailable", detail={"error": str(exc)[:2048]})


def run_regression(source: Path, output: Path) -> RegressionResult:
    """Run one verified build; never select a new baseline or overwrite prior evidence."""
    source = safe_local_path(source)
    profile = load_profile(source)
    execution = profile.execution
    build = profile_path(source, execution.build_directory)
    output = safe_local_path(output)
    if output.is_relative_to(build):
        raise ValueError("Regression output must remain outside the immutable Player build")
    output.mkdir(parents=True, exist_ok=False)
    write_new(
        output / "profile.json",
        profile.model_dump_json(indent=2, exclude_unset=True).encode("utf-8"),
    )
    gates: list[RegressionGate] = []
    directory = None
    native_exit = None
    native_report = None
    session_summary = None
    admitted_baseline = None
    admitted_policy = None
    soak_summary = None
    soak_digest = None
    replay_detail = {}
    selected = None
    visual_policies = []
    visual_references: list[str] = []
    try:
        if profile.baseline:
            registry = read_registry(profile_path(source, profile.baseline.registry))
            pinned = {pin.name for pin in registry.pins}
            selected = next(
                (entry for entry in registry.entries if entry.name == profile.baseline.name), None
            )
            if selected is None or selected.name not in pinned:
                raise ValueError("The explicitly named regression baseline must be pinned")
            admitted_baseline = validate_entry(selected)
            policy = profile_path(source, profile.baseline.policy)
            frozen_policy = output / "budget-policy.json"
            encoded_policy = read_bytes(policy, 65536)
            admitted_policy = parse_budget_policy(encoded_policy)
            write_new(frozen_policy, encoded_policy)
        for index, visual in enumerate(profile.visual_checks):
            policy = load_visual_policy(profile_path(source, visual.policy))
            # Admit the reference screenshot before launching, and bind its bytes again at use.
            baseline = profile_path(source, visual.baseline_report)
            baseline_bytes = read_bytes(baseline, REPORT_LIMIT)
            reference = pair_visual_reports(
                (baseline, baseline),
                visual.checkpoint,
                policy,
                baseline_bytes=baseline_bytes,
                reference_only=True,
            )
            visual_references.append(sha256(baseline_bytes).hexdigest())
            del baseline_bytes
            compare_visual(reference, policy)
            visual_policies.append(policy)
            write_new(output / f"visual-policy-{index}.json", policy.model_dump_json().encode())
        options = PlayerRunOptions(
            build_directory=build,
            output_directory=output / "execution",
            repeat_count=execution.repeat_count,
            timeout_seconds=execution.timeout_seconds,
            cleanup_wait_seconds=execution.cleanup_wait_seconds,
            expected_build_revision=execution.expected_build_revision,
            expected_build_id=execution.expected_build_id,
            require_verified_payload=True,
            soak=execution.soak,
            graphical=execution.graphical,
        )
        match execution.kind:
            case "run":
                outcome = run_player(options)
                native_report = outcome.report
                replay_detail = replay_context(
                    native_report.get("steps", []), native_report.get("failure")
                )
                directory, native_exit = outcome.directory, outcome.exit_code
                write_player_artifacts(outcome.report, directory, outcome.client_error)
            case "soak":
                soak = run_player_soak(options)
                directory, native_exit = soak.directory, soak.exit_code
                soak_summary = soak.summary
                soak_digest = soak.report_sha256
            case "session":
                session_summary, directory, native_exit = run_player_session(
                    PlayerSessionOptions(
                        build_directory=build,
                        output_directory=output / "execution",
                        mode=execution.session_mode,
                        iterations=execution.iterations,
                        batch_size=execution.batch_size,
                        max_runtime_seconds=execution.max_runtime_seconds,
                        timeout_seconds=execution.timeout_seconds,
                        cleanup_wait_seconds=execution.cleanup_wait_seconds,
                        failure_policy=execution.failure_policy,
                        retain_reports=execution.retain_reports,
                        expected_build_revision=execution.expected_build_revision,
                        expected_build_id=execution.expected_build_id,
                        graphical=execution.graphical,
                    )
                )
        gates.append(
            RegressionGate(
                name="execution",
                status="passed" if native_exit == 0 else "failed",
                detail={"exit_code": native_exit, "directory": str(directory), **replay_detail},
            )
        )
    except (OSError, ValueError, RuntimeError, RecursionError) as exc:
        gates.append(
            RegressionGate(
                name="execution",
                status="failed" if native_exit not in (None, 0) else "unavailable",
                detail={"error": str(exc)[:2048], "exit_code": native_exit, **replay_detail},
            )
        )

    @cache
    def admitted_soak() -> SavedSoak:
        if directory is None or soak_summary is None or soak_summary.evidence_state != "complete":
            raise ValueError("Soak evidence is incomplete")
        saved = read_saved_soak(directory)
        if saved.client != soak_summary or soak_report_digest(saved.report) != soak_digest:
            raise ValueError("Saved soak does not match the launched Player evidence")
        return saved

    def budget_check() -> dict[str, JsonValue]:
        if (
            selected is None
            or admitted_baseline is None
            or admitted_policy is None
            or directory is None
        ):
            raise ValueError("No admitted pinned baseline and execution evidence")
        result = check_soak_budget(admitted_baseline, admitted_soak(), admitted_policy)
        validate_entry(selected)
        if (
            sha256(read_bytes(output / "budget-policy.json", 65536)).hexdigest()
            != admitted_policy.digest
        ):
            raise ValueError("Frozen budget policy changed during execution")
        # Dataclass budget results retain tuples; the gate envelope stores their JSON form.
        detail = json.loads(json.dumps(result.to_dict(), allow_nan=False))
        return {
            **detail,
            "baseline_name": selected.name,
            "baseline_evidence_sha256": selected.evidence_sha256,
        }

    if profile.baseline:
        gates.append(_gate("soak-budget", budget_check))
    for index, visual in enumerate(profile.visual_checks):

        def visual_check(index=index, visual=visual) -> dict[str, JsonValue]:
            if directory is None or index >= len(visual_policies):
                raise ValueError("No admitted visual policy or execution evidence")
            baseline = profile_path(source, visual.baseline_report)
            baseline_bytes = read_bytes(baseline, REPORT_LIMIT)
            if sha256(baseline_bytes).hexdigest() != visual_references[index]:
                raise ValueError("Visual reference report changed during execution")
            pair = pair_visual_reports(
                (baseline, directory / "run.json"),
                visual.checkpoint,
                visual_policies[index],
                baseline_bytes=baseline_bytes,
                candidate_evidence=native_report,
            )
            policy = visual_policies[index]
            destination = output / f"visual-{index}"
            result = compare_visual(pair, policy, destination).to_dict()
            result["checkpoint"] = visual.checkpoint.model_dump(mode="json")
            result["job_id"] = native_report.get("job_id")
            for artifact in result["artifacts"]:
                artifact["path"] = Path(artifact["path"]).relative_to(output).as_posix()
            for role, path, digest in (
                ("baseline", pair.baseline, pair.baseline_sha256),
                ("candidate", pair.candidate, pair.candidate_sha256),
            ):
                artifact = {
                    "name": role,
                    "sha256": digest,
                    "width": policy.width,
                    "height": policy.height,
                }
                if path.stat().st_size <= IMAGE_LIMIT:
                    content = read_bytes(path, IMAGE_LIMIT)
                    if sha256(content).hexdigest() != digest:
                        raise ValueError("Checkpoint PNG changed after pixel comparison")
                    copy = write_new(destination / f"{role}.png", content)
                    artifact["path"] = copy.relative_to(output).as_posix()
                else:
                    artifact["omitted"] = "portable image byte limit"
                result["artifacts"].append(artifact)
            return result

        gates.append(_gate(f"visual-{index}", visual_check))
    for index, ui in enumerate(profile.ui_checks):

        def ui_check(ui=ui) -> dict[str, JsonValue]:
            from cli.utils.play_scenario_ui import compare_ui_snapshots, UiComparisonPolicy

            return compare_ui_snapshots(
                profile_path(source, ui.baseline),
                profile_path(source, ui.candidate),
                UiComparisonPolicy(
                    geometry_tolerance=ui.geometry_tolerance, require_occlusion=ui.require_occlusion
                ),
            )

        gates.append(_gate(f"saved-ui-{index}", ui_check))
    if profile.analyze:

        def analysis() -> dict[str, JsonValue]:
            if directory is None:
                raise ValueError("No execution evidence available to analyze")
            if execution.kind == "run":
                if native_report is None:
                    raise ValueError("No admitted Player run report")
                report_path = directory / "run.json"
                return analyze_flakiness(
                    (report_path,), admitted={report_path: native_report}
                ).to_dict()
            from cli.utils.play_scenario_history import analyze_history

            filename = "session.json" if execution.kind == "session" else "client-soak.json"
            if execution.kind == "soak" and soak_digest is None:
                raise ValueError("No admitted Player soak report")
            return analyze_history(
                (directory / filename,),
                expected_client=soak_summary,
                expected_session=session_summary,
                expected_report_sha256=soak_digest,
            ).to_dict()

        gates.append(_gate("analysis", analysis))
    if directory is not None and execution.kind != "session":

        def native_html() -> dict[str, JsonValue]:
            if execution.kind == "run":
                if native_report is None:
                    raise ValueError("No admitted Player run report")
                return export_html(
                    directory / "run.json", output / "execution.html", admitted_report=native_report
                )
            if soak_summary is None or soak_summary.evidence_state != "complete":
                raise ValueError("Soak evidence is incomplete")
            if soak_summary.status != "succeeded" or native_exit != 0:
                raise ValueError(
                    f"Full soak metrics unavailable for {soak_summary.status} execution"
                )
            result = export_html(
                directory, output / "execution.html", admitted_soak=admitted_soak()
            )
            return {**result, "metric_scope": "full soak journal"}

        gates.append(_gate("native-report", native_html))
    code = (
        130
        if native_exit == 130
        else (
            1
            if any(gate.status == "failed" for gate in gates)
            else 2
            if any(gate.status == "unavailable" for gate in gates)
            else 0
        )
    )
    result = RegressionResult(
        name=profile.name,
        profile=profile.model_dump(mode="json", exclude_unset=True),
        execution_directory=str(directory) if directory else None,
        execution_exit_code=native_exit,
        exit_code=code,
        gates=gates,
    )
    from cli.utils.play_scenario_regression_report import write_regression_reports

    write_regression_reports(output, result)
    return result

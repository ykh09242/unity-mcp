"""CLI commands for saved Unity-owned Play Mode scenarios."""

from models.play_scenario_limits import DEFINITION_BYTES, MAX_REPEATS

from pathlib import Path
from typing import BinaryIO
from uuid import uuid4

import click
from cli.commands.play_scenario_analysis import register_analysis_commands
from cli.commands.play_scenario_baselines import register_baseline_commands
from cli.commands.play_scenario_pointer import register_pointer_commands
from cli.commands.play_scenario_reporting import register_reporting_commands
from cli.commands.play_scenario_regression import register_regression_commands
from cli.commands.play_scenario_ui import register_ui_commands
from cli.utils.config import get_config
from cli.utils.connection import handle_unity_errors, run_command
from cli.utils.instance_inventory import pin_wait_editor
from cli.utils.output import format_output
from core.authored_json import authored_json_bytes
from models.play_scenarios import PlayScenario, PlayScenarioCommand, PlayScenarioSuite
from cli.utils.play_scenario_reports import (
    normalize_suite_report,
    write_suite_artifacts,
    write_player_artifacts,
)
from cli.utils.play_scenario_artifact_io import preflight_report_output
from cli.utils.play_scenario_player import PlayerLaunchError, PlayerRunOptions, run_player
from cli.utils.play_scenario_player_payload import PlayerPayloadError
from cli.utils.play_scenario_player_session import PlayerSessionOptions, run_player_session
from cli.utils.play_scenario_soak import SoakRequest
from cli.utils.play_scenario_soak_reports import run_player_soak
from cli.utils.play_scenario_soak_compare import SoakComparisonError, compare_soak_metrics
from cli.utils.play_scenario_soak_budget import check_soak_budget
from cli.utils.play_scenario_suite import wait_for_suite
from pydantic import JsonValue, ValidationError
from cli.utils.play_scenario_query_compare import (
    MAX_COUNT,
    MAX_STEPS,
    QueryComparisonError,
    compare_reports,
    read_report,
)


def _dispatch(**arguments) -> None:
    """Validate locally before one REST command, preserving structured Unity output."""
    try:
        command = PlayScenarioCommand.model_validate(arguments)
    except ValidationError as exc:
        raise click.UsageError(str(exc)) from exc
    config = get_config()
    result = run_command("manage_play_scenario", command.wire_parameters(), config)
    data = result.get("data")
    if command.action == "suite_status" and command.job_id is None:
        try:
            if not isinstance(data, dict):
                raise ValueError("Suite response has no report")
            data = normalize_suite_report(data)
        except ValueError as exc:
            click.echo(
                format_output(
                    {"success": False, "error": "invalid_suite_report", "message": str(exc)[:1000]},
                    config.format,
                )
            )
            raise click.exceptions.Exit(1) from exc
        click.echo(format_output({**result, "data": data}, config.format))
        if (
            data.get("status") not in ("running", "succeeded")
            or data.get("report_error")
            or data.get("client_error")
            or data.get("artifact_error")
        ):
            raise click.exceptions.Exit(1)
        return
    click.echo(format_output(result, config.format))
    # Native queries and idempotent run retries succeed even when the reported job failed.
    if command.action in {"run", "status", "suite_status"} and isinstance(data, dict):
        if data.get("status") in ("failed", "timed_out", "cancelled") or data.get("report_error"):
            raise click.exceptions.Exit(1)


@click.group("play-scenario")
def play_scenario():
    """Save and run repeatable Play Mode scenarios; status never waits or polls."""


register_baseline_commands(play_scenario)
register_analysis_commands(play_scenario)
register_pointer_commands(play_scenario)
register_reporting_commands(play_scenario)
register_regression_commands(play_scenario)
register_ui_commands(play_scenario)


@play_scenario.command("compare-queries")
@click.argument("baseline", type=str)
@click.argument("candidate", type=str)
@click.option("--max-target-searches-increase", type=click.IntRange(0, MAX_COUNT), required=True)
@click.option("--max-hierarchy-visits-increase", type=click.IntRange(0, MAX_COUNT), required=True)
@click.option(
    "--step-details-limit",
    type=click.IntRange(1, MAX_STEPS),
    default=None,
    help="Include up to N steps in execution order after validating all recorded step counts.",
)
def compare_queries(
    baseline: str,
    candidate: str,
    max_target_searches_increase: int,
    max_hierarchy_visits_increase: int,
    step_details_limit: int | None,
):
    """Compare two saved native reports offline; exit 0 within limits, 1 exceeded, 2 invalid."""
    try:
        result = compare_reports(
            read_report(Path(baseline), "baseline"),
            read_report(Path(candidate), "candidate"),
            max_target_searches_increase=max_target_searches_increase,
            max_hierarchy_visits_increase=max_hierarchy_visits_increase,
            step_details_limit=step_details_limit,
        )
        exit_code = 0 if result["status"] == "within_budget" else 1
    except QueryComparisonError as exc:
        result = {"schema_version": 1, "status": "not_comparable", "error": str(exc)}
        exit_code = 2
    output_format = get_config().format
    details = result.get("step_details") if output_format != "json" else None
    if details is not None:
        result = {key: value for key, value in result.items() if key != "step_details"}
    if output_format == "table" and "queries" in result:
        click.echo(
            format_output({key: value for key, value in result.items() if key != "queries"}, "text")
        )
        click.echo(
            format_output(
                [{"metric": name, **values} for name, values in result["queries"].items()], "table"
            )
        )
    else:
        click.echo(format_output(result, output_format))
    if details is not None:
        click.echo("\nstep_details:")
        click.echo(format_output({key: value for key, value in details.items() if key != "rows"}))
        # The generic list formatter drops counters and truncates named rows.
        for row in details["rows"]:
            click.echo()
            if output_format == "table":
                click.echo(
                    format_output({key: value for key, value in row.items() if key != "queries"})
                )
                click.echo(
                    format_output(
                        [{"metric": name, **values} for name, values in row["queries"].items()],
                        "table",
                    )
                )
            else:
                click.echo(format_output(row))
    raise click.exceptions.Exit(exit_code)


@play_scenario.command("compare-soak-metrics")
@click.argument("baseline_directory", type=click.Path(file_okay=False, path_type=Path))
@click.argument("candidate_directory", type=click.Path(file_okay=False, path_type=Path))
def compare_saved_soak_metrics(baseline_directory: Path, candidate_directory: Path) -> None:
    """Compare complete saved soak diagnostics offline; 0 computed, 2 insufficient/invalid.

    Managed bytes, allocated bytes and object counts use aligned post-warmup samples.
    Growth does not establish a leak. No Player is launched and no files are changed.
    """
    try:
        comparison = compare_soak_metrics(baseline_directory, candidate_directory)
        result = comparison.to_dict()
        exit_code = 0 if comparison.status == "compared" else 2
    except SoakComparisonError as exc:
        result = {
            "schema_version": 1,
            "status": "not_comparable",
            "diagnostic_only": True,
            "error": str(exc),
        }
        exit_code = 2
    output_format = get_config().format
    if output_format == "json" or "metrics" not in result:
        click.echo(format_output(result, output_format))
    else:
        click.echo(
            format_output(
                {
                    "status": result["status"],
                    "diagnostic_only": True,
                    "environment_unverified": result["environment_unverified"],
                    "interpretation": result["interpretation"],
                },
                "text",
            )
        )
        rows = [
            {
                "metric": metric["metric"],
                "state": metric["state"],
                "paired_samples": metric["paired_samples"],
                "baseline_slope": metric["baseline"]["slope_per_iteration"],
                "candidate_slope": metric["candidate"]["slope_per_iteration"],
                "slope_delta": metric["slope_delta"],
                "baseline_net_change": metric["baseline"]["net_change"],
                "candidate_net_change": metric["candidate"]["net_change"],
                "net_change_delta": metric["net_change_delta"],
                "segments": metric["segment_count"],
            }
            for metric in result["metrics"]
        ]
        if output_format == "table":
            click.echo(format_output(rows, output_format))
        else:
            for row in rows:
                click.echo()
                click.echo(format_output(row, output_format))
    raise click.exceptions.Exit(exit_code)


@play_scenario.command("check-soak-budget")
@click.argument("baseline_directory", type=click.Path(file_okay=False, path_type=Path))
@click.argument("candidate_directory", type=click.Path(file_okay=False, path_type=Path))
@click.option(
    "--policy", "policy_path", required=True, type=click.Path(dir_okay=False, path_type=Path)
)
def check_saved_soak_budget(
    baseline_directory: Path, candidate_directory: Path, policy_path: Path
) -> None:
    """Gate saved soak regression limits offline: 0 within, 1 exceeded, 2 not comparable.

    Requires complete successful evidence and known matching desktop Player environments.
    The explicit JSON policy selects metrics and limits. Growth does not establish a leak.
    """
    try:
        budget = check_soak_budget(baseline_directory, candidate_directory, policy_path)
        result = budget.to_dict()
        exit_code = {"within_budget": 0, "budget_exceeded": 1, "not_comparable": 2}[budget.status]
    except SoakComparisonError as exc:
        result = {
            "schema_version": 1,
            "status": "not_comparable",
            "leak_verdict": False,
            "error": str(exc),
        }
        exit_code = 2
    output_format = get_config().format
    if output_format == "json" or "metrics" not in result:
        click.echo(format_output(result, output_format))
    else:
        click.echo(
            format_output(
                {
                    "status": result["status"],
                    "leak_verdict": False,
                    "interpretation": result["interpretation"],
                },
                "text",
            )
        )
        for metric in result["metrics"]:
            click.echo()
            click.echo(format_output(metric, "text"))
    raise click.exceptions.Exit(exit_code)


@play_scenario.command("save")
@click.argument("definition", type=click.File("rb"))
@handle_unity_errors
def save(definition: BinaryIO):
    """Save a whole scenario from a UTF-8 JSON file (or - for stdin)."""
    raw = definition.read(DEFINITION_BYTES + 1)
    if len(raw) > DEFINITION_BYTES:
        raise click.BadParameter("Scenario definition exceeds 1 MiB", param_hint="definition")
    try:
        scenario = PlayScenario.model_validate_json(authored_json_bytes(raw))
    except ValidationError as exc:
        raise click.BadParameter(str(exc), param_hint="definition") from exc
    _dispatch(action="save", scenario=scenario)


@play_scenario.command("get")
@click.argument("name")
@handle_unity_errors
def get(name: str):
    """Get a saved scenario definition."""
    _dispatch(action="get", name=name)


@play_scenario.command("list")
@handle_unity_errors
def list_scenarios():
    """List saved scenario definitions."""
    _dispatch(action="list")


@play_scenario.command("delete")
@click.argument("name")
@handle_unity_errors
def delete(name: str):
    """Delete a saved scenario definition."""
    _dispatch(action="delete", name=name)


@play_scenario.command("run")
@click.argument("name")
@click.option("--job-id", default=None, help="Optional 32-character lowercase hex request key.")
@click.option("--repeat-count", type=click.IntRange(1, MAX_REPEATS), default=1, show_default=True)
@click.option("--timeout-seconds", type=click.IntRange(1, 86400), default=300, show_default=True)
@click.option(
    "--source-revision", default=None, help="Optional caller-provided reproduction label."
)
@handle_unity_errors
def run(
    name: str,
    job_id: str | None,
    repeat_count: int,
    timeout_seconds: int,
    source_revision: str | None,
):
    """Start once and return immediately; use status for later observations.

    An idempotent retry reporting an unsuccessful terminal job exits with code 1.
    """
    _dispatch(
        action="run",
        name=name,
        job_id=job_id,
        repeat_count=repeat_count,
        timeout_seconds=timeout_seconds,
        source_revision=source_revision,
    )


@play_scenario.command("status")
@click.argument("job_id")
@handle_unity_errors
def status(job_id: str):
    """Read the job report once, including step status and bounded failure logs.

    Failed, timed_out and cancelled jobs exit with code 1.
    """
    _dispatch(action="status", job_id=job_id)


@play_scenario.command("cancel")
@click.argument("job_id")
@handle_unity_errors
def cancel(job_id: str):
    """Request cancellation; a processed request succeeds regardless of the job's outcome.

    An in-flight native scene load cannot be cancelled.
    """
    _dispatch(action="cancel", job_id=job_id)


@play_scenario.command("reports")
@click.option("--name", default=None, help="Optional saved scenario name filter.")
@click.option("--page-size", type=click.IntRange(1, 20), help="List a page of compact job IDs.")
@click.option("--offset", type=click.IntRange(0, 20), help="Start a summary page at next_offset.")
@handle_unity_errors
def reports(name: str | None, page_size: int | None, offset: int | None):
    """Read retained terminal reports once; history outcomes do not change query success."""
    _dispatch(action="reports", name=name, page_size=page_size, offset=offset)


@play_scenario.command("suite-save")
@click.argument("definition", type=click.File("rb"))
@handle_unity_errors
def suite_save(definition: BinaryIO) -> None:
    """Save a bounded native suite definition from UTF-8 JSON or stdin."""
    raw = definition.read(65537)
    if len(raw) > 65536:
        raise click.BadParameter("Suite definition exceeds 64 KiB", param_hint="definition")
    try:
        suite = PlayScenarioSuite.model_validate_json(authored_json_bytes(raw))
    except ValidationError as exc:
        raise click.BadParameter(str(exc), param_hint="definition") from exc
    _dispatch(action="suite_save", suite=suite)


@play_scenario.command("suite-get")
@click.argument("name")
@handle_unity_errors
def suite_get(name: str) -> None:
    """Get a saved native suite definition."""
    _dispatch(action="suite_get", name=name)


@play_scenario.command("suite-list")
@handle_unity_errors
def suite_list() -> None:
    """List saved native suite names."""
    _dispatch(action="suite_list")


@play_scenario.command("suite-delete")
@click.argument("name")
@handle_unity_errors
def suite_delete(name: str) -> None:
    """Delete a saved native suite definition."""
    _dispatch(action="suite_delete", name=name)


@play_scenario.command("suite-status")
@click.argument("suite_id")
@click.option("--job-id", default=None, help="Read the verified report for one retained child.")
@handle_unity_errors
def suite_status(suite_id: str, job_id: str | None) -> None:
    """Observe a suite or one of its completed children once."""
    _dispatch(action="suite_status", suite_id=suite_id, job_id=job_id)


@play_scenario.command("suite-cancel")
@click.argument("suite_id")
@handle_unity_errors
def suite_cancel(suite_id: str) -> None:
    """Request native cancellation once, including child cleanup."""
    _dispatch(action="suite_cancel", suite_id=suite_id)


@play_scenario.command("suite-reports")
@click.option("--name", default=None)
@click.option("--page-size", type=click.IntRange(1, 20), help="List a page of compact suite IDs.")
@click.option("--offset", type=click.IntRange(0, 20), help="Start a summary page at next_offset.")
@handle_unity_errors
def suite_reports(name: str | None, page_size: int | None, offset: int | None) -> None:
    """Query retained native suite reports once."""
    _dispatch(action="suite_reports", name=name, page_size=page_size, offset=offset)


@play_scenario.command("suite-run")
@click.argument("name")
@click.option("--suite-id", default=None, help="Optional 32-character lowercase hex request key.")
@click.option("--repeat-count", type=click.IntRange(1, MAX_REPEATS), default=1, show_default=True)
@click.option("--timeout-seconds", type=click.IntRange(1, 86400), default=300, show_default=True)
@click.option("--source-revision", default=None)
@click.option("--output-dir", type=click.Path(file_okay=False, path_type=Path), required=True)
@click.option(
    "--poll-interval-seconds", type=click.FloatRange(0.1, 10), default=0.5, show_default=True
)
@click.option(
    "--cleanup-wait-seconds", type=click.IntRange(1, 3600), default=1860, show_default=True
)
@handle_unity_errors
def suite_run(
    name: str,
    suite_id: str | None,
    repeat_count: int,
    timeout_seconds: int,
    source_revision: str | None,
    output_dir: Path,
    poll_interval_seconds: float,
    cleanup_wait_seconds: int,
) -> None:
    """Run one native suite, explicitly wait, and save suite.json plus junit.xml.

    Requires global --instance to pin every observation to the same Editor.
    Timeout or Ctrl+C requests cancellation once and observes bounded finalization.
    """
    config = get_config()
    if not config.unity_instance:
        raise click.UsageError("suite-run requires global --instance to select one Editor")
    try:
        command = PlayScenarioCommand(
            action="suite_run",
            name=name,
            suite_id=suite_id if suite_id is not None else uuid4().hex,
            repeat_count=repeat_count,
            timeout_seconds=timeout_seconds,
            source_revision=source_revision,
        )
    except ValidationError as exc:
        raise click.UsageError(str(exc)) from exc

    def request(parameters: dict[str, JsonValue], request_deadline: float) -> dict[str, JsonValue]:
        return run_command("manage_play_scenario", parameters, config, deadline=request_deadline)

    try:
        output_dir = preflight_report_output(output_dir, ("suite.json", "junit.xml"))
    except (OSError, ValueError) as exc:
        click.echo(
            format_output(
                {"success": False, "error": "report_output_invalid", "message": str(exc)},
                config.format,
            )
        )
        raise click.exceptions.Exit(1) from exc

    from cli.utils import play_scenario_suite

    clock = play_scenario_suite.monotonic
    deadline = clock() + timeout_seconds
    config = pin_wait_editor(config, deadline=deadline, clock=clock)
    report = wait_for_suite(
        request,
        command.wire_parameters(),
        deadline=deadline,
        timeout_seconds=timeout_seconds,
        cleanup_wait_seconds=cleanup_wait_seconds,
        poll_interval_seconds=poll_interval_seconds,
        request_timeout=config.timeout,
    )
    try:
        report = normalize_suite_report(report)
        write_suite_artifacts(report, output_dir)
    except (OSError, ValueError) as exc:
        report = {**report, "artifact_error": str(exc)}
        if report.get("status") == "succeeded":
            report["status"] = "failed"
        click.echo(
            format_output(
                {"success": False, "error": "report_persist_failed", "data": report}, config.format
            )
        )
        raise click.exceptions.Exit(1) from exc
    click.echo(format_output({"success": True, "data": report}, config.format))
    if report.get("status") != "succeeded":
        raise click.exceptions.Exit(1)


@play_scenario.command("player-run")
@click.argument("build_directory", type=click.Path(exists=True, file_okay=False, path_type=Path))
@click.option("--output-dir", type=click.Path(file_okay=False, path_type=Path), required=True)
@click.option("--repeat-count", type=click.IntRange(1, MAX_REPEATS), default=1, show_default=True)
@click.option("--timeout-seconds", type=click.IntRange(1, 86400), default=300, show_default=True)
@click.option("--source-revision", default=None)
@click.option(
    "--expected-build-revision", default=None, help="Require the frozen build label to match."
)
@click.option("--expected-build-id", default=None)
@click.option("--require-verified-payload", is_flag=True, help="Reject legacy unverified bundles.")
@click.option("--graphical", is_flag=True, help="Run with graphics for screenshot checkpoints.")
@click.option(
    "--cleanup-wait-seconds", type=click.IntRange(1, 3600), default=1860, show_default=True
)
def player_run(
    build_directory: Path,
    output_dir: Path,
    repeat_count: int,
    timeout_seconds: int,
    source_revision: str | None,
    cleanup_wait_seconds: int,
    expected_build_revision: str | None,
    expected_build_id: str | None,
    require_verified_payload: bool,
    graphical: bool,
) -> None:
    """Launch an explicit local Player bundle, wait, and export actual run.json plus JUnit.

    Each invocation owns a new output subdirectory. Timeout and Ctrl+C request cleanup
    once, then terminate only the owned process if its bounded cleanup wait expires.
    """
    try:
        outcome = run_player(
            PlayerRunOptions(
                build_directory=build_directory,
                output_directory=output_dir,
                repeat_count=repeat_count,
                timeout_seconds=timeout_seconds,
                source_revision=source_revision,
                cleanup_wait_seconds=cleanup_wait_seconds,
                expected_build_revision=expected_build_revision,
                expected_build_id=expected_build_id,
                require_verified_payload=require_verified_payload,
                graphical=graphical,
            )
        )
    except (PlayerLaunchError, PlayerPayloadError, OSError, ValueError) as exc:
        directory = exc.directory if isinstance(exc, PlayerLaunchError) else None
        exit_code = 1
        result = {
            "client_error": str(exc),
            "output_directory": str(directory) if directory is not None else None,
            "data": None,
        }
    else:
        exit_code = outcome.exit_code
        result = {
            "client_error": outcome.client_error,
            "output_directory": str(outcome.directory),
            "data": outcome.report,
        }
        try:
            write_player_artifacts(outcome.report, outcome.directory, outcome.client_error)
        except (PlayerLaunchError, PlayerPayloadError, OSError, ValueError) as exc:
            exit_code = exit_code or 1
            result["artifact_error"] = str(exc)

    result = {"success": exit_code == 0, "launcher_exit_code": exit_code, **result}
    if exit_code:
        native = result["data"] or {}
        result["error"] = (
            result["client_error"]
            or result.get("artifact_error")
            or native.get("report_error")
            or native.get("error")
            or f"Player scenario {native.get('status')}"
        )
    output_format = get_config().format
    # The standard success text view unwraps data, which would hide the launcher outcome.
    if output_format == "text" and not exit_code:
        click.echo(format_output({k: v for k, v in result.items() if k != "success"}, "text"))
    else:
        click.echo(format_output(result, output_format))
    if exit_code:
        raise click.exceptions.Exit(exit_code)


@play_scenario.command("player-soak")
@click.argument("build_directory", type=click.Path(exists=True, file_okay=False, path_type=Path))
@click.option("--output-dir", required=True, type=click.Path(file_okay=False, path_type=Path))
@click.option("--iterations", type=click.IntRange(2, 1000), default=100, show_default=True)
@click.option(
    "--max-runtime-seconds", type=click.IntRange(1, 86400), default=3600, show_default=True
)
@click.option("--timeout-seconds", type=click.IntRange(1, 86400), default=300, show_default=True)
@click.option("--failure-policy", type=click.Choice(["stop", "continue"]), default="stop")
@click.option("--retain-reports", type=click.IntRange(1, 64), default=4, show_default=True)
@click.option("--source-revision", default=None)
@click.option("--expected-build-revision", default=None)
@click.option("--expected-build-id", default=None)
@click.option(
    "--cleanup-wait-seconds", type=click.IntRange(1, 3600), default=1860, show_default=True
)
@click.option("--graphical", is_flag=True, help="Run with graphics for screenshot checkpoints.")
def player_soak(
    build_directory: Path,
    output_dir: Path,
    iterations: int,
    max_runtime_seconds: int,
    timeout_seconds: int,
    failure_policy: str,
    retain_reports: int,
    source_revision: str | None,
    expected_build_revision: str | None,
    expected_build_id: str | None,
    cleanup_wait_seconds: int,
    graphical: bool,
) -> None:
    """Execute bounded iterations in one verified native Player process and export evidence."""
    try:
        outcome = run_player_soak(
            PlayerRunOptions(
                build_directory=build_directory,
                output_directory=output_dir,
                timeout_seconds=timeout_seconds,
                source_revision=source_revision,
                expected_build_revision=expected_build_revision,
                expected_build_id=expected_build_id,
                cleanup_wait_seconds=cleanup_wait_seconds,
                require_verified_payload=True,
                graphical=graphical,
                soak=SoakRequest.model_validate(
                    {
                        "iterations": iterations,
                        "max_runtime_seconds": max_runtime_seconds,
                        "failure_policy": failure_policy,
                        "retain_reports": retain_reports,
                    }
                ),
            )
        )
    except (PlayerLaunchError, PlayerPayloadError, OSError, ValueError) as exc:
        raise click.ClickException(str(exc)) from exc
    click.echo(
        format_output(
            {"success": outcome.exit_code == 0, "data": outcome.summary.model_dump(mode="json")},
            get_config().format,
        )
    )
    if outcome.exit_code:
        raise click.exceptions.Exit(outcome.exit_code)


@play_scenario.command("player-session")
@click.argument("build_directory", type=click.Path(exists=True, file_okay=False, path_type=Path))
@click.option("--output-dir", type=click.Path(file_okay=False, path_type=Path), required=True)
@click.option(
    "--mode",
    type=click.Choice(["shared-batches", "fresh-process", "compare"]),
    default="shared-batches",
    show_default=True,
)
@click.option("--iterations", type=click.IntRange(1, 1000), default=100, show_default=True)
@click.option("--batch-size", type=click.IntRange(2, MAX_REPEATS), default=10, show_default=True)
@click.option(
    "--max-runtime-seconds", type=click.IntRange(1, 86400), default=3600, show_default=True
)
@click.option("--timeout-seconds", type=click.IntRange(1, 86400), default=300, show_default=True)
@click.option(
    "--cleanup-wait-seconds", type=click.IntRange(1, 3600), default=1860, show_default=True
)
@click.option("--interval-seconds", type=click.FloatRange(0, 60), default=0.5, show_default=True)
@click.option(
    "--failure-policy", type=click.Choice(["stop", "continue"]), default="stop", show_default=True
)
@click.option("--retain-reports", type=click.IntRange(1, 64), default=16, show_default=True)
@click.option("--source-revision", default=None)
@click.option(
    "--expected-build-revision", default=None, help="Require the frozen build label to match."
)
@click.option("--expected-build-id", default=None)
@click.option(
    "--graphical", is_flag=True, help="Run each child with graphics for screenshot checkpoints."
)
def player_session(build_directory: Path, output_dir: Path, **parameters: JsonValue) -> None:
    """Run bounded verified Player batches and stream outcomes with explicit process scope."""
    try:
        options = PlayerSessionOptions(
            build_directory=build_directory, output_directory=output_dir, **parameters
        )
        summary, _directory, exit_code = run_player_session(options)
    except (PlayerLaunchError, PlayerPayloadError, OSError, ValueError) as exc:
        raise click.ClickException(str(exc)) from exc
    click.echo(format_output({"success": exit_code == 0, "data": summary}, get_config().format))
    if exit_code:
        raise click.exceptions.Exit(exit_code)


@play_scenario.command("player-session-recover")
@click.argument("session_directory", type=click.Path(exists=True, file_okay=False, path_type=Path))
@click.option("--output-dir", required=True, type=click.Path(file_okay=False, path_type=Path))
def player_session_recover(session_directory: Path, output_dir: Path) -> None:
    """Recover an incomplete evidence snapshot without replaying or modifying the source session."""
    from cli.utils.play_scenario_session_recovery import recover_player_session

    try:
        summary, _directory, exit_code = recover_player_session(session_directory, output_dir)
    except (PlayerLaunchError, OSError, ValueError) as exc:
        raise click.ClickException(str(exc)) from exc
    click.echo(format_output({"success": exit_code == 0, "data": summary}, get_config().format))
    if exit_code:
        raise click.exceptions.Exit(exit_code)


@play_scenario.command("player-suite-build")
@click.argument("name")
@click.option("--output-dir", required=True, type=click.Path(file_okay=False, path_type=Path))
@click.option(
    "--target",
    type=click.Choice(["windows64", "linux64", "macos"]),
    default="windows64",
    show_default=True,
)
@click.option("--backend", type=click.Choice(["mono", "il2cpp"]), default="mono", show_default=True)
@click.option("--failure-policy", type=click.Choice(["stop", "continue"]), default=None)
@click.option(
    "--isolation", type=click.Choice(["fresh-process"]), default="fresh-process", show_default=True
)
@click.option("--source-revision", default=None)
@handle_unity_errors
def player_suite_build(
    name: str,
    output_dir: Path,
    target: str,
    backend: str,
    failure_policy: str | None,
    isolation: str,
    source_revision: str | None,
) -> None:
    """Freeze a saved suite and build its scene union once in the selected Editor.

    Explicit build/import/compile cost applies. Every later child runs in a fresh process.
    """
    from cli.utils.play_scenario_player_suite import PlayerSuiteBuildRequest

    try:
        command = PlayerSuiteBuildRequest(
            name=name,
            output_directory=str(output_dir.resolve()),
            build_target=target,
            scripting_backend=backend,
            failure_policy=failure_policy,
            isolation=isolation,
            source_revision=source_revision,
        )
    except ValidationError as error:
        raise click.UsageError(str(error)) from error
    result = run_command(
        "manage_play_scenario", command.model_dump(mode="json", exclude_none=True), get_config()
    )
    click.echo(format_output(result, get_config().format))
    if result.get("success") is not True:
        raise click.exceptions.Exit(1)


@play_scenario.command("player-suite-run")
@click.argument("build_directory", type=click.Path(exists=True, file_okay=False, path_type=Path))
@click.option("--output-dir", required=True, type=click.Path(file_okay=False, path_type=Path))
@click.option("--failure-policy", type=click.Choice(["stop", "continue"]), default=None)
@click.option(
    "--isolation", type=click.Choice(["fresh-process"]), default="fresh-process", show_default=True
)
@click.option("--timeout-seconds", type=click.IntRange(1, 86400), default=300, show_default=True)
@click.option(
    "--max-runtime-seconds", type=click.IntRange(1, 86400), default=3600, show_default=True
)
@click.option(
    "--cleanup-wait-seconds", type=click.IntRange(1, 3600), default=1860, show_default=True
)
@click.option("--source-revision", default=None)
@click.option("--expected-build-revision", default=None)
@click.option("--expected-build-id", default=None)
@click.option("--graphical", is_flag=True)
def player_suite_run(build_directory: Path, output_dir: Path, **parameters: JsonValue) -> None:
    """Run all frozen children from one verified build, with child and suite JUnit.

    Fresh processes isolate each child's static state. Ctrl+C cancels the current owned
    child through its normal bounded cleanup protocol and skips the remaining children.
    """
    from cli.utils.play_scenario_player_suite import PlayerSuiteOptions, run_player_suite

    try:
        outcome = run_player_suite(
            PlayerSuiteOptions(
                build_directory=build_directory, output_directory=output_dir, **parameters
            )
        )
    except (PlayerLaunchError, PlayerPayloadError, OSError, ValueError) as error:
        raise click.ClickException(str(error)) from error
    click.echo(
        format_output(
            {
                "success": outcome.exit_code == 0,
                "data": outcome.report,
                "artifact_directory": str(outcome.directory),
            },
            get_config().format,
        )
    )
    if outcome.exit_code:
        raise click.exceptions.Exit(outcome.exit_code)

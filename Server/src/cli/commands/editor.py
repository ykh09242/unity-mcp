"""Editor CLI commands."""

import sys
import time
from dataclasses import replace
from uuid import uuid4
from pathlib import Path
import click
from cli.utils.parsers import admit_json_inputs
from typing import Optional, Any, assert_never

from pydantic import ValidationError
from models.editor_readiness import PlayReadinessJob
from models.unity_response import result_delivery_uncertain
from services.test_selectors import (
    TERMINAL_TEST_STATUSES,
    checked_test_job_observation,
    lost_test_job_read,
    native_run_mode,
)

from cli.utils.followup import followup_command, job_followup
from cli.utils.instance_inventory import pin_wait_editor
from cli.utils.config import CLIConfig, get_config
from cli.utils.output import format_output, print_error, print_success, print_info
from cli.utils.connection import (
    require_valid_test_selectors,
    run_command,
    run_list_custom_tools,
    handle_unity_errors,
    not_dispatched,
    UnityConnectionError,
    UnityCommandError,
    UnityCommandTimeoutError,
    PUBLIC_CONNECTION_ERROR,
)
from cli.utils.suggestions import suggest_matches, format_suggestions
from cli.utils.parsers import parse_json_dict_or_exit


@click.group()
def editor():
    """Editor operations - play mode, console, tags, layers."""
    pass


@editor.command("play")
@click.option(
    "--wait-until",
    type=click.Choice(["scene_loaded", "first_frame"]),
    default=None,
    help="Wait for loaded active scene or subsequent simulation frame (not app async initialization).",
)
@click.option(
    "--timeout-seconds",
    type=click.IntRange(1, 86400),
    default=300,
    show_default=True,
    help="Readiness deadline. Requires --wait-until.",
)
@handle_unity_errors
def play(wait_until: str | None, timeout_seconds: int):
    """Request play mode; default success may be pending.

    Observe mcpforunity://editor/state for completion, or use --wait-until for readiness.
    """
    config = get_config()
    params = {"action": "play"}
    if wait_until is None:
        if (
            click.get_current_context().get_parameter_source("timeout_seconds")
            != click.core.ParameterSource.DEFAULT
        ):
            raise click.UsageError("--timeout-seconds requires --wait-until.")
        result = run_command("manage_editor", params, config)
    else:
        job_id = uuid4().hex
        params.update(wait_until=wait_until, timeout_seconds=timeout_seconds, job_id=job_id)
        deadline = time.monotonic() + timeout_seconds
        config = pin_wait_editor(config, deadline=deadline, clock=time.monotonic)
        result = None
        first_request = True
        while (started := time.monotonic()) < deadline:
            try:
                result = run_command(
                    "manage_editor",
                    params,
                    config,
                    deadline=min(deadline, started + config.timeout),
                )
            except UnityConnectionError as error:
                # A play transition may drop its acknowledgement. Recover by ID; never replay play.
                if str(error).startswith("HTTP error from server:") and not str(error).startswith(
                    ("HTTP error from server: 404", "HTTP error from server: 503")
                ):
                    raise
            except UnityCommandError as error:
                response = error.response
                # A request that never reached the Editor, or whose reply was lost, says nothing
                # about the job. A start that was never sent left no job to read.
                if not_dispatched(response) or response.get("hint") == "retry":
                    if first_request:
                        raise
                elif not result_delivery_uncertain(response.get("data")):
                    raise
                result = response
            else:
                if time.monotonic() >= deadline:
                    raise UnityCommandError(
                        {
                            "success": False,
                            "error": "play_readiness_timeout",
                            "data": {
                                "job_id": job_id,
                                "status": "wait_timed_out",
                                "observation_expired": True,
                                "follow_up": "get_play_mode_job",
                                "last_response": result,
                            },
                        }
                    )
                data = result.get("data")
                try:
                    job = PlayReadinessJob.model_validate(data)
                except ValidationError:
                    raise UnityCommandError(
                        {
                            "success": False,
                            "error": "invalid_play_readiness_response",
                            "data": result,
                        }
                    )
                if job.job_id != job_id:
                    raise UnityCommandError(
                        {"success": False, "error": "play_readiness_job_mismatch", "data": data}
                    )
                match job.status:
                    case "succeeded":
                        break
                    case "failed" | "cancelled" | "timed_out":
                        raise UnityCommandError(
                            {**result, "success": False, "error": job.error or job.status}
                        )
                    case "running":
                        pass
                    case unreachable:
                        assert_never(unreachable)
            if first_request:
                params = {"action": "get_play_mode_job", "job_id": job_id}
                first_request = False
            remaining = deadline - time.monotonic()
            if remaining > 0:
                time.sleep(min(0.1, remaining))
        else:
            raise UnityCommandError(
                {
                    "success": False,
                    "error": "play_readiness_timeout",
                    "data": {
                        "job_id": job_id,
                        "status": "wait_timed_out",
                        "observation_expired": True,
                        "follow_up": "get_play_mode_job",
                        "last_response": result,
                    },
                }
            )
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(result.get("message") or "Play mode requested")


@editor.command("play-status")
@click.argument("job_id")
@handle_unity_errors
def play_status(job_id: str):
    """Read a persisted play readiness job."""
    config = get_config()
    result = run_command("manage_editor", {"action": "get_play_mode_job", "job_id": job_id}, config)
    click.echo(format_output(result, config.format))


@editor.command("cancel-play-wait")
@click.argument("job_id")
@handle_unity_errors
def cancel_play_wait(job_id: str):
    """Cancel readiness monitoring without stopping Play Mode."""
    config = get_config()
    result = run_command(
        "manage_editor", {"action": "cancel_play_mode_job", "job_id": job_id}, config
    )
    click.echo(format_output(result, config.format))


@editor.command("game-view-size")
@click.option("--width", type=click.IntRange(1, 8192), default=None)
@click.option("--height", type=click.IntRange(1, 8192), default=None)
@click.option("--aspect-ratio", default=None, help="Aspect ratio W:H, for example 16:9.")
@click.option(
    "--preset", default=None, help="Unique label returned by this command without options."
)
@click.option(
    "--restore-token", default=None, help="Restore a previous selection using a returned token."
)
@handle_unity_errors
def game_view_size(
    width: int | None,
    height: int | None,
    aspect_ratio: str | None,
    preset: str | None,
    restore_token: str | None,
):
    """Read or select the size of an open Game View."""
    selectors = sum(
        (
            width is not None or height is not None,
            aspect_ratio is not None,
            preset is not None,
            restore_token is not None,
        )
    )
    if selectors > 1 or (width is None) != (height is None):
        raise click.UsageError(
            "Specify width and height together, or one of aspect-ratio, preset, restore-token."
        )
    config = get_config()
    action = "get_game_view_size"
    if selectors:
        action = "restore_game_view_size" if restore_token is not None else "set_game_view_size"
    params = {
        "action": action,
        "width": width,
        "height": height,
        "aspect_ratio": aspect_ratio,
        "preset": preset,
        "restore_token": restore_token,
    }
    result = run_command(
        "manage_editor", {key: value for key, value in params.items() if value is not None}, config
    )
    click.echo(format_output(result, config.format))


@editor.command("pause")
@handle_unity_errors
def pause():
    """Toggle pause/resume in play mode."""
    config = get_config()
    result = run_command("manage_editor", {"action": "pause"}, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(result.get("message") or "Pause/resume toggled")


@editor.command("stop")
@handle_unity_errors
def stop():
    """Request stop; success may be pending. Observe mcpforunity://editor/state for completion."""
    config = get_config()
    result = run_command("manage_editor", {"action": "stop"}, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(result.get("message") or "Stop requested")


@editor.command("console")
@click.option(
    "--type",
    "-t",
    "log_types",
    multiple=True,
    type=click.Choice(["error", "warning", "log", "all"]),
    default=["error", "warning", "log"],
    help="Message types to retrieve.",
)
@click.option("--count", "-n", default=10, type=int, help="Number of messages to retrieve.")
@click.option(
    "--filter", "-f", "filter_text", default=None, help="Filter messages containing this text."
)
@click.option("--stacktrace", "-s", is_flag=True, help="Include stack traces.")
@click.option("--clear", is_flag=True, help="Clear the console instead of reading.")
@click.option("--include-mcp-logs", is_flag=True, help="Include MCP internal logger messages.")
@handle_unity_errors
def console(
    log_types: tuple,
    count: int,
    filter_text: Optional[str],
    stacktrace: bool,
    clear: bool,
    include_mcp_logs: bool,
):
    """Read or clear the Unity console.

    \b
    Examples:
        unity-mcp editor console
        unity-mcp editor console --type error --count 20
        unity-mcp editor console --filter "NullReference" --stacktrace
        unity-mcp editor console --clear
    """
    config = get_config()

    if clear:
        result = run_command("read_console", {"action": "clear"}, config)
        click.echo(format_output(result, config.format))
        if result.get("success") and config.format != "json":
            print_success("Console cleared")
        return

    params: dict[str, Any] = {
        "action": "get",
        "types": list(log_types),
        "count": count,
        "include_stacktrace": stacktrace,
    }
    if stacktrace:
        params["format"] = "detailed"
    if include_mcp_logs:
        params["include_mcp_logs"] = True

    if filter_text:
        params["filter_text"] = filter_text

    result = run_command("read_console", params, config)
    data = result.get("data")
    if (
        stacktrace
        and config.format != "json"
        and result.get("success")
        and isinstance(data, list)
        and data
    ):
        for entry in data:
            click.echo(format_output(entry, "text"))
    else:
        click.echo(format_output(result, config.format, complete_lists=True))


@editor.command("add-tag")
@click.argument("tag_name")
@handle_unity_errors
def add_tag(tag_name: str):
    """Add a new tag.

    \b
    Examples:
        unity-mcp editor add-tag "Enemy"
        unity-mcp editor add-tag "Collectible"
    """
    config = get_config()
    result = run_command("manage_editor", {"action": "add_tag", "tagName": tag_name}, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Added tag: {tag_name}")


@editor.command("remove-tag")
@click.argument("tag_name")
@handle_unity_errors
def remove_tag(tag_name: str):
    """Remove a tag.

    \b
    Examples:
        unity-mcp editor remove-tag "OldTag"
    """
    config = get_config()
    result = run_command("manage_editor", {"action": "remove_tag", "tagName": tag_name}, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Removed tag: {tag_name}")


@editor.command("add-layer")
@click.argument("layer_name")
@handle_unity_errors
def add_layer(layer_name: str):
    """Add a new layer.

    \b
    Examples:
        unity-mcp editor add-layer "Interactable"
    """
    config = get_config()
    result = run_command("manage_editor", {"action": "add_layer", "layerName": layer_name}, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Added layer: {layer_name}")


@editor.command("remove-layer")
@click.argument("layer_name")
@handle_unity_errors
def remove_layer(layer_name: str):
    """Remove a layer.

    \b
    Examples:
        unity-mcp editor remove-layer "OldLayer"
    """
    config = get_config()
    result = run_command(
        "manage_editor", {"action": "remove_layer", "layerName": layer_name}, config
    )
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Removed layer: {layer_name}")


@editor.command("tool")
@click.argument("tool_name")
@handle_unity_errors
def set_tool(tool_name: str):
    """Set the active editor tool.

    \b
    Examples:
        unity-mcp editor tool "Move"
        unity-mcp editor tool "Rotate"
        unity-mcp editor tool "Scale"
    """
    config = get_config()
    result = run_command(
        "manage_editor", {"action": "set_active_tool", "toolName": tool_name}, config
    )
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Set active tool: {tool_name}")


@editor.command("deploy")
@handle_unity_errors
def deploy():
    """Deploy MCPForUnity package from configured source.

    Copies the configured MCPForUnity source folder into the project's
    installed package location. The source path must be set in the
    Unity MCP (ykh09242) window under Advanced > Development and package deployment > Package Source first. Triggers recompilation.

    \b
    Examples:
        unity-mcp editor deploy
    """
    config = get_config()
    result = run_command("manage_editor", {"action": "deploy_package"}, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success("Package deployed")


@editor.command("restore")
@handle_unity_errors
def restore():
    """Restore MCPForUnity package from last backup.

    Reverts the last deployment by restoring from backup.

    \b
    Examples:
        unity-mcp editor restore
    """
    config = get_config()
    result = run_command("manage_editor", {"action": "restore_package"}, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success("Package restored from backup")


@editor.command("undo")
@handle_unity_errors
def undo():
    """Undo the last editor action.

    \b
    Examples:
        unity-mcp editor undo
    """
    config = get_config()
    result = run_command("manage_editor", {"action": "undo"}, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success("Undo performed")


@editor.command("redo")
@handle_unity_errors
def redo():
    """Redo the last undone action.

    \b
    Examples:
        unity-mcp editor redo
    """
    config = get_config()
    result = run_command("manage_editor", {"action": "redo"}, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success("Redo performed")


@editor.command("menu")
@click.argument("menu_path")
@handle_unity_errors
def execute_menu(menu_path: str):
    """Execute a menu item.

    \b
    Examples:
        unity-mcp editor menu "File/Save"
        unity-mcp editor menu "Edit/Undo"
        unity-mcp editor menu "GameObject/Create Empty"
    """
    config = get_config()
    result = run_command("execute_menu_item", {"menu_path": menu_path}, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Executed: {menu_path}")


def _run_test_job_command(
    command: str, params: dict[str, Any], config: CLIConfig, *, deadline: float | None = None
) -> dict[str, Any]:
    """Keep test command failures machine-readable without replaying requests."""
    try:
        result = (
            run_command(command, params, config)
            if deadline is None
            else run_command(command, params, config, deadline=deadline)
        )
    except UnityConnectionError as error:
        raise UnityCommandError(
            {
                "success": False,
                "code": "test_job_transport_error",
                "error": PUBLIC_CONNECTION_ERROR if config.format == "json" else str(error),
                "data": {"job_id": params["job_id"]} if "job_id" in params else None,
                "hint": "The job outcome is unknown; check existing test jobs before starting another run.",
            }
        ) from error
    if not isinstance(result, dict) or type(result.get("success")) is not bool:
        raise UnityCommandError(
            {
                "success": False,
                "code": "invalid_test_job_response",
                "error": "Test command did not return a valid response envelope.",
                "data": result,
            }
        )
    if command in {"get_test_job", "cancel_test_job"}:
        return checked_test_job_observation(result, params["job_id"])
    return result


@editor.command("tests")
@click.option(
    "--mode",
    "-m",
    type=click.Choice(["EditMode", "PlayMode"]),
    default="EditMode",
    help="Test mode to run.",
)
@click.option(
    "--async", "async_mode", is_flag=True, help="Run asynchronously and return job ID for polling."
)
@click.option(
    "--wait",
    "-w",
    type=int,
    default=None,
    help="Wait up to N seconds for completion (default: no wait).",
)
@click.option(
    "--run-timeout-ms",
    type=click.IntRange(1, 86400000),
    default=None,
    help="Opt-in native job deadline; requires supported native control.",
)
@click.option("--details", is_flag=True, help="Include detailed results for all tests.")
@click.option("--failed-only", is_flag=True, help="Include details for failed/skipped tests only.")
@click.option(
    "--scene-save-policy",
    type=click.Choice(["save", "preserve"]),
    help="Save named dirty scenes or refuse any pending scene edits.",
)
@click.option("--case-id", help="Select one case from mcpforunity://tests in the requested mode.")
@click.option("--snapshot", help="Discovery snapshot returned with --case-id.")
@click.option(
    "--clear-stuck",
    is_flag=True,
    help="Clear an orphaned running job that is blocking new runs, instead of starting a run.",
)
@handle_unity_errors
def run_tests(
    mode: str,
    async_mode: bool,
    wait: Optional[int],
    details: bool,
    failed_only: bool,
    clear_stuck: bool,
    run_timeout_ms: int | None = None,
    scene_save_policy: str | None = None,
    case_id: str | None = None,
    snapshot: str | None = None,
):
    """Run Unity tests.

    \b
    Examples:
        unity-mcp editor tests
        unity-mcp editor tests --mode PlayMode
        unity-mcp editor tests --async
        unity-mcp editor tests --wait 60 --failed-only
        unity-mcp editor tests --clear-stuck
    """
    config = get_config()

    if clear_stuck:
        result = _run_test_job_command("run_tests", {"clear_stuck": True}, config)
        click.echo(format_output(result, config.format))
        return

    params: dict[str, Any] = {
        "mode": native_run_mode(
            mode, scene_save_policy=scene_save_policy, case_id=case_id, snapshot=snapshot
        )
    }
    require_valid_test_selectors(params)
    if run_timeout_ms is not None:
        params["runTimeoutMs"] = run_timeout_ms
    if details:
        params["includeDetails"] = True
    if failed_only:
        params["includeFailedTests"] = True

    from cli.utils.source_freshness import start_diagnostics

    with start_diagnostics(config):
        _start_and_observe_tests(params, config, async_mode, wait, details, failed_only)


def _start_and_observe_tests(params, config, async_mode, wait, details, failed_only):
    result = _run_test_job_command("run_tests", params, config)
    if isinstance(result.get("unity_instance"), str):
        config = replace(config, unity_instance=result["unity_instance"])

    # For async mode, just show job ID
    if async_mode and result.get("success"):
        job_id = result.get("data", {}).get("job_id")
        if job_id:
            if config.format == "json":
                click.echo(format_output(result, config.format))
            else:
                click.echo(f"Test job started: {job_id}")
                command = followup_command(config, ["editor", "poll-test", job_id])
                print_info(f"Poll with: {command}")
            return

    if wait and wait > 0 and result.get("success"):
        data = result.get("data")
        job_id = data.get("job_id") if isinstance(data, dict) else None
        if not isinstance(job_id, str) or not job_id.strip():
            raise UnityCommandError(
                {
                    "success": False,
                    "code": "invalid_test_job_response",
                    "error": "Test start did not return a job identity to observe.",
                    "data": data,
                    "hint": "Check existing test jobs before starting another run.",
                }
            )
        from services import test_start_timing

        test_start_timing.step("wait")
        _poll_test_job(job_id, wait, details, failed_only, config, admitted=True)
        return

    click.echo(format_output(result, config.format))


@editor.command("cancel-test")
@click.argument("job_id")
@handle_unity_errors
def cancel_test(job_id: str):
    """Request native cancellation; accepted intent is not confirmed termination."""
    config = get_config()
    result = _run_test_job_command("cancel_test_job", {"job_id": job_id}, config)
    if not result.get("success") and result.get("error") != "unsupported_native_test_control":
        raise UnityCommandError(result)
    click.echo(format_output(result, config.format))


@editor.command("poll-test")
@click.argument("job_id")
@click.option(
    "--wait", "-w", type=int, default=30, help="Wait up to N seconds for completion (default: 30)."
)
@click.option("--details", is_flag=True, help="Include detailed results for all tests.")
@click.option("--failed-only", is_flag=True, help="Include details for failed/skipped tests only.")
@handle_unity_errors
@click.option(
    "--page-size",
    type=click.IntRange(1, 100),
    default=None,
    help="Read one bounded terminal detail page; requires --details or --failed-only.",
)
@click.option("--cursor", default=None, help="Opaque next_cursor from the previous page.")
def poll_test(
    job_id: str,
    wait: int,
    details: bool,
    failed_only: bool,
    page_size: int | None = None,
    cursor: str | None = None,
):
    """Poll an async test job for status/results.

    \b
    Examples:
        unity-mcp editor poll-test abc123
        unity-mcp editor poll-test abc123 --wait 60
        unity-mcp editor poll-test abc123 --failed-only
    """
    _poll_test_job(job_id, wait, details, failed_only, get_config(), page_size, cursor)


def _poll_test_job(
    job_id: str,
    wait: int,
    details: bool,
    failed_only: bool,
    config: CLIConfig,
    page_size: int | None = None,
    cursor: str | None = None,
    *,
    admitted: bool = False,
):
    params: dict[str, Any] = {"job_id": job_id}
    if details:
        params["includeDetails"] = True
    if failed_only:
        params["includeFailedTests"] = True

    if (
        cursor is not None
        and page_size is None
        or page_size is not None
        and not (details or failed_only)
    ):
        raise click.UsageError("Paging requires --page-size and --details or --failed-only")
    if page_size is not None:
        params["page_size"] = page_size
        wait = 0
    if cursor is not None:
        params["cursor"] = cursor

    exit_code = 0
    if wait <= 0:
        result = _run_test_job_command("get_test_job", params, config)
    else:
        deadline = time.monotonic() + wait
        # A test start already selected its owner during source admission. Its
        # addressed reads must keep that identity even while discovery is offline.
        last_data = {"job_id": job_id}
        selection_error = None
        if not admitted:
            try:
                config = pin_wait_editor(config, deadline=deadline, clock=time.monotonic)
            except UnityCommandError as error:
                if (
                    error.response.get("code") != "editor_selection_unavailable"
                    or time.monotonic() < deadline
                ):
                    raise
                # The wait itself expired. Reuse the same recovery result as
                # a timeout during a read, including the caller's job ID.
                selection_error = error.response.get("selection_error")
        unanswered = None
        while (read_started := time.monotonic()) < deadline:
            read_deadline = min(deadline, read_started + config.timeout)
            try:
                result = _run_test_job_command(
                    "get_test_job", params, config, deadline=read_deadline
                )
            except UnityCommandError as error:
                if not_dispatched(error.response) or lost_test_job_read(error.response.get("data")):
                    # The read got no answer, which says nothing about the job: read it again.
                    unanswered = str(error)
                    remaining = deadline - time.monotonic()
                    if remaining > 0:
                        time.sleep(min(2.0, remaining))
                    continue
                # A full per-request timeout can leave time for another status read.
                # Earlier transport failures still surface immediately.
                if (
                    not isinstance(error.__cause__, UnityCommandTimeoutError)
                    or time.monotonic() < read_deadline
                ):
                    raise
                continue
            unanswered = None
            if not result.get("success"):
                break
            data = result.get("data")
            if isinstance(data, dict):
                last_data = dict(data)
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                continue
            status = data.get("status") if isinstance(data, dict) else None
            if not isinstance(status, str) or not status.strip():
                result = {
                    "success": False,
                    "code": "invalid_test_job_response",
                    "error": "Test job observation did not include a status.",
                    "data": data,
                }
                break
            if status in TERMINAL_TEST_STATUSES:
                exit_code = 0 if status == "succeeded" else 1
                break
            time.sleep(min(2.0, remaining))
        else:
            result = {
                "success": False,
                "code": "test_wait_timeout",
                "error": "Timeout waiting for test job",
                "data": last_data,
                "hint": "Only the CLI wait expired; the Unity job was not cancelled. Poll its status before deciding what to do next.",
            }
            if unanswered:
                result["last_read_error"] = unanswered
            if selection_error:
                result["selection_error"] = selection_error
            exit_code = 124
    if not result.get("success") and exit_code == 0:
        exit_code = 1
    guidance = None
    data = result.get("data")
    if result.get("success") and isinstance(data, dict):
        control = data.get("native_control")
        if (
            isinstance(data.get("status"), str)
            and data["status"] in TERMINAL_TEST_STATUSES
            and isinstance(control, dict)
            and control.get("released") is False
        ):
            result, guidance = job_followup(
                config,
                result,
                ["editor", "poll-test", job_id, "--wait", "0"],
                "Native cleanup is pending. Observe it with: ",
            )
    click.echo(format_output(result, config.format))

    if isinstance(result, dict) and result.get("success") and config.format != "json":
        data = result.get("data", {})
        if not isinstance(data, dict):
            return
        result_page = data.get("result_page")
        if (
            config.format == "table"
            and isinstance(result_page, dict)
            and result_page.get("next_cursor") is not None
        ):
            click.echo(f"next_cursor: {result_page['next_cursor']}")
        status = data.get("status", "unknown")
        if status == "succeeded":
            print_success("Tests completed successfully")
        elif status == "inconclusive":
            print_info("Test run was inconclusive")
        elif status in ("failed", "cancelled"):
            test_result = data.get("result")
            summary = test_result.get("summary", {}) if isinstance(test_result, dict) else {}
            completion = data.get("completion_kind")
            interrupted = (
                completion not in (None, "completed") or summary.get("resultState") == "Partial"
            )
            if interrupted or status == "cancelled":
                progress = data.get("progress") or {}
                completed = progress.get("completed", summary.get("total", 0))
                total = progress.get("total", summary.get("total", 0))
                reason = completion or status
                detail = data.get("error")
                print_error(
                    f"Test run ended: {reason}; {completed}/{total} tests completed"
                    + (f". {detail}" if detail else "")
                )
            elif not isinstance(test_result, dict):
                print_error(f"Test job failed: {data.get('error') or 'No test results available'}")
            else:
                failed = summary.get("failed", 0)
                print_error(f"Tests failed: {failed} failures")
        elif status == "running":
            progress = data.get("progress", {})
            completed = progress.get("completed", 0)
            total = progress.get("total", 0)
            print_info(f"Tests running: {completed}/{total}")
        if guidance:
            print_info(guidance)

    if exit_code:
        sys.exit(exit_code)


def _display_refresh_compilation(data, job, instance):
    """Replace the displayed observation and every decision derived from it together."""
    from cli.utils.compile_projection import displayed_compile_target
    from services.tools.get_compile_job import compile_follow_up, observed_compile_cycle

    target = displayed_compile_target(data, job["compile_id"], instance)
    follow_up = compile_follow_up(job, target)
    if target is None and "next_call" in follow_up:
        follow_up = {"action": "inspect_original_editor"}
    data.update(
        compilation=job,
        last_successful_compilation=job["last_successful_compilation"],
        compilation_goal_satisfied=observed_compile_cycle(job),
        source_revision_confirmed=False,
        follow_up=follow_up,
    )


def _refresh_compilation(result, compile_id, config, deadline=None):
    """Validate the acknowledgement before any wait, then refresh only the same job."""
    from services.compile_projection import compile_targets_agree
    from services.tools.get_compile_job import parse_compile_job, reconcile_compile_history

    data = result["data"]
    if deadline is None:
        initial = parse_compile_job(
            data.get("compilation"),
            compile_id,
            last_successful_compilation=data.get("last_successful_compilation"),
        )
        reconcile_compile_history(initial)
        _display_refresh_compilation(data, initial, config.unity_instance)
        data["compilation_observation"] = "acknowledgement"
        return
    initial = data["compilation"]
    if not initial["session_id"] or time.monotonic() >= deadline or initial["state"] == "finished":
        return
    try:
        reply = run_command(
            "get_compile_job", {"compile_id": compile_id}, config, deadline=deadline
        )
    except (UnityConnectionError, UnityCommandError):
        data["compilation_observation_error"] = (
            "observation_deadline" if time.monotonic() >= deadline else "observation_unavailable"
        )
        return
    if time.monotonic() >= deadline:
        data["compilation_observation_error"] = "observation_deadline"
        return
    observed = parse_compile_job(
        reply.get("data"),
        compile_id,
        last_successful_compilation=reply.get("last_successful_compilation"),
    )
    if (
        reply.get("success") is not True
        or not compile_targets_agree(config.unity_instance, result, reply)
        or observed["session_id"] != initial["session_id"]
    ):
        data["compilation_observation_error"] = "unverified_job"
        return
    for key in ("native_coordination", "source_freshness"):
        data.pop(key, None)
        if isinstance(reply.get(key), dict):
            data[key] = reply[key]
    reconcile_compile_history(observed, initial)
    _display_refresh_compilation(data, observed, config.unity_instance)
    data["compilation_observation"] = "same_job"


@editor.command("refresh")
@click.option(
    "--mode", type=click.Choice(["if_dirty", "force"]), default="if_dirty", help="Refresh mode."
)
@click.option(
    "--scope",
    type=click.Choice(["assets", "scripts", "all"]),
    default="all",
    help="What to refresh.",
)
@click.option("--compile", is_flag=True, help="Request script compilation.")
@click.option("--no-wait", is_flag=True, help="Don't wait for refresh to complete.")
@handle_unity_errors
def refresh(mode: str, scope: str, compile: bool, no_wait: bool):
    """Force Unity to refresh assets/scripts.

    \b
    Examples:
        unity-mcp editor refresh
        unity-mcp editor refresh --mode force
        unity-mcp editor refresh --compile
        unity-mcp editor refresh --scope scripts --compile
    """
    config = get_config()

    params: dict[str, Any] = {
        "mode": mode,
        "scope": scope,
        "compile": "request" if compile else "none",
        # Keep the native compilation start barrier, but wait for asset refresh
        # readiness here so stable Play Mode and domain reload do not strand it.
        "wait_for_ready": compile and not no_wait,
        "timeout_seconds": config.timeout,
    }

    if config.format != "json":
        click.echo("Refreshing Unity...")
    deadline = time.monotonic() + config.timeout
    if compile:
        params["compile_id"] = uuid4().hex
    try:
        result = run_command(
            "refresh_unity", params, config, deadline=None if no_wait else deadline
        )
    except UnityCommandError as error:
        if not compile:
            raise
        from models.unity_response import start_was_refused, result_delivery_uncertain
        from services.tools.get_compile_job import unknown_compile_job
        from services.tools.refresh_unity import is_connection_lost_after_send

        failure = error.response
        detail = failure.get("data") if isinstance(failure.get("data"), dict) else {}
        if start_was_refused(failure) or not (
            result_delivery_uncertain(detail) or is_connection_lost_after_send(failure)
        ):
            raise
        job = unknown_compile_job(params["compile_id"], "observation_unavailable")
        data = dict(detail)
        _display_refresh_compilation(data, job, config.unity_instance)
        raise UnityCommandError({**failure, "data": data}) from error
    if (
        compile
        and isinstance(result.get("data"), dict)
        and ("compilation" in result["data"] or "compilation_goal_satisfied" in result["data"])
    ):
        _refresh_compilation(result, params["compile_id"], config)
    if not no_wait and result.get("success") is True:
        # Use the canonical resource's pure advice calculation on authoritative
        # native snapshots; the CLI HTTP boundary exposes commands, not resources.
        from services.resources.editor_state import _enrich_advice_and_staleness
        from models.unity_response import parse_editor_target

        def unverified() -> UnityCommandError:
            return UnityCommandError(
                {
                    "success": False,
                    "error": "refresh_editor_identity_unverified",
                    "message": "Refresh was acknowledged, but readiness could not be verified for the same Editor process.",
                    "data": {"refresh_response": result},
                    "hint": "Inspect the original Editor before deciding whether to refresh again.",
                }
            )

        target = parse_editor_target(result.get("data"))
        if compile and target is None:
            target = parse_editor_target(result)
        if target is None:
            raise unverified()
        instance, generation = target
        name, _, project_hash = instance.rpartition("@")
        requested = config.unity_instance
        if requested and requested != name:
            requested_name, separator, requested_hash = requested.rpartition("@")
            if requested_hash.lower() != project_hash or (separator and requested_name != name):
                raise unverified()
        # Guarded project context already requires an exact hash and checks the root on every request.
        selected = (
            config if config.expected_project_root else replace(config, unity_instance=instance)
        )
        ready = False
        while (started := time.monotonic()) < deadline:
            try:
                state = run_command(
                    "get_editor_state",
                    {"expected_editor_generation": generation},
                    selected,
                    deadline=min(deadline, started + 2.0),
                )
            except UnityConnectionError as error:
                if str(error).startswith("HTTP error from server:") and not str(error).startswith(
                    ("HTTP error from server: 404", "HTTP error from server: 503")
                ):
                    if compile:
                        raise unverified() from error
                    raise
                pass  # Read-only retries can survive a domain reload disconnect.
            except UnityCommandError as error:
                response = error.response
                message = str(response.get("error") or response.get("message") or "").lower()
                if response.get("error") == "editor_generation_mismatch":
                    raise unverified() from error
                details = response.get("data")
                selection_unavailable = response.get("code") == "no_unity_instances" or (
                    isinstance(details, dict)
                    and details.get("dispatch") == "not_dispatched"
                    and (
                        isinstance(details.get("available_instances"), list)
                        or details.get("reason") == "project_context_target_unavailable"
                    )
                )
                if (
                    not selection_unavailable
                    and response.get("hint") != "retry"
                    and not any(
                        transient in message
                        for transient in (
                            "disconnected",
                            "connection closed",
                            "timeout",
                            "timed out",
                        )
                    )
                ):
                    if compile:
                        raise unverified() from error
                    raise
            else:
                if time.monotonic() >= deadline:
                    break
                data = state.get("data")
                if (
                    not isinstance(data, dict)
                    or data.get("schema_version") != "unity-mcp/editor_state@2"
                ):
                    if compile:
                        raise unverified()
                    raise UnityCommandError(
                        {
                            "success": False,
                            "error": "invalid_editor_state",
                            "message": "Readiness requires a canonical editor state snapshot.",
                        }
                    )
                if parse_editor_target(data) != target:
                    raise unverified()
                advice = _enrich_advice_and_staleness(data)["advice"]
                if "recovery_required" in advice["blocking_reasons"]:
                    native = data["native_coordination"]
                    recovery = native.get("recovery")
                    raise UnityCommandError(
                        {
                            "success": False,
                            "error": "recovery_required",
                            "message": recovery["message"]
                            if recovery
                            else "Editor readiness is blocked by native work requiring inspection. Do not repeat the refresh.",
                            "data": {
                                "reason": "recovery_required",
                                "timeout": False,
                                "retryable": False,
                                "recovery_action": advice["recommended_next_action"],
                                "native_coordination": native,
                                "refresh_response": result,
                            },
                        }
                    )
                if advice["ready_for_tools"] is True:
                    ready = True
                    break
            remaining = deadline - time.monotonic()
            if remaining > 0:
                time.sleep(min(0.25, remaining))
        if not ready:
            raise UnityCommandError(
                {
                    "success": False,
                    "error": "refresh_timeout_waiting_for_ready",
                    "message": f"Refresh was acknowledged, but editor readiness was not confirmed within {config.timeout}s.",
                    "data": {
                        "timeout": True,
                        "wait_seconds": config.timeout,
                        "refresh_response": result,
                    },
                    "hint": "Check editor state before deciding whether to refresh again.",
                }
            )
        if compile and isinstance(result["data"].get("compilation"), dict):
            _refresh_compilation(result, params["compile_id"], selected, deadline)
            result["data"]["resulting_state"] = data.get("activity", {}).get("phase") or "idle"
            result["data"]["readiness"] = {"ready": True}
            result["data"]["hint"] = (
                "Readiness and compilation are separate. Inspect compilation_observation and compilation.outcome."
            )
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(result.get("message") or "Unity refresh requested")


@editor.command("custom-tool")
@click.argument("tool_name")
@click.option(
    "--params", "-p", default="{}", help="Tool parameters as JSON. Accepts @file or -/@- stdin."
)
@handle_unity_errors
def custom_tool(tool_name: str, params: str):
    """Execute a custom Unity tool.

    Custom tools are registered by Unity projects via the MCP plugin.

    \b
    Examples:
        unity-mcp editor custom-tool "MyCustomTool"
        unity-mcp editor custom-tool "BuildPipeline" --params '{"target": "Android"}'
    """
    params = admit_json_inputs(params=params)["params"]

    config = get_config()

    params_dict = parse_json_dict_or_exit(params, "params")

    try:
        result = run_command(
            "execute_custom_tool",
            {
                "tool_name": tool_name,
                "parameters": params_dict,
            },
            config,
        )
    except UnityCommandError as error:
        result = error.response
    click.echo(format_output(result, config.format))
    if result.get("success"):
        if config.format != "json":
            print_success(f"Executed custom tool: {tool_name}")
    else:
        message = (result.get("message") or result.get("error") or "").lower()
        if config.format != "json" and "not found" in message and "tool" in message:
            try:
                tools_result = run_list_custom_tools(config)
                tools = tools_result.get("tools")
                if tools is None:
                    data = tools_result.get("data", {})
                    tools = data.get("tools") if isinstance(data, dict) else None
                names = (
                    [t.get("name") for t in tools if isinstance(t, dict) and t.get("name")]
                    if isinstance(tools, list)
                    else []
                )
                matches = suggest_matches(tool_name, names)
                suggestion = format_suggestions(matches)
                if suggestion:
                    print_info(suggestion)
                    print_info(f'Example: unity-mcp editor custom-tool "{matches[0]}"')
            except UnityConnectionError:
                pass
        sys.exit(1)


@editor.command("export-test")
@click.argument("job_id")
@click.option(
    "--format",
    "export_format",
    type=click.Choice(["json", "junit"]),
    default="json",
    show_default=True,
)
@click.option("--output", type=click.Path(path_type=Path), required=True)
@handle_unity_errors
def export_test(job_id: str, export_format: str, output):
    """Export completed test evidence to a new local JSON or JUnit file."""
    from cli.utils.test_job_export import write_export
    from cli.utils.play_scenario_analysis_io import AnalysisError

    config = get_config()

    def fetch(cursor):
        nonlocal config
        params = {"job_id": job_id, "format": export_format}
        if cursor is not None:
            params["cursor"] = cursor
        else:
            # write_export validates the destination before asking for the first chunk.
            config = pin_wait_editor(
                config, deadline=time.monotonic() + config.timeout, clock=time.monotonic
            )
        return run_command("export_test_job", params, config)

    try:
        path = write_export(output, fetch)
    except (AnalysisError, OSError, UnicodeError) as error:
        raise click.ClickException("Test export could not be completed safely") from error
    if config.format == "json":
        click.echo(format_output({"success": True, "data": {"path": str(path)}}, config.format))
    else:
        click.echo(str(path))

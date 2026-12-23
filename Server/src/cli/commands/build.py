"""Build management CLI commands."""

import re
from json import JSONDecodeError

import click
import httpx
from typing import Optional

from cli.utils.followup import followup_command
from cli.utils.config import get_config
from cli.utils.output import format_output, print_info
from cli.utils.parsers import refuse_blank
from cli.utils.connection import (
    UnityCommandError,
    UnityConnectionError,
    run_command,
    handle_unity_errors,
)
from models.build_job import new_build_id, recover_build_response


@click.group()
def build():
    """Build management - player builds, platforms, settings, batch."""
    pass


@build.command("clean-output")
@click.argument("output_path")
@click.option(
    "--delete",
    "delete_output",
    is_flag=True,
    help="Delete the selected Builds/ descendant; omission previews only.",
)
@handle_unity_errors
def clean_output(output_path: str, delete_output: bool):
    """Preview or delete an explicit build output under Builds/."""
    config = get_config()
    result = run_command(
        "manage_build",
        {
            "action": "clean_output",
            "output_path": output_path,
            "dry_run": not delete_output,
        },
        config,
    )
    click.echo(format_output(result, config.format))


def _expected_plan_hash(ctx, param, value):
    if value is not None and re.fullmatch(r"[0-9a-fA-F]{64}", value) is None:
        raise click.BadParameter(
            "must be exactly 64 hexadecimal characters from build plan", ctx=ctx, param=param
        )
    return value


def _start_build(params: dict, config) -> dict:
    build_id = new_build_id(params["action"])
    try:
        return run_command("manage_build", {**params, "build_id": build_id}, config)
    except UnityCommandError as error:
        response = recover_build_response(error.response, build_id)
        if response is error.response:
            raise
    except UnityConnectionError as error:
        if not isinstance(
            error.__cause__ or error.__context__,
            (
                httpx.ReadTimeout,
                httpx.WriteTimeout,
                httpx.ReadError,
                httpx.WriteError,
                httpx.RemoteProtocolError,
                httpx.DecodingError,
                JSONDecodeError,
            ),
        ):
            raise
        response = recover_build_response(
            {
                "success": False,
                "error": "Build reply unavailable.",
                "data": {"reason": "outcome_unknown"},
            },
            build_id,
        )
    raise UnityCommandError(response)


def _build_params(
    action, target, output_path, development, scripting_backend, subtarget, profile, clean, auto_run
):
    params = {"action": action}
    if target:
        params["target"] = target
    for name, value in (
        ("output_path", output_path),
        ("scripting_backend", scripting_backend),
        ("subtarget", subtarget),
    ):
        if value is not None:
            params[name] = value
    if profile:
        params["profile"] = profile
    if development:
        params["development"] = True
    options = []
    if clean:
        options.append("clean_build")
    if auto_run:
        options.append("auto_run")
    if options:
        params["options"] = options
    return params


@build.command("plan")
@click.option("--target", "-t", help="Build target: windows64, osx, linux64, android, ios, webgl")
@click.option("--output", "-o", "output_path", callback=refuse_blank, help="Output path")
@click.option("--development", "-d", is_flag=True, help="Development build")
@click.option(
    "--backend",
    "scripting_backend",
    type=click.Choice(["mono", "il2cpp"]),
    help="Proposed persistent backend change at apply",
)
@click.option("--subtarget", type=click.Choice(["player", "server"]), help="Build subtarget")
@click.option("--clean", is_flag=True, help="Plan a cache clean during build")
@click.option("--auto-run", is_flag=True, help="Plan auto-run after build")
@handle_unity_errors
def plan_build(target, output_path, development, scripting_backend, subtarget, clean, auto_run):
    """Observe one ordinary build without applying settings, saving or building.

    Use the same flags with build run --expected-plan HASH to reject declared drift.
    Module availability is not proof of SDK/toolchain readiness or build success.
    """
    config = get_config()
    params = _build_params(
        "plan",
        target,
        output_path,
        development,
        scripting_backend,
        subtarget,
        None,
        clean,
        auto_run,
    )
    result = run_command("manage_build", params, config)
    click.echo(format_output(result, config.format))


@build.command("run")
@click.option("--target", "-t", help="Build target: windows64, osx, linux64, android, ios, webgl")
@click.option("--output", "-o", "output_path", callback=refuse_blank, help="Output path")
@click.option("--development", "-d", is_flag=True, help="Development build")
@click.option(
    "--backend",
    "scripting_backend",
    type=click.Choice(["mono", "il2cpp"]),
    help="Scripting backend",
)
@click.option("--subtarget", type=click.Choice(["player", "server"]), help="Build subtarget")
@click.option(
    "--profile", help="Build Profile asset path, when the Editor supports building with a profile"
)
@click.option("--clean", is_flag=True, help="Clean build cache")
@click.option("--auto-run", is_flag=True, help="Auto-run after build")
@click.option(
    "--expected-plan",
    callback=_expected_plan_hash,
    help="Require the 64-hex fingerprint from build plan; no fallback",
)
@handle_unity_errors
def run_build(
    target,
    output_path,
    development,
    scripting_backend,
    subtarget,
    profile,
    clean,
    auto_run,
    expected_plan,
):
    """Trigger a player build.

    \b
    Examples:
        unity-mcp build run --target windows64 --development
        unity-mcp build run --target android --backend il2cpp
        unity-mcp build run --profile "Assets/Settings/Build Profiles/iOS.asset"
    """
    config = get_config()
    if expected_plan is not None and profile:
        raise click.UsageError(
            "--profile is not supported with --expected-plan; profile plans are unavailable."
        )
    params = _build_params(
        "build_from_plan" if expected_plan is not None else "build",
        target,
        output_path,
        development,
        scripting_backend,
        subtarget,
        profile,
        clean,
        auto_run,
    )
    if expected_plan is not None:
        params["expected_plan_sha256"] = expected_plan

    result = _start_build(params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        job_id = (result.get("data") or {}).get("job_id")
        if job_id:
            command = followup_command(config, ["build", "status", job_id])
            print_info(f"Build started. Poll with: {command}")


@build.command("status")
@click.argument("job_id", required=False)
@handle_unity_errors
def status(job_id: Optional[str]):
    """Check build status or get last build report.

    \b
    Examples:
        unity-mcp build status
        unity-mcp build status build-abc123
    """
    config = get_config()
    params = {"action": "status"}
    if job_id is not None:
        if not job_id.strip():
            raise click.BadParameter("An explicit job ID cannot be blank.", param_hint="job_id")
        params["job_id"] = job_id
    result = run_command("manage_build", params, config)
    click.echo(format_output(result, config.format))


@build.command("platform")
@click.argument("target", required=False)
@click.option("--subtarget", type=click.Choice(["player", "server"]), help="Build subtarget")
@handle_unity_errors
def platform(target: Optional[str], subtarget: Optional[str]):
    """Read or switch the active build platform.

    \b
    Examples:
        unity-mcp build platform
        unity-mcp build platform android
        unity-mcp build platform windows64 --subtarget server
    """
    config = get_config()
    params = {"action": "platform"}
    if target:
        params["target"] = target
    if subtarget:
        params["subtarget"] = subtarget
    result = run_command("manage_build", params, config)
    click.echo(format_output(result, config.format))


@build.command("settings")
@click.argument("property_name")
@click.option("--value", "-v", help="Value to set. Omit to read.")
@click.option("--target", "-t", help="Build target for platform-specific settings")
@click.option("--subtarget", type=click.Choice(["player", "server"], case_sensitive=False))
@handle_unity_errors
def settings(
    property_name: str, value: Optional[str], target: Optional[str], subtarget: Optional[str]
):
    """Read or write player settings.

    \b
    Properties: product_name, company_name, version, bundle_id,
                scripting_backend, defines, architecture

    \b
    Examples:
        unity-mcp build settings product_name
        unity-mcp build settings product_name --value "My Game"
        unity-mcp build settings scripting_backend --value il2cpp --target android
    """
    config = get_config()
    params = {"action": "settings", "property": property_name}
    if subtarget is not None:
        params["subtarget"] = subtarget
    if value is not None:
        params["value"] = value
    if target:
        params["target"] = target
    result = run_command("manage_build", params, config)
    click.echo(format_output(result, config.format))


@build.command("scenes")
@click.option("--set", "scene_paths", help='Comma-separated scene paths; use --set "" to clear.')
@handle_unity_errors
def scenes(scene_paths: Optional[str]):
    """Read or update the build scene list.

    Omit --set to read. An explicitly empty --set clears the list; blank path
    segments in a nonempty list are rejected.

    \b
    Examples:
        unity-mcp build scenes
        unity-mcp build scenes --set ""
        unity-mcp build scenes --set "Assets/Scenes/Main.unity,Assets/Scenes/Level1.unity"
    """
    config = get_config()
    params = {"action": "scenes"}
    if scene_paths is not None:
        paths = [p.strip() for p in scene_paths.split(",")] if scene_paths != "" else []
        if any(not path for path in paths):
            raise click.BadParameter(
                'Scene paths cannot be blank; use --set "" to clear the list.', param_hint="--set"
            )
        scene_list = [{"path": path, "enabled": True} for path in paths]
        params["scenes"] = scene_list
    result = run_command("manage_build", params, config)
    click.echo(format_output(result, config.format))


@build.command("profiles")
@click.argument("profile", required=False)
@click.option("--activate", is_flag=True, help="Activate the specified profile")
@handle_unity_errors
def profiles_cmd(profile: Optional[str], activate: bool):
    """List, inspect, or activate Build Profiles supported by the connected Editor.

    \b
    Examples:
        unity-mcp build profiles
        unity-mcp build profiles "Assets/Settings/Build Profiles/iOS.asset"
        unity-mcp build profiles "Assets/Settings/Build Profiles/iOS.asset" --activate
    """
    config = get_config()
    params = {"action": "profiles"}
    if profile:
        params["profile"] = profile
    if activate:
        params["activate"] = True
    result = run_command("manage_build", params, config)
    click.echo(format_output(result, config.format))


@build.command("batch")
@click.option("--targets", "-t", help="Comma-separated targets: windows64,linux64,webgl")
@click.option("--profiles", "-p", "profile_paths", help="Comma-separated Build Profile asset paths")
@click.option("--output-dir", "-o", callback=refuse_blank, help="Base output directory")
@click.option("--development", "-d", is_flag=True, help="Development build for all")
@handle_unity_errors
def batch(targets, profile_paths, output_dir, development):
    """Run batch builds across multiple platforms or profiles.

    \b
    Examples:
        unity-mcp build batch --targets windows64,linux64,webgl
        unity-mcp build batch --profiles "Assets/Profiles/A.asset,Assets/Profiles/B.asset"
        unity-mcp build batch --targets windows64,android --development
    """
    config = get_config()
    params = {"action": "batch"}
    if targets:
        params["targets"] = [t.strip() for t in targets.split(",")]
    if profile_paths:
        params["profiles"] = [p.strip() for p in profile_paths.split(",")]
    if output_dir is not None:
        params["output_dir"] = output_dir
    if development:
        params["development"] = True
    result = _start_build(params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        job_id = (result.get("data") or {}).get("job_id")
        if job_id:
            command = followup_command(config, ["build", "status", job_id])
            print_info(f"Batch started. Poll with: {command}")


@build.command("cancel")
@click.argument("job_id")
@handle_unity_errors
def cancel(job_id: str):
    """Cancel a build or batch job (best-effort).

    \b
    Examples:
        unity-mcp build cancel batch-xyz789
    """
    config = get_config()
    result = run_command("manage_build", {"action": "cancel", "job_id": job_id}, config)
    click.echo(format_output(result, config.format))

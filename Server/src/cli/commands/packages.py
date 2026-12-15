"""Package management CLI commands."""

from dataclasses import replace
from json import JSONDecodeError
from typing import Optional, Any

import click
import httpx

from cli.utils.followup import followup_command
from cli.utils.config import CLIConfig, get_config
from cli.utils.output import format_output, print_error, print_success, print_info
from cli.utils.connection import (
    UnityCommandError,
    UnityConnectionError,
    run_command,
    handle_unity_errors,
)
from cli.utils.project_context import exact_hash
from models.package_query import attach_package_job_id, recover_package_response


@click.group()
def packages():
    """Package management - install, remove, search, registries."""
    pass


def _format_package_result(
    result: dict[str, Any],
    config: CLIConfig,
    *,
    detailed_lists: bool = False,
    show_success_message: bool = False,
) -> str:
    data = result.get("data")
    if (
        config.format == "table"
        and result.get("success") is True
        and isinstance(data, dict)
        and isinstance(rows := data.get("packages"), list)
    ):
        summary = format_output(
            {key: value for key, value in data.items() if key != "packages"}, "table"
        )
        return f"{summary}\n\n{format_output(rows, 'table')}"
    return format_output(
        result,
        config.format,
        detailed_lists=detailed_lists,
        show_success_message=show_success_message,
    )


def _run_job(params: dict, config: CLIConfig) -> dict:
    job_id = attach_package_job_id(params)
    try:
        return run_command("manage_packages", params, config)
    except UnityCommandError as error:
        response = recover_package_response(error.response, job_id)
        if response is error.response:
            raise
    except UnityConnectionError as error:
        # A failed write/read after connecting could have lost an admitted job.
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
        response = recover_package_response(
            {
                "success": False,
                "error": "Package job reply unavailable.",
                "data": {"reason": "outcome_unknown"},
            },
            job_id,
        )
    raise UnityCommandError(response)


def _show_query_result(
    result: dict[str, Any], config: CLIConfig, *, detailed_lists: bool = False
) -> None:
    data = result.get("data")
    job_id = data.get("job_id") if isinstance(data, dict) else None
    guidance = None
    if (
        result.get("success") is True
        and result.get("_mcp_status") == "pending"
        and isinstance(job_id, str)
        and job_id
    ):
        accepting = result.get("unity_instance")
        instance = accepting if isinstance(accepting, str) else config.unity_instance
        if exact_hash(instance) is not None:
            key = "next_command"
            next_step = followup_command(
                replace(config, unity_instance=instance), ["packages", "status", job_id]
            )
            guidance = f"Poll with: {next_step}"
        else:
            key = "hint"
            next_step = guidance = (
                "Use packages status with this job ID and the accepting Editor's full "
                "--instance hash. This server did not report that hash."
            )
        if config.format == "json":
            result = {**result, key: next_step}
    click.echo(_format_package_result(result, config, detailed_lists=detailed_lists))
    if guidance and config.format != "json":
        print_info(guidance)


@packages.command("add")
@click.argument("package")
@handle_unity_errors
def add_package(package: str):
    """Install a package.

    \b
    Examples:
        unity-mcp packages add com.unity.inputsystem
        unity-mcp packages add com.unity.inputsystem@1.8.0
        unity-mcp packages add https://github.com/user/repo.git
    """
    config = get_config()
    result = _run_job({"action": "add_package", "package": package}, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        job_id = (result.get("data") or {}).get("job_id")
        if job_id:
            command = followup_command(config, ["packages", "status", job_id])
            print_info(f"Installation started. Poll with: {command}")
        else:
            print_success(f"Package added: {package}")


@packages.command("remove")
@click.argument("package")
@click.option(
    "--force", "-f", is_flag=True, help="Force removal even if other packages depend on it."
)
@handle_unity_errors
def remove_package(package: str, force: bool):
    """Remove a package.

    \b
    Examples:
        unity-mcp packages remove com.unity.inputsystem
        unity-mcp packages remove com.unity.inputsystem --force
    """
    config = get_config()
    params: dict[str, Any] = {"action": "remove_package", "package": package}
    if force:
        params["force"] = True
    result = _run_job(params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        job_id = (result.get("data") or {}).get("job_id")
        if job_id:
            command = followup_command(config, ["packages", "status", job_id])
            print_info(f"Removal started. Poll with: {command}")
        else:
            print_success(f"Package removed: {package}")


@packages.command("list")
@handle_unity_errors
def list_packages():
    """List installed packages.

    \b
    Examples:
        unity-mcp packages list
    """
    config = get_config()
    result = _run_job({"action": "list_packages"}, config)
    _show_query_result(result, config, detailed_lists=True)


@packages.command("search")
@click.argument("query")
@handle_unity_errors
def search_packages(query: str):
    """Search Unity package registry.

    \b
    Examples:
        unity-mcp packages search input
        unity-mcp packages search xr
    """
    config = get_config()
    result = _run_job({"action": "search_packages", "query": query}, config)
    _show_query_result(result, config)


@packages.command("info")
@click.argument("package")
@handle_unity_errors
def get_info(package: str):
    """Get detailed package info.

    \b
    Examples:
        unity-mcp packages info com.unity.inputsystem
    """
    config = get_config()
    result = run_command(
        "manage_packages", {"action": "get_package_info", "package": package}, config
    )
    click.echo(format_output(result, config.format, detailed_lists=True))


@packages.command("status")
@click.argument("job_id", required=False)
@handle_unity_errors
def status(job_id: Optional[str]):
    """Check package operation status.

    \b
    Examples:
        unity-mcp packages status
        unity-mcp packages status abc123
    """
    config = get_config()
    params: dict[str, Any] = {"action": "status"}
    if job_id is not None:
        if not job_id.strip():
            raise click.BadParameter("An explicit job ID cannot be blank.", param_hint="job_id")
        params["job_id"] = job_id
    result = run_command("manage_packages", params, config)
    click.echo(_format_package_result(result, config, show_success_message=True))


@packages.command("embed")
@click.argument("package")
@handle_unity_errors
def embed_package(package: str):
    """Embed a package for local editing.

    \b
    Examples:
        unity-mcp packages embed com.unity.timeline
    """
    config = get_config()
    result = _run_job({"action": "embed_package", "package": package}, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        job_id = (result.get("data") or {}).get("job_id")
        if job_id:
            command = followup_command(config, ["packages", "status", job_id])
            print_info(f"Embedding started. Poll with: {command}")
        else:
            print_success(f"Package embedded: {package}")


@packages.command("resolve")
@handle_unity_errors
def resolve():
    """Force re-resolution of all packages.

    \b
    Examples:
        unity-mcp packages resolve
    """
    config = get_config()
    result = _run_job({"action": "resolve_packages"}, config)
    click.echo(format_output(result, config.format))
    if config.format != "json":
        if result.get("success"):
            print_success("Package resolution triggered; completion is unknown")
        job_id = (result.get("data") or {}).get("job_id")
        if job_id:
            command = followup_command(config, ["packages", "status", job_id])
            print_info(f"Observe with: {command}")
        if result.get("success") or job_id:
            print_info(
                "Unknown does not establish idleness or safe retry. Receipts last only this Editor session."
            )


@packages.command("list-registries")
@handle_unity_errors
def list_registries():
    """List all scoped registries.

    \b
    Examples:
        unity-mcp packages list-registries
    """
    config = get_config()
    result = run_command("manage_packages", {"action": "list_registries"}, config)
    click.echo(format_output(result, config.format))


@packages.command("add-registry")
@click.argument("registry_name")
@click.option("--url", required=True, help="Registry URL.")
@click.option(
    "--scope", "-s", multiple=True, required=True, help="Package scope (can specify multiple)."
)
@handle_unity_errors
def add_registry(registry_name: str, url: str, scope: tuple):
    """Add a scoped registry.

    \b
    Examples:
        unity-mcp packages add-registry OpenUPM --url https://package.openupm.com --scope com.cysharp --scope com.neuecc
    """
    config = get_config()
    result = run_command(
        "manage_packages",
        {
            "action": "add_registry",
            "name": registry_name,
            "url": url,
            "scopes": list(scope),
        },
        config,
    )
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Registry added: {registry_name}")


@packages.command("remove-registry")
@click.argument("registry_name")
@handle_unity_errors
def remove_registry(registry_name: str):
    """Remove a scoped registry.

    \b
    Examples:
        unity-mcp packages remove-registry OpenUPM
    """
    config = get_config()
    result = run_command(
        "manage_packages",
        {
            "action": "remove_registry",
            "name": registry_name,
        },
        config,
    )
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Registry removed: {registry_name}")


@packages.command("ping")
@handle_unity_errors
def ping():
    """Check package manager status.

    \b
    Examples:
        unity-mcp packages ping
    """
    config = get_config()
    result = run_command("manage_packages", {"action": "ping"}, config)
    click.echo(format_output(result, config.format))

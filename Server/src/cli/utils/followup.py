"""Render follow-up commands against the effective connection and project guard."""

import os
import re
import shlex
from collections.abc import Sequence
from dataclasses import replace

from cli.utils.config import CLIConfig
from cli.utils.project_context import exact_hash
from models.mutation_id import job_status_action
from transport.followup_target import needs_followup_target


_POWERSHELL_QUOTES = str.maketrans({char: char * 2 for char in "\u0027\u2018\u2019\u201a\u201b"})
_INSPECT = (
    "Inspect the original Editor before continuing. The accepting project could not be verified."
)


def bind_followup_owner(
    command: str, params: dict, result: dict, config: CLIConfig, header: str | None
) -> dict:
    """Bind only actionable responses, using dispatch evidence outside the handler body."""
    if not needs_followup_target(command, params):
        return result
    from cli.utils.instance_inventory import has_bound_selector

    data = result.get("data")
    if not isinstance(data, dict):
        return result
    if command == "get_test_job":
        from services.test_selectors import TERMINAL_TEST_STATUSES

        control = data.get("native_control")
        if (
            not isinstance(control, dict)
            or control.get("released") is not False
            or not isinstance(data.get("status"), str)
            or data["status"] not in TERMINAL_TEST_STATUSES
        ):
            return result
    elif command == "manage_scene":
        if data.get("scanComplete") is not False:
            return result
    elif (
        command == "manage_packages"
        and params.get("action") in ("list_packages", "search_packages")
        and result.get("success") is True
        and result.get("_mcp_status") != "pending"
    ):
        return result
    elif not data.get("job_id") and not (
        result.get("success") is False
        and (
            data.get("reason") == "outcome_unknown"
            or data.get("dispatch") == "dispatched"
            and data.get("phase") == "result_delivery"
        )
    ):
        return result

    # A handler cannot supply an accepting hash or a command to replay. A
    # malformed/conflicting header also invalidates the fixed-selector fallback.
    result = dict(result)
    result.pop("next_command", None)
    fixed = config.unity_instance if has_bound_selector(config) else None
    owner = fixed
    if header is not None:
        target = exact_hash(header)
        requested = exact_hash(config.unity_instance)
        if not target or target != header.lower() or (requested or fixed) and requested != target:
            owner = None
        else:
            owner = fixed or target
    return {**result, "unity_instance": owner}


def job_followup(
    config: CLIConfig, result: dict, arguments: Sequence[str], prefix: str = "Poll with: "
) -> tuple[dict, str | None]:
    """Provide the same replayable command or manual inspection advice in every format."""
    owner = result.get("unity_instance")
    if owner:
        command = followup_command(replace(config, unity_instance=owner), arguments)
        if config.format == "json":
            return {**result, "next_command": command}, None
        return result, prefix + command
    if config.format == "json":
        return {**result, "hint": _INSPECT}, None
    return result, _INSPECT


def print_job_result(
    config: CLIConfig,
    result: dict,
    arguments: Sequence[str],
    prefix: str,
    *,
    completed: str | None = None,
    observe_failure: bool = False,
) -> None:
    """Render one start response and its optional job guidance."""
    import click
    from cli.utils.output import format_output, print_info, print_success

    data = result.get("data")
    job_id = data.get("job_id") if isinstance(data, dict) else None
    guidance = None
    if isinstance(job_id, str) and job_id.strip() and (result.get("success") or observe_failure):
        result, guidance = job_followup(config, result, [*arguments, job_id], prefix)
    click.echo(format_output(result, config.format))
    if guidance:
        print_info(guidance)
    elif not job_id and completed and result.get("success") and config.format != "json":
        print_success(completed)


def recover_job_followup(config: CLIConfig, result: dict, group: str) -> dict:
    """Keep a lost reply's ID, but never publish an unbound status action."""
    from cli.utils.instance_inventory import has_bound_selector

    data = result["data"]
    owner = result.get(
        "unity_instance", config.unity_instance if has_bound_selector(config) else None
    )
    if not owner:
        data = {key: value for key, value in data.items() if key != "next_action"}
        return {**result, "data": data, "hint": _INSPECT}
    command = followup_command(
        replace(config, unity_instance=owner), [group, "status", data["job_id"]]
    )
    action = job_status_action(data["next_action"]["tool"], data["job_id"], owner)
    data = {**data, "next_action": {**action, "unity_instance": owner}}
    return {**result, "data": data, "unity_instance": owner, "next_command": command}


def followup_command(config: CLIConfig, arguments: Sequence[str]) -> str:
    """Freeze resolved context settings; quote for PowerShell on Windows or POSIX shells."""
    command = [
        "unity-mcp",
        "--no-project-context",
        "--host",
        config.host,
        "--port",
        str(config.port),
        "--timeout",
        str(config.timeout),
        "--format",
        config.format,
    ]
    if config.unity_instance:
        command.extend(["--instance", config.unity_instance])
    if config.expected_project_root is not None:
        command.extend(["--expect-project", config.expected_project_root])
    if config.verbose:
        command.append("--verbose")
    command.extend(arguments)
    if os.name == "nt":
        # PowerShell escapes a literal apostrophe by doubling it inside single quotes.
        return " ".join(
            value
            if re.fullmatch(r"[A-Za-z0-9_./:-]+", value)
            else "'" + value.translate(_POWERSHELL_QUOTES) + "'"
            for value in command
        )
    return shlex.join(command)

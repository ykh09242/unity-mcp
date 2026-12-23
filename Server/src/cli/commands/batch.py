"""Batch CLI commands for executing multiple Unity operations efficiently."""

import sys
import json
import click
from typing import Optional, Any

from core.batch_limits import ABSOLUTE_MAX_COMMANDS_PER_BATCH
from cli.utils.config import get_config
from cli.utils.output import format_output, print_error, print_success, print_info
from cli.utils.connection import run_command, handle_unity_errors
from cli.utils.parsers import (
    admit_json_inputs,
    parse_json_dict_or_exit,
    parse_batch_commands,
    refuse_blank,
)
from cli.utils.input_errors import CLIInputError


@click.group()
def batch():
    """Batch operations - execute multiple commands efficiently."""
    pass


def _batch_commands(value: str) -> list[Any]:
    commands = parse_batch_commands(value)
    if len(commands) > ABSOLUTE_MAX_COMMANDS_PER_BATCH:
        raise CLIInputError(
            "invalid_batch_size",
            f"Maximum {ABSOLUTE_MAX_COMMANDS_PER_BATCH} commands per batch, got {len(commands)}",
        )
    return commands


def _preview_commands(file: str) -> list[dict]:
    source = admit_json_inputs(commands="@" + file)["commands"]
    commands = _batch_commands(source)
    if not commands or any(
        not isinstance(row, dict)
        or not isinstance(row.get("tool"), str)
        or not row["tool"].strip()
        or not isinstance(row.get("params", {}), dict)
        for row in commands
    ):
        raise CLIInputError(
            "invalid_batch_commands", "Expected commands with a tool name and object parameters."
        )
    return commands


def _require_target_preview(reply: dict, commands: list[dict]) -> dict:
    from services.batch_preview_receipt import preview_reply_is_exact

    if reply.get("success") is True and preview_reply_is_exact(reply, commands, "targets"):
        return reply["data"]["preview"]
    raise CLIInputError(
        "invalid_batch_preview",
        "Expected a complete target preview for these commands. Run batch preview with --format json.",
    )


@batch.command("preview")
@click.argument("file", type=click.Path(resolve_path=True, readable=False))
@handle_unity_errors
def batch_preview(file: str):
    """Check the concrete targets in FILE. Use --format json to save the receipt."""
    commands = _preview_commands(file)
    config = get_config()
    result = run_command(
        "batch_validate", {"commands": commands, "previewScope": "targets"}, config
    )
    _require_target_preview(result, commands)
    click.echo(format_output(result, config.format))


@batch.command("apply")
@click.argument("file", type=click.Path(resolve_path=True, readable=False))
@click.option(
    "--preview",
    required=True,
    type=click.Path(resolve_path=True, readable=False),
    help="JSON receipt from batch preview.",
)
@handle_unity_errors
def batch_apply(file: str, preview: str):
    """Apply FILE after the Editor rechecks its signed target preview."""
    commands = _preview_commands(file)
    source = admit_json_inputs(receipt="@" + preview)["receipt"]
    guard = _require_target_preview(parse_json_dict_or_exit(source, "preview"), commands)
    config = get_config()
    result = run_command("batch_apply_preview", {"commands": commands, "preview": guard}, config)
    click.echo(format_output(result, config.format))


@batch.command("run")
@click.argument("file", type=click.Path(resolve_path=True, readable=False))
@click.option(
    "--parallel",
    is_flag=True,
    help="Request parallel execution; the Editor currently runs sequentially.",
)
@click.option("--fail-fast", is_flag=True, help="Stop on first failure.")
@handle_unity_errors
def batch_run(file: str, parallel: bool, fail_fast: bool):
    """Execute commands from a JSON file.

    The JSON file should contain an array of command objects with 'tool' and 'params' keys.

    \b
    File format:
        [
            {"tool": "manage_gameobject", "params": {"action": "create", "name": "Cube1"}},
            {"tool": "manage_gameobject", "params": {"action": "create", "name": "Cube2"}},
            {"tool": "manage_components", "params": {"action": "add", "target": "Cube1", "componentType": "Rigidbody"}}
        ]

    \b
    Examples:
        unity-mcp batch run commands.json
        unity-mcp batch run setup.json --parallel
        unity-mcp batch run critical.json --fail-fast
    """
    config = get_config()

    commands_json = admit_json_inputs(commands_json="@" + file)["commands_json"]
    commands = _batch_commands(commands_json)

    params: dict[str, Any] = {"commands": commands}
    if parallel:
        params["parallel"] = True
    if fail_fast:
        params["failFast"] = True

    if config.format == "text":
        click.echo(f"Executing {len(commands)} commands...")

    result = run_command("batch_execute", params, config)
    click.echo(format_output(result, config.format))

    if config.format == "text" and isinstance(result, dict):
        data = result.get("data") or {}
        results = data.get("results", [])
        succeeded = sum(1 for r in results if r.get("callSucceeded", r.get("success", False)))
        failed = len(results) - succeeded

        if failed == 0:
            print_success(f"All {succeeded} commands completed successfully")
        else:
            print_info(f"{succeeded} succeeded, {failed} failed")


@batch.command("inline")
@click.argument("commands_json")
@click.option(
    "--parallel",
    is_flag=True,
    help="Request parallel execution; the Editor currently runs sequentially.",
)
@click.option("--fail-fast", is_flag=True, help="Stop on first failure.")
@handle_unity_errors
def batch_inline(commands_json: str, parallel: bool, fail_fast: bool):
    """Execute commands from inline JSON.

    \b
    Examples:
        unity-mcp batch inline '[{"tool": "manage_scene", "params": {"action": "get_active"}}]'

        unity-mcp batch inline '[
            {"tool": "manage_gameobject", "params": {"action": "create", "name": "A", "primitiveType": "Cube"}},
            {"tool": "manage_gameobject", "params": {"action": "create", "name": "B", "primitiveType": "Sphere"}}
        ]'

    JSON input also accepts @file or -/@- stdin.
    """
    commands_json = admit_json_inputs(commands_json=commands_json)["commands_json"]

    config = get_config()

    commands = _batch_commands(commands_json)

    params: dict[str, Any] = {"commands": commands}
    if parallel:
        params["parallel"] = True
    if fail_fast:
        params["failFast"] = True

    result = run_command("batch_execute", params, config)
    click.echo(format_output(result, config.format))


@batch.command("template")
@click.option(
    "--output",
    "-o",
    type=click.Path(),
    callback=refuse_blank,
    help="Output file (default: stdout)",
)
def batch_template(output: Optional[str]):
    """Generate a sample batch commands file.

    \b
    Examples:
        unity-mcp batch template > commands.json
        unity-mcp batch template -o my_batch.json
    """
    template = [
        {"tool": "manage_scene", "params": {"action": "get_active"}},
        {
            "tool": "manage_gameobject",
            "params": {
                "action": "create",
                "name": "BatchCube",
                "primitiveType": "Cube",
                "position": [0, 1, 0],
            },
        },
        {
            "tool": "manage_components",
            "params": {"action": "add", "target": "BatchCube", "componentType": "Rigidbody"},
        },
        {
            "tool": "manage_gameobject",
            "params": {"action": "modify", "target": "BatchCube", "position": [0, 5, 0]},
        },
    ]

    json_output = json.dumps(template, indent=2)

    if output is not None:
        try:
            with open(output, "w", encoding="utf-8") as f:
                f.write(json_output)
        except OSError as e:
            print_error(f"Error writing template file: {e}")
            sys.exit(1)
        print_success(f"Template written to: {output}")
    else:
        click.echo(json_output)

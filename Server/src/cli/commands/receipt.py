"""Optional execution receipt commands for local HTTP native operations."""

import click

from cli.utils.config import get_config
from cli.utils.connection import (
    UnityCommandError,
    UnityConnectionError,
    handle_unity_errors,
    run_command,
)
from cli.utils.execution_receipts import (
    execution_options,
    lookup_parameters,
    run_receipted_command,
    valid_control_response,
)
from cli.utils.input_errors import CLIInputError
from cli.utils.output import format_output
from cli.utils.parsers import admit_raw_json_args, native_json_params
from services.execution_receipt_identity import JsonValue


@click.group("receipt")
def receipt() -> None:
    """Inspect execution records or explicitly protect one native command."""


def render_raw_control(params: dict[str, JsonValue]) -> None:
    """Validate raw lookup selectors without changing the original wire request."""
    expected = params
    if params.get("action") == "get":
        store = params.get("store_id")
        project = params.get("project_hash")
        receipt_id = params.get("receipt_id")
        key = params.get("idempotency_key")
        include_result = params.get("include_result", False)
        if not (
            isinstance(store, str)
            and isinstance(project, str)
            and (receipt_id is None or isinstance(receipt_id, str))
            and (key is None or isinstance(key, str))
            and isinstance(include_result, bool)
        ):
            raise CLIInputError("invalid_receipt_lookup", "Invalid execution receipt lookup.")
        expected = lookup_parameters(store, project, receipt_id, key, include_result)
    render_control(params, expected=expected)


def render_control(
    params: dict[str, JsonValue], *, expected: dict[str, JsonValue] | None = None
) -> None:
    """Use the same response checks for receipt commands and raw REST controls."""
    try:
        result = run_command("get_execution_receipt", params, get_config())
    except (UnityCommandError, UnityConnectionError):
        # A failed transport can carry an unverified response body.
        raise CLIInputError(
            "receipt_control_failed", "The server could not confirm the execution receipt request."
        ) from None
    if not valid_control_response(result, params if expected is None else expected):
        raise CLIInputError(
            "invalid_receipt_response",
            "The server did not return a matching execution receipt response.",
        )
    if result.get("isError") is True:
        click.echo(
            format_output(
                {"isError": True, "success": False, "error": "Execution receipt request failed."},
                get_config().format,
            )
        )
        raise click.exceptions.Exit(1)
    envelope = {
        key: result[key]
        for key in ("content", "structuredContent", "isError", "resultType")
        if key in result
    }
    click.echo(format_output(envelope, get_config().format, detailed_lists=True))


@receipt.command("describe")
@handle_unity_errors
def describe() -> None:
    """Inspect authenticated store availability without a connected Editor."""
    render_control({"action": "describe"})


@receipt.command("get")
@click.option("--store-id", required=True, help="Store ID returned by receipt describe.")
@click.option("--project-hash", required=True, help="Original full 16-character project hash.")
@click.option("--receipt-id", default=None, help="The original 32-character receipt ID.")
@click.option("--idempotency-key", default=None, help="The original case-sensitive request key.")
@click.option("--include-result", is_flag=True, help="Request retained result data when available.")
@handle_unity_errors
def get_receipt(
    store_id: str,
    project_hash: str,
    receipt_id: str | None,
    idempotency_key: str | None,
    include_result: bool,
) -> None:
    """Read observed status; unknown never means a command can be replayed."""
    params = lookup_parameters(store_id, project_hash, receipt_id, idempotency_key, include_result)
    render_control(params)


@receipt.command("execute")
@click.option("--store-id", required=True, help="Store ID returned by receipt describe.")
@click.option(
    "--idempotency-key", required=True, help="Unique stable 16..128-character request key."
)
@click.option("--retain-result", is_flag=True, help="Explicitly retain bounded public result data.")
@click.argument("command")
@click.argument("params", nargs=-1)
@handle_unity_errors
def execute(
    store_id: str, idempotency_key: str, retain_result: bool, command: str, params: tuple[str, ...]
) -> None:
    """Protect one native COMMAND, using raw JSON, @file, or -/@- stdin.

    Requires a full --instance hash and an explicitly enabled server store.
    It checks store availability first, never resends, and never falls back.
    """
    config = get_config()
    options = execution_options(config, store_id, idempotency_key, retain_result)
    try:
        parsed = native_json_params(command, admit_raw_json_args(params))
    except (ValueError, RecursionError):
        raise CLIInputError(
            "invalid_json_params", "Receipt command params must be finite JSON."
        ) from None
    match parsed:
        case dict():
            result = run_receipted_command(command, parsed, config, options)
        case _:
            raise CLIInputError(
                "invalid_json_params", "Receipt command params must be a JSON object."
            )
    click.echo(format_output(result, config.format, show_success_message=True))
    if config.format == "text":
        click.echo(format_output({"execution_receipt": result["execution_receipt"]}))

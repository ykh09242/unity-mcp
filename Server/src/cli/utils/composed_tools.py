"""Bounded public MCP calls for server-owned script quality and verification handles."""

import json
import re
from time import monotonic

import anyio
import click
from mcp.shared.exceptions import MCPError
from mcp_types import INVALID_PARAMS, INVALID_REQUEST, METHOD_NOT_FOUND
from pydantic import ValidationError

from cli.utils.config import get_config
from cli.utils.connection import (
    UnityCommandError,
    UnityConnectionError,
    _auth_headers,
    valid_project_target,
)
from cli.utils.doctor_connection import (
    DiagnosticClient,
    DiagnosticLimit,
    DoctorHttpFactory,
    _endpoint,
)
from cli.utils.input_errors import CLIInputError
from cli.utils.output import format_output, print_error
from cli.utils.parsers import admit_json_inputs
from cli.utils.tool_description import _checked_json
from models.doctor import EXACT_TARGET_PATTERN
from models.script_quality import parse_quality_options
from models.verification import parse_verification_options
from transport.command_timeout import MAX_COMMAND_TIMEOUT
from transport.local_project_context import project_root_digest


class ComposedTransportError(UnityConnectionError):
    """Fixed diagnostic for a transport failure at a known call phase."""

    def __init__(self, attempted):
        if attempted:
            self.code = "mcp_outcome_unknown"
            message = (
                "MCP request outcome is unknown. Inspect the selected server and "
                "existing job IDs before any retry."
            )
        else:
            self.code = "mcp_request_not_sent"
            message = "MCP setup failed. No tool request was sent."
        super().__init__(message)


def _public_refusal(message):
    """Keep the server's reason without reflecting its instance inventory or exception details."""
    public = "".join(char if char.isprintable() else " " for char in message[:1000]).strip()
    lowered = public.lower()
    if lowered.startswith(
        ("explicit_unity_target_unavailable", "instance '", "no running unity instance matches")
    ):
        return (
            "explicit_unity_target_unavailable",
            "The selected Unity instance is unavailable. Read mcpforunity://instances.",
        )
    if lowered.startswith("unknown tool:"):
        return "mcp_tool_unavailable", "This MCP tool is unavailable on the selected server."
    if lowered.startswith("tool is disabled or unavailable for this unity instance"):
        return "mcp_tool_unavailable", "Tool is disabled or unavailable for this Unity instance."
    if lowered.startswith(("invalid arguments for tool", "invalid tool arguments")):
        return "mcp_invalid_arguments", public
    if lowered.startswith("error calling tool"):
        return "mcp_tool_error", "MCP tool failed while handling the request."
    return "mcp_tool_error", public or "MCP tool rejected the request."


def _structured_failure(wire):
    if isinstance(wire, dict) and wire.get("success") is False:
        _checked_json(wire)
        return UnityCommandError(wire)
    return None


def _tool_failure(result):
    wire = result.structured_content
    message = ""
    if len(result.content) == 1 and getattr(result.content[0], "type", None) == "text":
        message = result.content[0].text
    if wire is None and message.lstrip().startswith("{"):
        try:
            wire = json.loads(message)
        except (ValueError, RecursionError):
            pass
        message = ""
    try:
        if failure := _structured_failure(wire):
            return failure
    except DiagnosticLimit:
        # A malformed diagnostic does not change the server's explicit failure marker.
        pass
    code, public = _public_refusal(message)
    return UnityCommandError({"success": False, "code": code, "error": public})


def _options(name, action, options):
    parser = {
        "manage_script_quality": parse_quality_options,
        "manage_verification": parse_verification_options,
    }.get(name)
    if parser is None:
        raise CLIInputError("invalid_composition_tool", "Unsupported composed tool.")
    try:
        return parser(action, options).model_dump(exclude_none=True)
    except (ValidationError, ValueError):
        raise CLIInputError(
            "invalid_composition_options", "Options do not match this action's schema."
        ) from None


def echo_composed_tool(name, action, options):
    options = admit_json_inputs(options=options)["options"]
    try:
        parsed = json.loads(options)
    except (ValueError, RecursionError):
        raise CLIInputError(
            "invalid_composition_options", "Options must be one JSON object."
        ) from None
    validated = _options(name, action, parsed)
    config = get_config()
    try:
        result = run_composed_tool(name, action, validated, config)
    except ComposedTransportError as error:
        if config.format == "json":
            click.echo(
                format_output({"success": False, "code": error.code, "error": str(error)}, "json")
            )
        else:
            print_error(str(error))
        raise click.exceptions.Exit(1) from None
    click.echo(format_output(result, config.format))


async def send_composed_tool(name, action, options, config):
    options = _options(name, action, options)
    if config.expected_project_root is not None:
        digest = project_root_digest(config.expected_project_root)
        if not valid_project_target(config) or digest is None:
            raise CLIInputError(
                "invalid_composition_target",
                "Project context requires a local server, a complete instance hash and an absolute project root.",
            )
        # Older servers reject unknown action options before creating jobs or dispatching to Unity.
        options["expected_project"] = {
            "unity_instance": config.unity_instance,
            "expected_project_root_sha256": digest,
        }
    elif not re.fullmatch(EXACT_TARGET_PATTERN, config.unity_instance or ""):
        raise CLIInputError(
            "invalid_composition_target",
            "Use --instance with the exact Name@hash target and a valid server address.",
        )
    if _endpoint(config) is None:
        raise CLIInputError("invalid_composition_target", "Use a valid server address.")
    deadline = anyio.current_time() + min(config.timeout, MAX_COMMAND_TIMEOUT)
    factory = DoctorHttpFactory(deadline=deadline)
    attempted = False
    rpc_error = None
    try:
        with anyio.fail_after(max(0.001, deadline - anyio.current_time())):
            headers = await anyio.to_thread.run_sync(_auth_headers, config, abandon_on_cancel=True)
        with anyio.fail_after(max(0.001, deadline + 1 - anyio.current_time())):
            # Legacy MCP wire avoids automatic schema negotiation re-dispatch.
            async with DiagnosticClient(config, "legacy", factory, headers) as client:
                with anyio.fail_after(max(0.001, deadline - anyio.current_time())):
                    requested = (
                        monotonic()
                        if name == "manage_verification" and action == "report"
                        else None
                    )
                    attempted = True
                    try:
                        result = await client.call_tool_mcp(
                            name,
                            {
                                "action": action,
                                "options": options,
                                "unity_instance": config.unity_instance,
                            },
                        )
                    except MCPError as error:
                        # Classify the direct SDK reply after the connection context exits.
                        rpc_error = error
                    response_ms = (
                        (monotonic() - requested) * 1000 if requested is not None else None
                    )
        if rpc_error is not None:
            code, public = _public_refusal(rpc_error.message)
            if rpc_error.code == METHOD_NOT_FOUND:
                code, public = _public_refusal("Unknown tool:")
            elif rpc_error.code == INVALID_REQUEST:
                code, public = "mcp_invalid_arguments", "Invalid MCP request."
            elif rpc_error.code != INVALID_PARAMS or code == "mcp_tool_error":
                raise ComposedTransportError(attempted)
            raise UnityCommandError({"success": False, "code": code, "error": public})
        if result.is_error:
            raise _tool_failure(result)
        wire = result.structured_content
        if (
            wire is None
            and len(result.content) == 1
            and getattr(result.content[0], "type", None) == "text"
        ):
            wire = json.loads(result.content[0].text)
        if failure := _structured_failure(wire):
            raise failure
        _checked_json(wire)
        if not isinstance(wire, dict) or wire.get("success") is not True:
            raise ValueError("invalid_composition_result")
        if (
            response_ms is not None
            and isinstance(wire.get("data"), dict)
            and isinstance(wire["data"].get("timing"), dict)
        ):
            wire["data"]["timing"]["client_report_roundtrip_ms"] = response_ms
        return wire
    except (UnityCommandError, ComposedTransportError):
        raise
    except Exception:  # noqa: BROAD_EXCEPT_OK -- redact untrusted transport failures at the CLI boundary.
        raise ComposedTransportError(attempted) from None


def run_composed_tool(name, action, options, config):
    return anyio.run(send_composed_tool, name, action, options, config)

"""Bounded MCP SDK inventory for ``tool list --advertised``."""

from dataclasses import replace

import anyio

from cli.utils.config import CLIConfig
from cli.utils.connection import (
    UnityCommandError,
    UnityConnectionError,
    _auth_headers,
    valid_project_target,
    warn_if_remote_host,
)
from cli.utils.doctor_connection import (
    DiagnosticClient,
    DoctorHttpFactory,
    ProjectGuardError,
    _cause,
    _endpoint,
    read_guarded_project,
)
from cli.utils.input_errors import CLIInputError
from cli.utils.tool_description import (
    _CLEANUP_GRACE_SECONDS,
    _MESSAGE_BYTES,
    _READ_TIMEOUT_SECONDS,
    _TOTAL_BYTES,
    _checked_json,
    _open_diagnostic_client,
    _remaining,
)
from cli.utils.tool_inventory import collect_stable_tools, public_tool_fields

_GUARD_MESSAGES = {
    "project_mismatch": "The selected Editor belongs to a different local project.",
    "wrong_target": "The server did not confirm the requested Editor.",
    "project_guard_unsupported": "The server does not support local project verification. Update the selected server.",
    "project_guard_unavailable": "The selected Editor could not verify the expected local project.",
    "project_selection_changed": "The selected Editor changed while listing tools. Retry the listing.",
    "auth_required": "Authentication is required to confirm the selected Editor.",
}


async def list_advertised_tools(config: CLIConfig) -> dict:
    """Read the advertised inventory and report the consistency of the contributing pages."""
    guarded = config.expected_project_root is not None
    if guarded and not valid_project_target(config):
        raise CLIInputError(
            "invalid_project_target",
            "Project context requires a local server and a complete explicit instance hash.",
        )
    if _endpoint(config) is None:
        raise CLIInputError("invalid_endpoint", "Select a valid Unity MCP HTTP server endpoint.")
    warn_if_remote_host(config)
    deadline = anyio.current_time() + min(config.timeout, _READ_TIMEOUT_SECONDS)
    factory = DoctorHttpFactory(
        response_limit=_MESSAGE_BYTES, total_limit=_TOTAL_BYTES, deadline=deadline
    )
    guard_failure = None
    try:
        with anyio.fail_after(_remaining(deadline)):
            headers = await anyio.to_thread.run_sync(_auth_headers, config, abandon_on_cancel=True)
    except (UnityConnectionError, OSError, UnicodeError, TimeoutError):
        raise UnityConnectionError(
            "Could not prepare authentication for the Unity MCP server."
        ) from None

    try:
        client = DiagnosticClient(config, "auto", factory, headers)
        with anyio.fail_after(_remaining(deadline) + _CLEANUP_GRACE_SECONDS) as maximum_scope:
            async with _open_diagnostic_client(client, deadline):
                try:
                    with anyio.fail_after(_remaining(deadline)):
                        selection = (
                            await read_guarded_project(client, config, "auto") if guarded else None
                        )
                        target = (
                            selection.instance_id
                            if selection is not None
                            else config.unity_instance
                        )
                        meta = {"unity_instance": target} if target else None
                        bound = replace(config, unity_instance=target)

                        async def confirm_selection():
                            if await read_guarded_project(client, bound, "auto") != selection:
                                raise ProjectGuardError(
                                    "project_selection_changed", 3, "retry_later"
                                )

                        listed, consistency = await collect_stable_tools(
                            client,
                            meta,
                            deadline,
                            confirm_selection=confirm_selection if guarded else None,
                        )
                        tools = [
                            _checked_json(
                                public_tool_fields(
                                    tool.model_dump(by_alias=True, exclude_none=True)
                                )
                            )
                            for tool in listed.values()
                        ]
                        protocol = client.protocol_version
                except ProjectGuardError as error:
                    guard_failure = error
                finally:
                    maximum_scope.deadline = min(
                        maximum_scope.deadline,
                        anyio.current_time() + _CLEANUP_GRACE_SECONDS,
                    )
    except Exception as error:  # noqa: BROAD_EXCEPT_OK -- translate SDK and transport failures without remote text.
        reason, _, _ = factory.failure or _cause(error)
        if reason in {"diagnostic_limit", "deadline"}:
            raise UnityCommandError(
                {
                    "success": False,
                    "code": "advertised_listing_incomplete",
                    "error": "The server tool list did not stabilize or finish within the inventory limits. Retry the listing.",
                }
            ) from None
        raise UnityConnectionError(
            "Could not read the advertised tools from the Unity MCP server."
        ) from None

    if guard_failure is not None:
        raise UnityCommandError(
            {
                "success": False,
                "code": guard_failure.reason,
                "error": _GUARD_MESSAGES[guard_failure.reason],
                "next_action": guard_failure.next_action,
            }
        )
    return {
        "success": True,
        "scope": "selected_project" if config.unity_instance else "sdk_session",
        "requested_instance": config.unity_instance,
        "observed_protocol": protocol,
        "consistency": consistency,
        "total": len(tools),
        "tools": tools,
    }

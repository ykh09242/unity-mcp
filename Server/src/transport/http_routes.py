"""Install the HTTP control routes against one explicitly owned server runtime."""

from __future__ import annotations

import asyncio
import logging
import time
from collections.abc import Awaitable, Callable
from functools import partial
from typing import Any

from fastmcp import FastMCP
from starlette.requests import Request
from starlette.responses import JSONResponse

from core.config import config
from core.server_build import RUNNING_SERVER
from models.response_limits import bound_response
from services.tools.response_work import needs_response_worker, response_work
from models.connection_diagnosis import no_unity_instances_response
from core.server_runtime import ServerRuntime
from services.addressable_prefab import prefab_parameters
from services.addressable_snapshot import SNAPSHOT_ACTIONS, rest_snapshot_parameters
from services.custom_command_input import custom_call
from services.custom_tool_service import run_project_discovery
from services.execution_receipt_context import execution_owner
from services.execution_receipt_identity import ReceiptConflict, ReceiptInvalid
from services.test_selectors import (
    TestCapabilityUnavailable,
    bind_supported_test_start,
    is_test_cleanup,
    project_test_start,
    test_start_recovery,
    validate_test_selectors,
)
from transport.blender_timeout import SERVER_RESPONSE_GRACE
from transport.command_timeout import requested_command_timeout
from transport.execution_receipts import encode_command_response, rest_receipt_control
from transport.followup_target import needs_followup_target
from transport.local_http_target import (
    addresses_job,
    configured_default,
    job_project_hash,
    matching_sessions,
    normalize_instance_token as _normalize_instance_token,
    select_local_session as _select_local_session,
)
from transport.local_project_context import (
    ContextCommand,
    InventoryTarget,
    LocalProjectContext,
    full_hash,
    project_root_digest,
    local_project_context,
)
from transport.local_server_lifecycle import request_local_shutdown
from transport.models import SessionList
from transport.plugin_hub import (
    CommandNotDispatchedError,
    PluginHub,
    _CommandBudget,
    _HttpRequestBudget,
    http_request_budget,
    command_outcome_unknown,
)
from transport.rest_command_input import (
    InputFailure,
    ReceiptedCommand,
    RestCommandInput,
    RestEnvelope,
)

logger = logging.getLogger("mcp-for-unity-server")


def _rest_budget(started_at, command, params, *, custom, admission_timeout=None):
    if not custom and command.casefold() == "refresh_unity":
        deadline = started_at + (requested_command_timeout(params) or PluginHub.COMMAND_TIMEOUT)
        scope = asyncio.timeout_at(deadline)
        budget = _CommandBudget(
            deadline + SERVER_RESPONSE_GRACE, command=command, admission=(deadline, scope)
        )
    elif admission_timeout is not None:
        native, response = PluginHub._command_timeouts(command, params)
        deadline = started_at + min(
            admission_timeout, native, requested_command_timeout(params) or native
        )
        scope = asyncio.timeout_at(deadline)
        budget = _CommandBudget(
            started_at + response,
            command=command,
            admission=(deadline, scope),
            test_start=command.casefold() == "run_tests",
        )
    else:
        budget = _CommandBudget(started_at + PluginHub._command_timeouts(command, params)[1])
        scope = asyncio.timeout_at(budget.expires_at)
    return _HttpRequestBudget(started_at, budget, scope)


def _accepting_headers(session_hash):
    """Use the dispatch selection, never a handler-supplied target or a later inventory."""
    if session_hash and full_hash(session_hash) == session_hash.lower():
        return {"X-Unity-MCP-Accepting-Instance": session_hash}
    return {}


def _command_timeout_response(budget, command):
    evidence = budget.execution_evidence()
    target = evidence.accepting_instance if evidence.dispatched else None
    return JSONResponse(
        bound_response(budget.timeout_response(command)), headers=_accepting_headers(target)
    )


async def _command_response(result, headers=None, *, model=False, command=None):
    def encode():
        payload = result.model_dump() if model else result
        return JSONResponse(bound_response(payload, command=command), headers=headers)

    return await encode_command_response(encode, large=needs_response_worker(result))


async def _read_inventory_target(request: Request) -> InventoryTarget | JSONResponse:
    body = bytearray()
    async for chunk in request.stream():
        if len(body) + len(chunk) > 4096:
            return JSONResponse({"success": False}, status_code=413)
        body.extend(chunk)
    try:
        return InventoryTarget.model_validate_json(body)
    except ValueError:
        return JSONResponse({"success": False}, status_code=400)


def _local_target_refusal(
    sessions: SessionList, instance_token: str | None, *, job_target: bool = False
) -> JSONResponse:
    """Expose selectable IDs without dispatching an ambiguous or absent target."""
    default = configured_default() if instance_token is None else None
    matches = matching_sessions(sessions, instance_token, default=default, job_target=job_target)
    if instance_token is None:
        instance_token = default
    if instance_token is not None and (not isinstance(instance_token, str) or not instance_token):
        return JSONResponse(
            {
                "success": False,
                "error": "Unity instance must be a nonempty string or null",
                "data": {"dispatch": "not_dispatched"},
            },
            status_code=400,
        )
    exists = not instance_token or bool(matches)
    instance_name, _ = _normalize_instance_token(instance_token)
    conflicting_name = bool(
        instance_token
        and "@" in instance_token
        and any(details.project != instance_name for _, details in matches)
    )
    if conflicting_name:
        error = (
            "Unity instance name and hash do not match; copy the complete Name@hash from discovery."
        )
    else:
        error = (
            "Multiple Unity instances match or no target was selected; supply an exact --instance hash."
            if exists
            else f"Unity instance '{instance_token}' not found"
        )
    return JSONResponse(
        {
            "success": False,
            "error": error,
            "data": {
                "dispatch": "not_dispatched",
                "available_instances": [
                    f"{details.project}@{details.hash}" for details in sessions.sessions.values()
                ],
            },
        },
        status_code=409 if exists else 404,
    )


def install_http_routes(
    mcp: FastMCP,
    runtime: ServerRuntime,
    *,
    managed_instance_token: str | None,
    resolve_project_id_for_unity_instance: Callable[[str | None], str | None],
    execute_receipted_rest: Callable[..., Awaitable[JSONResponse]],
    server_version: Callable[[], str],
) -> None:
    """Capture this server's owners and explicit compatibility callbacks once."""

    @mcp.custom_route("/api/reference-graph", methods=["POST"])
    async def reference_graph_operations_route(request: Request) -> JSONResponse:
        from services.reference_graph.http import handle

        service = runtime.reference_graph
        if service is None:
            return JSONResponse(
                {"success": False, "error": "reference_graph_unavailable"}, status_code=503
            )
        return await handle(request, service)

    @mcp.custom_route("/health", methods=["GET"])
    async def health_http(_: Request) -> JSONResponse:
        return JSONResponse(
            {
                "status": "healthy",
                "timestamp": time.time(),
                "version": server_version(),
                "server_build": RUNNING_SERVER.command_metadata(),
                "message": "Unity MCP (ykh09242) server is running",
            }
        )

    @mcp.custom_route("/api/auth/login-url", methods=["GET"])
    async def auth_login_url(_: Request) -> JSONResponse:
        """Return the login URL for users to obtain/manage API keys."""
        if not config.api_key_login_url:
            return JSONResponse(
                {
                    "success": False,
                    "error": "API key management not configured. Contact your server administrator.",
                },
                status_code=404,
            )
        return JSONResponse(
            {
                "success": True,
                "login_url": config.api_key_login_url,
            }
        )

    # Only expose CLI routes if running locally (not in remote hosted mode)
    if not config.http_remote_hosted:
        command_inputs = RestCommandInput()

        async def parsed_rest_command(request, path, forward, execute):
            async with command_inputs.parse(
                request, guarded=path == "/api/context-command"
            ) as parsed:
                if isinstance(parsed, InputFailure):
                    return parsed.response()
                return await dispatch_rest_command(parsed, request, path, forward, execute)

        async def dispatch_rest_command(body: RestEnvelope, request, path, forward, execute):
            command_body = body.body if isinstance(body, ReceiptedCommand) else body
            command = command_body["type"] if isinstance(command_body, dict) else command_body.type
            params = (
                command_body.get("params", {})
                if isinstance(command_body, dict)
                else command_body.params
            )
            if command.casefold() == "run_tests" and (error := validate_test_selectors(params)):
                return JSONResponse(
                    {
                        "success": False,
                        "code": "invalid_test_selector",
                        "error": error,
                        "data": {"dispatch": "not_dispatched", "test_job_created": False},
                    },
                    status_code=400,
                )
            if isinstance(body, ReceiptedCommand):
                if command.casefold() == "refresh_unity":
                    # Revalidate the forwarded envelope with the original entry
                    # time. Receipt preparation cannot restart refresh admission.
                    forward = partial(
                        parsed_rest_command, path=path, forward=forward, execute=execute
                    )
                return await execute_receipted_rest(
                    runtime.execution_receipts,
                    request,
                    body.body,
                    path,
                    forward,
                    options=body.options,
                )
            if isinstance(body, dict) and body["type"] == "get_execution_receipt":
                try:
                    return await rest_receipt_control(runtime.execution_receipts, request, body)
                except ReceiptInvalid:
                    return InputFailure.INVALID.response()
            # The unsigned CLI can have less than the default native allowance
            # left after preparing source. Never alter a receipt's contract.
            if execution_owner.get() is None and (
                command.casefold() == "get_compile_job"
                or command.casefold() == "run_tests"
                and not is_test_cleanup(params)
            ):
                values = request.headers.getlist("X-Unity-MCP-Admission-Timeout")
                if values:
                    try:
                        seconds = float(values[0])
                    except ValueError:
                        return InputFailure.INVALID.response()
                    if len(values) != 1 or not 0 < seconds < float("inf"):
                        return InputFailure.INVALID.response()
                    return await execute(body, admission_timeout=seconds)
            if command.casefold() == "manage_addressables":
                from services.tools.manage_addressables import PREFAB_ACTIONS

                action = params.get("action")
                if isinstance(action, str) and action.casefold() in (
                    *PREFAB_ACTIONS,
                    *SNAPSHOT_ACTIONS,
                ):
                    bind = (
                        rest_snapshot_parameters
                        if action.casefold() in SNAPSHOT_ACTIONS
                        else prefab_parameters
                    )
                    try:
                        scoped = bind({**params, "action": action.casefold()})
                    except ValueError as error:
                        return JSONResponse(
                            {"success": False, "message": str(error)}, status_code=400
                        )
                    body = (
                        {**body, "params": scoped}
                        if isinstance(body, dict)
                        else body.model_copy(update={"params": scoped})
                    )
            return await execute(body)

        @mcp.custom_route("/api/server/shutdown", methods=["POST"])
        async def local_shutdown_route(request: Request) -> JSONResponse:
            return await request_local_shutdown(request, managed_instance_token)

        @mcp.custom_route("/api/command", methods=["POST"])
        async def cli_command_route(request: Request) -> JSONResponse:
            """REST endpoint for CLI commands to Unity."""
            started_at = asyncio.get_running_loop().time()
            try:
                return await parsed_rest_command(
                    request,
                    "/api/command",
                    cli_command_route,
                    partial(cli_command, started_at=started_at),
                )
            except Exception as e:
                logger.error("CLI command failed (%s)", type(e).__name__)
                return JSONResponse({"success": False, "error": str(e)}, status_code=500)

        async def cli_command(
            body: dict, *, started_at: float, admission_timeout=None
        ) -> JSONResponse:
            command_type = body["type"]
            params = body.get("params", {})
            unity_instance = body.get("unity_instance")

            custom = command_type == "execute_custom_tool"
            policy_command, policy_params = (
                custom_call(params) if custom else (command_type, params)
            )
            if admission_timeout is None and command_type.casefold() != "refresh_unity":
                started_at = asyncio.get_running_loop().time()
            request = _rest_budget(
                started_at,
                policy_command,
                policy_params,
                custom=custom,
                admission_timeout=admission_timeout,
            )
            token = http_request_budget.set(request)
            try:
                async with request.scope:
                    return await _execute_cli_command(
                        policy_command, policy_params, unity_instance, custom=custom
                    )
            except TimeoutError:
                if not request.scope.expired():
                    raise
                return _command_timeout_response(request.budget, policy_command)
            finally:
                http_request_budget.reset(token)

        @mcp.custom_route("/api/context-command", methods=["POST"])
        async def context_command_route(request: Request) -> JSONResponse:
            """Fail closed on old/mismatched registrations; never change MCP selection."""
            started_at = asyncio.get_running_loop().time()
            try:
                return await parsed_rest_command(
                    request,
                    "/api/context-command",
                    context_command_route,
                    partial(context_command, started_at=started_at),
                )
            except ReceiptConflict:
                return JSONResponse(LocalProjectContext().refuse("project_context_invalid"))

        async def capture_guarded_target(context, instance, root_digest, *, inventory=None):
            target_hash = full_hash(instance) if instance else None
            selected = await PluginHub.capture_local_project_context(
                context, target_hash, root_digest, inventory=inventory
            )
            if (
                selected
                and "@" in instance
                and _normalize_instance_token(instance)[0] != selected[1].project
            ):
                context.refuse("project_context_mismatch")
                return None
            return selected

        async def context_command(
            body: ContextCommand, *, started_at: float, admission_timeout=None
        ) -> JSONResponse:
            context = LocalProjectContext()
            custom = body.type == "execute_custom_tool"
            policy_command, policy_params = (
                custom_call(body.params) if custom else (body.type, body.params)
            )
            request = _rest_budget(
                started_at,
                policy_command,
                policy_params,
                custom=custom,
                admission_timeout=admission_timeout,
            )
            budget, scope = request.budget, request.scope
            budget_token = http_request_budget.set(request)
            context_token = local_project_context.set(context)
            try:
                async with scope:
                    selected = await capture_guarded_target(
                        context,
                        body.unity_instance,
                        project_root_digest(body.expected_project.root),
                    )
                    if selected is None:
                        return JSONResponse(
                            context.refuse(context.refusal or "project_context_unavailable")
                        )
                    result = await _execute_cli_command(
                        policy_command,
                        policy_params,
                        body.unity_instance,
                        custom=custom,
                        _selected=selected,
                    )
                if context.refusal is not None:
                    evidence = budget.execution_evidence()
                    if evidence.dispatched:
                        identifiers = (
                            {"job_id": context.job_id} if context.job_id is not None else {}
                        )
                        if evidence.test_start:
                            identifiers.update(
                                test_start_recovery(evidence.test_job_id, evidence.test_target)[
                                    "data"
                                ]
                            )
                        return JSONResponse(
                            bound_response(
                                command_outcome_unknown(
                                    evidence.command or body.type,
                                    "Project-bound command could not continue after an earlier dispatch",
                                    session_id=evidence.session_id,
                                    command_id=evidence.command_id,
                                    cause=context.refusal,
                                    **identifiers,
                                )
                            )
                        )
                    refusal = context.refuse(context.refusal)
                    if evidence.test_start:
                        refusal["data"]["test_job_created"] = False
                    return JSONResponse(refusal)
                return result
            except TimeoutError:
                if not scope.expired():
                    raise
                return _command_timeout_response(budget, policy_command)
            finally:
                local_project_context.reset(context_token)
                http_request_budget.reset(budget_token)

        async def _execute_cli_command(
            command_type, params, unity_instance, *, custom, _selected=None
        ) -> JSONResponse:
            if _selected is not None:
                session_id, session_details = _selected
            else:
                # Get available sessions
                sessions = await PluginHub.get_sessions()
                if not sessions.sessions:
                    return JSONResponse(
                        no_unity_instances_response(),
                        status_code=503,
                    )

                job_target = not custom and addresses_job(command_type, params)
                session_id, session_details = _select_local_session(
                    sessions, unity_instance, default=configured_default(), job_target=job_target
                )
                if not session_id:
                    return _local_target_refusal(sessions, unity_instance, job_target=job_target)

            # Custom tool execution - must be checked BEFORE the final PluginHub.send_command call
            # This applies to both cases: with or without explicit unity_instance
            if custom:
                # session_id and session_details are already set above
                if not session_id or not session_details:
                    return JSONResponse(
                        {
                            "success": False,
                            "error": "No valid Unity session available for custom tool execution",
                        },
                        status_code=503,
                    )
                # Prefer a concrete hash for project-scoped tools.
                unity_instance_hint = unity_instance
                if session_details and session_details.hash:
                    unity_instance_hint = session_details.hash

                project_id = await run_project_discovery(
                    resolve_project_id_for_unity_instance, unity_instance_hint
                )
                if not project_id:
                    return JSONResponse(
                        {
                            "success": False,
                            "error": "Could not resolve project id for custom tool",
                        },
                        status_code=400,
                    )

                service = runtime.custom_tools
                result = await service.execute_tool(
                    project_id, command_type, unity_instance_hint, params
                )
                context = local_project_context.get()
                failure = result.data if isinstance(result.data, dict) else {}
                request_budget = http_request_budget.get()
                if (
                    context is not None
                    and request_budget is not None
                    and result.success is False
                    and result.hint == "inspect_state_before_retry"
                    and (
                        failure.get("dispatched") is False
                        or failure.get("poll_dispatched") is False
                    )
                    and failure.get("reason")
                    in {
                        "custom_tool_catalog_changed",
                        "custom_tool_schema_changed",
                    }
                    and request_budget.budget.execution_evidence().dispatched
                ):
                    # Catalog admission may refuse a poll before it reaches the Hub guard.
                    context.refuse(failure["reason"], failure)
                return await _command_response(
                    result, model=True, command=("execute_custom_tool", params)
                )

            # Runs only for a real dispatch owner. Receipt lookups and duplicate-key
            # requests keep the submitted parameters and retain their original fingerprint.
            from models.unity_response import normalize_unity_response
            from services.batch_member_checks import prepare_raw_command

            try:
                params = prepare_raw_command(command_type, params)
            except ValueError as error:
                return JSONResponse(
                    bound_response(
                        {
                            "success": False,
                            "error": str(error),
                            "data": {"dispatch": "not_dispatched", "command": command_type},
                        }
                    )
                )

            request_budget = http_request_budget.get()
            budget = request_budget.budget
            if budget.admission is None:
                budget = request_budget.command_budget(
                    command_type, PluginHub._command_timeouts(command_type, params)[1]
                )
            requested_test_id = None
            test_start = command_type.lower() == "run_tests" and not is_test_cleanup(params)
            if session_details is not None and (
                test_start
                or command_type.lower() in {"batch_execute", "batch_apply_preview"}
                or command_type.lower() == "refresh_unity"
                and addresses_job(command_type, params)
                or needs_followup_target(command_type, params)
            ):
                # Keep the dispatch snapshot even if the response deadline interrupts the Hub.
                budget.accepting_instance = session_details.hash
            if test_start:
                budget.test_start = True
                budget.phase = "test_job_capability"
                budget.test_target = (
                    session_details.hash if session_details else None
                ) or unity_instance

                async def read_capability(command, arguments):
                    from services.compile_projection import compile_targets_agree

                    # An unbound start may need this extra probe. Share the
                    # start deadline while keeping its dispatch evidence separate.
                    remaining = min(
                        budget.remaining() - SERVER_RESPONSE_GRACE,
                        budget.dispatch_deadline - asyncio.get_running_loop().time(),
                    )
                    if remaining > PluginHub.COMMAND_TIMEOUT:
                        arguments = {**arguments, "timeout_seconds": remaining}
                    reply = await PluginHub.send_command(
                        session_id,
                        command,
                        arguments,
                        _budget=_CommandBudget(budget.dispatch_deadline, command=command),
                    )
                    data = reply.get("data") if isinstance(reply, dict) else None
                    if (
                        isinstance(data, dict)
                        and reply.get("success") is False
                        and data.get("reason") == "outcome_unknown"
                        and data.get("cause") == "disconnected"
                    ):
                        context = local_project_context.get()
                        if context is not None and context.selection is not None:
                            current = await PluginHub.capture_tool_identity(session_id)
                            if not current or current.socket_id != id(context.selection.websocket):
                                context.refuse("project_context_changed")
                        raise ConnectionError("Editor disconnected during the test capability read")
                    if not compile_targets_agree(budget.test_target, reply):
                        return {"success": False, "error": "compile_editor_identity_unverified"}
                    return reply

                try:
                    params = await bind_supported_test_start(params, read_capability)
                except TestCapabilityUnavailable as error:
                    return JSONResponse(
                        bound_response(error.refusal()), status_code=503 if error.__cause__ else 200
                    )
                mode = params.get("mode")
                requested_test_id = mode.get("job_id") if isinstance(mode, dict) else None
                budget.test_job_id = requested_test_id
            from transport.unity_transport import capture_focus_observer

            observer = capture_focus_observer(
                getattr(session_details, "hash", None), None, command_type, params
            )
            # Send command to Unity
            try:
                result = await PluginHub.send_command(
                    session_id, command_type, params, _budget=budget
                )
                if observer is not None:
                    observer(result)
            except CommandNotDispatchedError as exc:
                return JSONResponse(
                    bound_response(
                        {
                            "success": False,
                            "error": str(exc),
                            "hint": "retry",
                            "data": {
                                "reason": "command_not_dispatched",
                                "dispatch": "not_dispatched",
                                "command": command_type,
                                "unity_instance": unity_instance,
                            },
                        }
                    ),
                    status_code=503,
                )
            evidence = budget.execution_evidence()
            headers = _accepting_headers(
                evidence.accepting_instance if evidence.dispatched else None
            )
            from models.unity_response import checked_job_receipt

            result = checked_job_receipt(command_type, params, result)
            if command_type.lower() in {"batch_execute", "batch_apply_preview"}:
                from services.batch_member_checks import check_raw_batch

                result = check_raw_batch(
                    result,
                    params,
                    (session_details.hash if session_details else None) or unity_instance,
                    original_envelope=result,
                )
            if command_type.lower() in {"get_test_job", "cancel_test_job"}:
                from services.test_selectors import normalize_requested_job

                checked = normalize_requested_job(result, params, command=command_type.lower())
                if not checked.get("success"):
                    result = checked
            if command_type.lower() == "run_tests" and is_test_cleanup(params):
                from services.test_selectors import normalize_job_probe

                checked = normalize_job_probe(result)
                if not checked.get("success"):
                    result = checked
            if test_start:
                reply = normalize_unity_response(result, command=(command_type, params))
                projected = project_test_start(
                    reply,
                    requested_test_id,
                    (session_details.hash if session_details else None) or unity_instance,
                )
                if projected is not reply:
                    result = projected
            return await _command_response(result, headers, command=(command_type, params))

        @mcp.custom_route("/api/instances", methods=["GET", "POST"])
        async def cli_instances_route(request: Request) -> JSONResponse:
            """Inventory and optional read-only selection against local command rules."""
            try:
                target = None
                if request.method == "POST":
                    target = await _read_inventory_target(request)
                    if isinstance(target, JSONResponse):
                        return target
                selected = None
                job_selection = {}
                if target is not None and target.expected_project_root_sha256 is not None:
                    sessions = SessionList(sessions={})
                    guarded = await capture_guarded_target(
                        LocalProjectContext(),
                        target.unity_instance,
                        target.expected_project_root_sha256,
                        inventory=sessions,
                    )
                    if guarded:
                        _, selected = guarded
                else:
                    sessions = await PluginHub.get_sessions()
                    if target is not None:
                        default = configured_default()
                        _, selected = _select_local_session(
                            sessions, target.unity_instance, default=default
                        )
                        if target.unity_instance is None:
                            # A legacy hash can be a name for ordinary commands.
                            # Report the job decision from this same snapshot.
                            _, job = _select_local_session(
                                sessions, None, default=default, job_target=True
                            )
                            digest = job_project_hash(job.hash) if job and job.hash else None
                            job_selection["selected_job_hash"] = (
                                digest if digest and digest == job.hash.lower() else None
                            )
                instances = []
                for session_id, details in sessions.sessions.items():
                    instances.append(
                        {
                            "session_id": session_id,
                            "project": details.project,
                            "hash": details.hash,
                            "unity_version": details.unity_version,
                            "connected_at": details.connected_at,
                        }
                    )
                payload = {"success": True, "instances": instances, **job_selection}
                if target is not None:
                    payload["target_ready"] = selected is not None
                    if (
                        selected
                        and selected.hash
                        and full_hash(selected.hash) == selected.hash.lower()
                    ):
                        payload["selected_hash"] = selected.hash.lower()
                return await response_work(
                    lambda: JSONResponse(payload), large=needs_response_worker(payload)
                )
            except Exception as error:
                logger.error("CLI inventory failed (%s)", type(error).__name__)
                return JSONResponse(
                    {"success": False, "error": "Instance discovery failed"}, status_code=500
                )

        @mcp.custom_route("/api/custom-tools", methods=["GET", "POST"])
        async def cli_custom_tools_route(request: Request) -> JSONResponse:
            """REST endpoint to list custom tools for the active Unity project."""
            guarded = request.method == "POST"
            try:
                service = runtime.custom_tools
                target = await _read_inventory_target(request) if guarded else None
                if isinstance(target, JSONResponse):
                    return target
                context = LocalProjectContext()
                if target is not None:
                    selected = await capture_guarded_target(
                        context, target.unity_instance, target.expected_project_root_sha256
                    )
                    if selected is None:
                        return JSONResponse(
                            context.refuse(context.refusal or "project_context_unavailable"),
                            status_code=409,
                        )
                    project_hash = selected[1].hash
                    project_id = service.get_project_id_for_hash(project_hash) or project_hash
                else:
                    unity_instance = request.query_params.get("instance")
                    sessions = await PluginHub.get_sessions()
                    if not sessions.sessions:
                        return JSONResponse(no_unity_instances_response(), status_code=503)

                    _, session_details = _select_local_session(
                        sessions, unity_instance, default=configured_default()
                    )
                    if not session_details:
                        return _local_target_refusal(sessions, unity_instance)

                    project_id = await run_project_discovery(
                        resolve_project_id_for_unity_instance,
                        session_details.hash or unity_instance,
                    )
                if not project_id:
                    return JSONResponse(
                        {
                            "success": False,
                            "error": "Could not resolve project id for custom tools",
                        },
                        status_code=400,
                    )

                tools = await service.list_registered_tools(project_id)

                def render_tools():
                    rows = [
                        tool.model_dump() if hasattr(tool, "model_dump") else tool for tool in tools
                    ]
                    return JSONResponse(
                        dict(success=True, project_id=project_id, tool_count=len(rows), tools=rows)
                    )

                response = await response_work(render_tools, large=needs_response_worker(tools))
                if target is not None:
                    # Inventory lookup can yield while the Editor disconnects or is replaced.
                    current = LocalProjectContext()
                    still_selected = await capture_guarded_target(
                        current, target.unity_instance, target.expected_project_root_sha256
                    )
                    if still_selected is None or current.selection != context.selection:
                        return JSONResponse(
                            current.refuse("project_context_changed"), status_code=409
                        )
                return response
            except Exception as e:
                logger.error("CLI custom tools failed (%s)", type(e).__name__)
                if guarded:
                    return JSONResponse(
                        {"success": False, "error": "Project custom tool discovery failed"},
                        status_code=500,
                    )
                return JSONResponse({"success": False, "error": str(e)}, status_code=500)

"""Whole public invocation admission before refresh-capable preflight."""

from collections.abc import AsyncIterator, Callable, Iterator
from contextlib import asynccontextmanager, contextmanager, nullcontext
from contextvars import ContextVar
from dataclasses import replace
from functools import wraps
import asyncio  # noqa: ANYIO_OK -- share the existing public request budget.
import inspect
import importlib
import logging
import re
import time
from pathlib import Path
from typing import ParamSpec, TypeVar, get_args

from mcp_types import CallToolResult
from jsonschema import Draft202012Validator
from pydantic import MISSING
from pydantic_core import to_jsonable_python
from pydantic.fields import FieldInfo
from referencing import Registry
from referencing.exceptions import Unresolvable

from core.config import config
from models.response_limits import response_size
from models.models import MCPResponse
from services.execution_receipt_context import owned_to_thread
from services.control_capacity import reserved_control
from services.operation_permissions import (
    JsonValue,
    Permission,
    authorize_remote_operation,
    required_permissions,
)
from services.operation_policy import OperationMode, resolve_operation_policy
from services.registry.action_contracts import conflicting_action_fields
from services.registry.operation_context import active_operation, current_operation, scheduler
from services.registry.preview_continuation import (
    PreviewRegistration,
    with_preview_continuation,
)
from services.registry.operation_scheduler import (
    OperationAdmission,
    OperationCapacityError,
    OperationLease,
    OperationScopeChanged,
)
from services.registry.operation_target import (
    OperationTarget,
    capture_public_target as capture_target,
)
from transport.command_resume import PublicStdioSelection, public_stdio_selection

P = ParamSpec("P")
T = TypeVar("T")
_LOGGER = logging.getLogger("mcp-for-unity-server")
_console_read_retry: ContextVar[tuple[str, dict[str, JsonValue]] | None] = ContextVar(
    "console_read_retry", default=None
)


class OperationPolicyViolation(RuntimeError):
    def __init__(self) -> None:
        super().__init__("operation_policy_escalation")


@asynccontextmanager
async def operation_session(request: OperationAdmission) -> AsyncIterator[OperationLease]:
    owner = active_operation()
    if owner is not None:
        if not owner.request.scope.permits_rebind(request.scope):
            raise OperationScopeChanged()
        # An observation may rebind its session only within the original project.
        if (
            owner.request.stdio_project is not None
            and owner.request.stdio_project != request.stdio_project
        ):
            raise OperationScopeChanged()
        if not request.is_current():
            raise OperationScopeChanged()
        if (
            owner.request.scope.generation != request.scope.generation
            or not owner.request.is_current()
        ) and not request.observational_continuation:
            raise OperationScopeChanged()
        if (
            owner.request.mode != "exclusive"
            and request.mode != "control"
            and request.mode != owner.request.mode
        ):
            raise OperationPolicyViolation()
        yield owner
        return
    async with scheduler().session(request) as owner:
        token = current_operation.set(owner)
        try:
            yield owner
        finally:
            current_operation.reset(token)


def admission_for(
    target: OperationTarget,
    mode: OperationMode,
    *,
    expires_at: float | None,
    retained_bytes: int = 0,
    observational_continuation: bool = False,
    control_reserve: bool = False,
) -> OperationAdmission:
    # Old native packages retain conservative public sequencing. A control
    # request can still queue at their existing transport predecessor boundary.
    effective = (
        "exclusive" if mode == OperationMode.SHARED_READ and not target.negotiated else mode.value
    )
    _LOGGER.debug(
        "Unity operation policy mode=%s native_arbitration=%s sequencing=%s",
        effective,
        target.negotiated,
        "fair_compatible" if target.negotiated else "conservative",
    )
    return OperationAdmission(
        target.scope,
        effective,
        target.is_current,
        expires_at,
        retained_bytes,
        observational_continuation,
        control_reserve,
        target.stdio_project,
    )


@contextmanager
def console_read_continuation(name: str, params: dict[str, JsonValue]) -> Iterator[None]:
    """Permit only the exact read retried by console readiness recovery."""
    allowed = (name == "read_console" and params.get("action") == "get") or (
        name == "tail_console" and "action" not in params
    )
    token = _console_read_retry.set((name, to_jsonable_python(params)) if allowed else None)
    try:
        yield
    finally:
        _console_read_retry.reset(token)


def is_observational_continuation(
    name: str, params: dict[str, JsonValue], *, public: bool = False
) -> bool:
    """Only reviewed native observations may cross an owned wrapper's reload fence."""
    if not public and _console_read_retry.get() == (name, params):
        return True
    if not public and name == "get_editor_state" and set(params) == {"expected_editor_generation"}:
        generation = params["expected_editor_generation"]
        return isinstance(generation, str) and re.fullmatch(r"[0-9a-f]{32}", generation) is not None
    if name in {"ping", "get_editor_state"}:
        return not params
    key = {"get_compile_job": "compile_id", "get_test_job": "job_id"}.get(name)
    value = params.get(key) if key is not None else None
    if not (key is not None and isinstance(value, str) and 0 < len(value) <= 128):
        return False
    if name == "get_compile_job":
        return set(params) == {key}
    booleans = (
        {"include_failed_tests", "include_details"}
        if public
        else {"includeFailedTests", "includeDetails"}
    )
    allowed = {key, *booleans, "page_size", "cursor"}
    if public:
        allowed.add("wait_timeout")
    return (
        set(params) <= allowed
        and all(type(params[field]) is bool for field in booleans & params.keys())
        and (
            params.get("page_size") is None
            or type(params["page_size"]) is int
            and 1 <= params["page_size"] <= 100
        )
        and (
            params.get("cursor") is None
            or isinstance(params["cursor"], str)
            and 0 < len(params["cursor"]) <= 4096
        )
        and (
            params.get("wait_timeout") is None
            or type(params["wait_timeout"]) is int
            and params["wait_timeout"] >= 0
        )
    )


def trusted_tool(function: Callable, name: str) -> bool:
    """A registered Python callback cannot gain read eligibility by its name."""
    code = getattr(function, "__code__", None)
    if code is None:
        return False
    source = Path(code.co_filename).resolve()
    services = Path(__file__).resolve().parent.parent
    if function.__module__.startswith("services.tools."):
        if (
            not source.is_relative_to(services / "tools")
            or function.__name__ != name
            or code.co_name != name
        ):
            return False
        try:
            module = importlib.import_module(function.__module__)
        except ImportError:
            return False
        return getattr(module, name, None) is function
    if function.__module__ == "services.registry.capability_adapter":
        from services.registry.capability_catalog import CAPABILITIES
        from services.registry.capability_adapter import get_capability_implementation

        feature = next((item for item in CAPABILITIES if item.name == name), None)
        implementation = get_capability_implementation(function, name)
        return (
            source == services / "registry" / "capability_adapter.py"
            and feature is not None
            and implementation is not None
            and trusted_tool(implementation, feature.source)
        )
    return False


async def operation_payload_charge(
    params: dict[str, JsonValue], *, expires_at: float | None
) -> int | None:
    """Account retained memory without imposing HTTP's wire limit on other routes."""
    from services.tools.response_work import needs_response_worker, response_work
    from transport.legacy.unity_connection import FRAMED_MAX

    retention_limit = 1024 * 1024 * 1024

    def measure():
        return response_size(
            params,
            # SDK arguments can cover several native commands. Each transport
            # still enforces its own wire budget after parameter conversion.
            max_bytes=FRAMED_MAX,
            max_depth=64,
            max_nodes=retention_limit // 128,
            max_retained=retention_limit,
        )

    if not needs_response_worker(params):
        return measure()
    # Waiting for CPU capacity consumes the same absolute budget as the call.
    # If measurement already started, response_work still settles its owner.
    async with asyncio.timeout_at(expires_at):
        return await response_work(measure, large=True)


def _omitted_default(default, value) -> bool:
    """Recognize exact internal markers without evaluating a default factory."""
    if value is default and (
        value is MISSING or type(value) is object or isinstance(value, FieldInfo)
    ):
        return True
    if type(value) is not object or not isinstance(default, FieldInfo):
        return False
    factory = default.default_factory
    return inspect.isfunction(factory) and any(
        factory.__globals__.get(name) is value for name in factory.__code__.co_names
    )


def _deadline(
    name: str, params: dict[str, JsonValue], *, function=None, trusted_builtin=False
) -> float | None:
    from transport.command_budget import http_request_budget
    from transport.legacy.unity_connection import _command_deadline
    from services.execution_receipt_context import execution_owner
    from services.registry.operation_budget import resolve_public_budget

    policy = resolve_public_budget(function, name, params, trusted_builtin=trusted_builtin)
    request = http_request_budget.get()
    started = request.started_at if request is not None else time.monotonic()
    ceilings = []
    if policy.hard_seconds is not None:
        ceilings.append(started + policy.hard_seconds)
    parent = active_operation()
    if parent is not None and parent.request.expires_at is not None:
        ceilings.append(parent.request.expires_at)
    receipt = execution_owner.get()
    if receipt is not None:
        ceilings.append(receipt.expires_at)
    if request is not None and request.hard_expires_at is not None:
        ceilings.append(request.hard_expires_at)
    if request is not None:
        from transport.plugin_hub import PluginHub

        desired = started + max(
            PluginHub._command_timeouts(name, params)[1], policy.readiness_seconds
        )
        request.extend(max(0.0, min([desired, *ceilings]) - started))
        deadline = request.budget.expires_at
    else:
        deadline = _command_deadline(name, params)
        if deadline is not None:
            deadline = max(deadline, started + policy.readiness_seconds)
    return min([deadline, *ceilings]) if deadline is not None else min(ceilings, default=None)


def _refusal(reason: str, *, invocation_started: bool = False) -> dict[str, JsonValue]:
    result = {
        "success": False,
        "error": reason,
        "hint": "select_instance" if reason == "operation_target_changed" else "retry",
        "data": {"reason": reason, "dispatch": "not_dispatched"},
    }
    if reason == "operation_target_changed":
        result["message"] = (
            "The Editor connection or operation generation changed, which can happen when the "
            "same project reconnects or reloads. Read mcpforunity://instances and confirm the "
            "intended project before selecting its current instance. "
        )
        result["data"]["automatic_retry"] = False
        if invocation_started:
            # A wrapper may already have refreshed or edited before a later nested
            # command sees the fence. Its exception alone cannot prove non-dispatch.
            result["data"]["dispatch"] = "unknown"
            result["hint"] = "inspect_state_before_retry"
            result["message"] += (
                "The tool had started; inspect its target state before retrying because earlier "
                "steps may have executed. No automatic replay was performed."
            )
        else:
            result["message"] += (
                "This tool was rejected before it started. After the Editor is ready, submit "
                "the request again against the confirmed instance."
            )
    return result


async def _wait_for_pending_target(
    instance: str | None,
    user: str | None,
    original: OperationTarget,
    expires_at: float,
) -> OperationTarget | None:
    """Rebind only an uninvoked callback to the same negotiated Editor process."""
    _LOGGER.debug("Unity operation waiting_for_reload before callback admission")
    async with asyncio.timeout_at(expires_at):
        while True:
            fresh = await capture_target(instance, user_id=user, deadline=expires_at)
            if fresh is not None:
                if (
                    not original.scope.permits_rebind(fresh.scope)
                    or fresh.stdio_project != original.stdio_project
                    or fresh.resume_generation != original.resume_generation
                ):
                    return None
                if fresh.is_current():
                    return fresh
            await asyncio.sleep(0.1)


def _explain_rejected_fields(value, definition, params):
    """Add a recovery hint to a handler's rejection when its output contract permits one."""
    if isinstance(value, MCPResponse):
        if value.success or value.hint:
            return value
    elif not isinstance(value, dict) or value.get("success") is not False or value.get("hint"):
        return value
    schema = getattr(definition, "parameters", None)
    if not isinstance(schema, dict):
        return value
    conflicts = conflicting_action_fields(schema, params)
    if not conflicts:
        return value
    hint = " ".join(
        f"{item['field']} applies only to {', '.join(item['applies_to'])}." for item in conflicts
    )
    if isinstance(value, MCPResponse):
        return value.model_copy(update={"hint": hint})
    output = getattr(definition, "output_schema", None)
    if output:
        # In a plain dictionary each entry is independent. Validate only the new
        # field, without revisiting unbounded response data or remote references.
        if output.keys() - {
            "type",
            "additionalProperties",
            "$defs",
            "title",
            "description",
            "$schema",
        }:
            return value
        try:
            if not Draft202012Validator(output, registry=Registry()).is_valid({"hint": hint}):
                return value
        except (Unresolvable, RecursionError):
            return value
    return {**value, "hint": hint}


def wrap_tool(
    function: Callable[P, T],
    name: str,
    unity_target: str | None,
    *,
    preview_registration: PreviewRegistration | None = None,
) -> Callable:
    """Wrap once at registration; direct native senders retain their own admission."""
    signature = inspect.signature(function)
    trusted = trusted_tool(function, name)
    edit_composition = trusted and name in {
        "apply_text_edits",
        "script_apply_edits",
        "create_script",
        "delete_script",
        "manage_script",
        "script_change_set",
        "batch_execute",
    }
    # Callback identity inspection reads every closure cell, including non-edit routes.
    bind_edit_target = None
    if edit_composition:
        from services.verification.edits import after_operation, bind_edit_target
    try:
        result_type = inspect.get_annotations(function, eval_str=True).get("return")
    except (NameError, TypeError):
        result_type = None
    model_response = result_type is MCPResponse or MCPResponse in get_args(result_type)

    def refusal_result(value: dict[str, JsonValue]):
        return MCPResponse.model_validate(value) if model_response else value

    @wraps(function)
    async def invoke(*args: P.args, **kwargs: P.kwargs):
        if trusted and name == "refresh_unity":
            from services.tools.refresh_unity import (
                refresh_request_deadline,
                refresh_selection_timeout,
            )

            # Middleware has completed instance selection, but the scheduler
            # may still be waiting for a previous owner or a reload. Only
            # expiry before callback entry proves this refresh never ran.
            deadline = refresh_request_deadline.get()
            if deadline is not None:
                admission = asyncio.timeout_at(deadline)
                try:
                    async with admission:
                        return await admit(function, admission, *args, **kwargs)
                except TimeoutError:
                    if admission.when() is None or (
                        not admission.expired() and time.monotonic() < deadline
                    ):
                        raise
                    return refresh_selection_timeout()
        return await admit(function, None, *args, **kwargs)

    async def admit(
        callback: Callable,
        admission: asyncio.Timeout | None,
        /,
        *args: P.args,
        **kwargs: P.kwargs,
    ):
        bound = signature.bind(*args, **kwargs)
        bound.apply_defaults()
        ctx = bound.arguments.get("ctx")
        # Validated API inputs are JSON-compatible models/scalars. Context is
        # never put in policy input, queue accounting, diagnostics or workers.
        params = to_jsonable_python(
            {
                key: value
                for key, value in bound.arguments.items()
                if key != "ctx" and not _omitted_default(signature.parameters[key].default, value)
            }
        )
        # Selection resolves its own destination and checks that captured
        # plugin before reading it. A prior request's route has no authority here.
        admission_ctx = None if trusted and name == "set_active_instance" else ctx
        await authorize_remote_operation(name, params, ctx=admission_ctx)
        hosted_graph_write = (
            config.http_remote_hosted
            and name == "manage_reference_graph"
            and Permission.EDIT in required_permissions(name, params)
        )
        check_public_authority = None
        target = None
        instance = None
        selection = public_stdio_selection.get() or PublicStdioSelection()
        preview_contract = (
            preview_registration.contracts.get(params.get("action"))
            if trusted and preview_registration is not None
            else None
        )

        async def validate_enabled():
            server = getattr(ctx, "fastmcp", None)
            lookup = getattr(server, "get_tool", None)
            if lookup is not None:
                definition = await lookup(name)
                if definition is None:
                    raise OperationScopeChanged()
                return definition

        async def call():
            from transport.command_resume import queued_origin

            if admission is not None:
                # The callback now classifies dispatch uncertainty itself.
                if admission.expired():
                    raise TimeoutError
                admission.reschedule(None)
            if queued_origin.get() is not None and (
                not trusted
                or resolve_operation_policy(name, params, trusted_builtin=trusted).reason
                in {"untrusted_handler", "arbitrary_execution"}
            ):
                return refusal_result(_refusal("operation_reload_requires_fresh_request"))
            guard = nullcontext()
            if hosted_graph_write:
                from services.credential_lease import CredentialLeaseError
                from services.reference_graph.store import guard_graph_edit

                # A later native status read cannot supply the missing public grant.
                if check_public_authority is None:
                    raise CredentialLeaseError()
                guard = guard_graph_edit(check_public_authority)
            with (
                selection.bind(),
                guard,
                bind_edit_target(target) if edit_composition else nullcontext(),
            ):
                if inspect.iscoroutinefunction(callback):
                    value = await callback(*args, **kwargs)
                else:
                    value = await owned_to_thread(callback, *args, **kwargs)
            if isinstance(value, CallToolResult):
                from transport.response_limit_middleware import prepare_raw_tool_result

                return await prepare_raw_tool_result(value)
            if preview_contract is not None:
                value = await with_preview_continuation(
                    value,
                    name,
                    preview_contract,
                    params,
                    definition,
                    ctx,
                    instance,
                    target,
                    binding=preview_binding,
                )
            return _explain_rejected_fields(value, definition, params) if trusted else value

        definition = await validate_enabled()
        preview_binding = preview_registration.binding if preview_contract else None
        if preview_binding is None or not preview_binding.matches(definition):
            preview_contract = None
        elif getattr(ctx, "request_context", None) is not None:
            from transport.execution_receipts import component_version

            selected_version = component_version(ctx)
            if selected_version is not None and selected_version != preview_binding.version:
                preview_contract = None
        if unity_target is None or ctx is None:
            return await call()
        from services.tools import get_unity_instance_from_context

        expires_at = _deadline(name, params, function=callback, trusted_builtin=trusted)
        if admission is not None and (deadline := admission.when()) is not None:
            expires_at = deadline if expires_at is None else min(deadline, expires_at)
        instance = await get_unity_instance_from_context(ctx)
        user = None
        if config.http_remote_hosted:
            from services.credential_lease import require_credential_lease

            user = (await require_credential_lease()).user_id
        try:
            with selection.bind():
                async with asyncio.timeout_at(expires_at):
                    target = await capture_target(instance, user_id=user, deadline=expires_at)
        except OperationScopeChanged:
            return refusal_result(_refusal("operation_target_changed"))
        if instance and (config.transport_mode or "stdio").lower() == "http":
            # Inventory and subsequent resolution can straddle a reconnect. A new
            # callback has no negotiated owner yet, so both observations must agree.
            endpoint = await ctx.get_state("unity_discovered_endpoint")
            selected = await ctx.get_state("unity_session_id")
            captured = target.http_session_id if target is not None else None
            if any(
                isinstance(session, str) and session != captured
                for session in (getattr(endpoint, "session_id", None), selected)
            ):
                return refusal_result(_refusal("operation_target_changed"))
        if target is None:
            # Unselected/unavailable instances keep their existing selection
            # refusal path. Native admission still applies if a target is resolved.
            return await call()
        charge = await operation_payload_charge(params, expires_at=expires_at)
        if charge is None:
            return refusal_result(_refusal("operation_payload_limit"))
        policy = resolve_operation_policy(name, params, trusted_builtin=trusted)
        control_reserve = reserved_control(name, params, trusted_builtin=trusted)
        observation = (
            trusted
            and name in {"get_test_job", "get_compile_job"}
            and is_observational_continuation(name, params, public=True)
        )
        original_target = target
        # Even an otherwise unbounded operation gets a bounded reconnect wait.
        # This value is fixed once; repeated reloads cannot extend it.
        resume_expires_at = expires_at if expires_at is not None else time.monotonic() + 30.0
        invocation_started = False
        observation_rebound = False

        async def validate_target():
            nonlocal check_public_authority
            if not target.is_current():
                raise OperationScopeChanged()
            await authorize_remote_operation(name, params, ctx=ctx)
            check_public_authority = (
                await target.authorize_public(name, params) if target.authorize_public else None
            )
            if target.capacity_error is not None and not control_reserve:
                refusal = target.capacity_error()
                if refusal is not None:
                    return refusal
            try:
                await validate_enabled()
            except OperationScopeChanged:
                if target.is_current():
                    return _refusal("operation_tool_unavailable")
                raise
            if target.public_available is not None and not await target.public_available(
                (name, unity_target), getattr(ctx, "fastmcp", None)
            ):
                if not target.is_current():
                    raise OperationScopeChanged()
                return _refusal("operation_tool_unavailable")
            if not target.is_current():
                raise OperationScopeChanged()
            return None

        # This reviewed composition owns admission for each native child. Holding
        # its read lease while checked graph collection needs an exclusive child
        # would either escalate the lease or deadlock that child's admission.
        if trusted and (
            name == "manage_script_quality"
            and params.get("action") == "impact"
            or name == "manage_verification"
            and params.get("action") in {"prepare", "run", "status", "cancel", "report"}
        ):
            refusal = await validate_target()
            if refusal is not None:
                return refusal_result(refusal)
            return await call()

        if original_target.resume_generation is not None and active_operation() is None:
            try:
                try:
                    async with asyncio.timeout_at(resume_expires_at):
                        refusal = await validate_target()
                    if refusal is not None:
                        return refusal_result(refusal)
                except OperationScopeChanged:
                    if target.is_current():
                        raise
                    pass
                request = admission_for(
                    target,
                    policy.mode,
                    expires_at=expires_at,
                    retained_bytes=charge,
                    observational_continuation=observation,
                    control_reserve=control_reserve,
                )
                # Reserve the original FIFO position through reload. This grants
                # no callback authority: the target is checked again below. Only
                # a top-level, uninvoked owner may replace its generation fence.
                async with operation_session(replace(request, is_current=lambda: True)) as owner:
                    while True:
                        if time.monotonic() >= resume_expires_at:
                            raise TimeoutError(
                                "Operation deadline expired before callback admission"
                            )
                        if not target.is_current():
                            fresh = await _wait_for_pending_target(
                                instance, user, original_target, resume_expires_at
                            )
                            if fresh is None:
                                return refusal_result(_refusal("operation_target_changed"))
                            target = fresh
                        try:
                            async with asyncio.timeout_at(resume_expires_at):
                                refusal = await validate_target()
                        except OperationScopeChanged:
                            if target.is_current():
                                raise
                            continue
                        if refusal is not None:
                            return refusal_result(refusal)
                        rebound = target.scope.generation != original_target.scope.generation
                        if rebound and (
                            not trusted
                            or policy.reason in {"untrusted_handler", "arbitrary_execution"}
                            or original_target.origin_generation is None
                            or target.origin_generation is None
                        ):
                            return refusal_result(
                                _refusal("operation_reload_requires_fresh_request")
                            )
                        owner.request = admission_for(
                            target,
                            policy.mode,
                            expires_at=expires_at,
                            retained_bytes=charge,
                            observational_continuation=observation,
                            control_reserve=control_reserve,
                        )
                        invocation_started = True
                        from transport.command_resume import queued_origin

                        origin_token = queued_origin.set(
                            original_target.origin_generation if rebound else queued_origin.get()
                        )
                        try:
                            return await call()
                        finally:
                            queued_origin.reset(origin_token)
            except OperationScopeChanged:
                return refusal_result(
                    _refusal("operation_target_changed", invocation_started=invocation_started)
                )
            except OperationCapacityError:
                return refusal_result(_refusal("operation_capacity"))

        # Only an uninvoked callback may wait for a replacement connection. An
        # active wrapper keeps its original fence and is never replayed here.
        while True:
            try:
                refusal = await validate_target()
                if refusal is not None:
                    return refusal_result(refusal)
                request = admission_for(
                    target,
                    policy.mode,
                    expires_at=expires_at,
                    retained_bytes=charge,
                    observational_continuation=observation,
                    control_reserve=control_reserve,
                )
                async with operation_session(request):
                    refusal = await validate_target()
                    if refusal is not None:
                        return refusal_result(refusal)
                    invocation_started = True
                    return await call()
            except OperationScopeChanged:
                if observation and not invocation_started and not observation_rebound:
                    observation_rebound = True
                    try:
                        async with asyncio.timeout_at(expires_at):
                            fresh = await capture_target(instance, user_id=user)
                    except OperationScopeChanged:
                        fresh = None
                    if (
                        fresh is not None
                        and original_target.scope.permits_rebind(fresh.scope)
                        and fresh.stdio_project == original_target.stdio_project
                    ):
                        target = fresh
                        continue
                return refusal_result(
                    _refusal("operation_target_changed", invocation_started=invocation_started)
                )
            except OperationCapacityError:
                return refusal_result(_refusal("operation_capacity"))

    if edit_composition:
        return after_operation(invoke)
    if trusted and name == "manage_recording":
        from services.job_completion import recording_observations
        from services.registry.operation_context import after_operation as after_admission

        return after_admission(invoke, recording_observations)
    return invoke

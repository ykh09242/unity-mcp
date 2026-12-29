"""
Middleware for managing Unity instance selection per session.

This middleware intercepts all tool calls and injects the active Unity instance
into the request-scoped state, allowing tools to access it via ctx.get_state("unity_instance").
"""

from dataclasses import dataclass, field
from threading import RLock
from types import CodeType, FunctionType, SimpleNamespace
from typing import Final
from inspect import getclosurevars
import asyncio
import logging
import time

import anyio
from fastmcp import Context
from fastmcp.server.middleware import Middleware, MiddlewareContext
from fastmcp.exceptions import AuthorizationError, ResourceError, ToolError, ValidationError
from fastmcp.resources import ResourceResult
from fastmcp.tools.base import ToolResult
from fastmcp.utilities.versions import VersionSpec
from pydantic import TypeAdapter

from core.config import config
from core.logging_decorator import log_execution
from core.telemetry_decorator import telemetry_tool
from transport.legacy.unity_connection import current_stdio_catalog_pool
from services.command_progress import foreground_progress
from services.tool_discovery import SearchResultTool
from transport.execution_receipts import (
    PreparedExecution,
    component_version,
    execution_options,
    has_execution_options,
    install_execution_receipts,
    reject_continuation,
)
from services.execution_receipt_identity import (
    ReceiptConflict,
    ReceiptInvalid,
    ReceiptNotFound,
    ReceiptUnavailable,
)
from transport.local_project_context import full_hash, project_root_digest, selected_project_scope
from transport.local_http_target import (
    addresses_job,
    configured_default,
    job_project_hash,
    select_local_session,
)
from transport.legacy.port_discovery import (
    exact_project_instance,
    match_bare_selector,
    selector_port,
)
from services.registry import get_registered_tools
from services.resource_inventory import connection_inventory_call, editor_observation_parent
from services.registry.capability_catalog import RESOURCE_INVENTORIES
from services.registry.tool_registry import FIXED_OBSERVATION_ACTIONS
from services.registry.operation_invocation import trusted_tool, wrap_tool
from services.registry.operation_context import after_operation
from services.test_results_app import TEST_RESULTS_URI, project_test_results_tools
from services.operation_permissions import (
    OperationPermissionError,
    Permission,
    authorize_remote_operation,
    authorize_remote_resource,
    required_permissions,
)
from transport.plugin_hub import (
    NoUnitySessionError,
    PluginHub,
    _CommandBudget,
    _ConnectionReadIdentity,
    _HttpRequestBudget,
    http_request_budget,
)
from transport.tool_input_validation import (
    sdk_argument_validation_cause,
    tool_argument_error,
    validate_tool_arguments,
)
from transport.protocol import (
    internal_resource_read_target,
    is_internal_catalog_list,
    is_internal_resource_list,
    is_sessionless,
)
from transport.response_delivery import response_lookup_selector
from transport.session_state_store import SessionStateCapacityError

logger = logging.getLogger("mcp-for-unity-server")
# Separate logger that propagates to root -> stderr so diagnostics show in console
_diag = logging.getLogger("transport.unity_instance_middleware")

# Store a global reference to the middleware instance so tools can interact
# with it to set or clear the active unity instance.
_unity_instance_middleware = None
_middleware_lock = RLock()
EXPLICIT_REQUEST_INSTANCE_STATE: Final = "mcpforunity.explicit_request_instance"
# These controls operate on server/session state or retained output. A registry
# unity_target=None alone is insufficient: execute_custom_tool uses that too.
_LOCAL_TARGET_CONTROL_TOOLS = frozenset(
    {
        "set_active_instance",
        "manage_tools",
        "search_unity_tools",
        "read_unity_resource",
        "debug_request_context",
        "manage_script_capabilities",
        "read_response",
        "get_execution_receipt",
    }
)
_BUILTIN_WRAPPER_CODES = frozenset(
    code
    for factory in (log_execution, telemetry_tool, wrap_tool, after_operation)
    for parent in factory.__code__.co_consts
    if isinstance(parent, CodeType)
    for code in (parent, *parent.co_consts)
    if isinstance(code, CodeType)
    and code.co_name in {"_sync_wrapper", "_async_wrapper", "invoke", "completed"}
)
_RECEIPT_CONTROL_CODES = frozenset(
    code
    for code in install_execution_receipts.__code__.co_consts
    if isinstance(code, CodeType) and code.co_name == "get_execution_receipt"
)


def _trusted_builtin_callback(callback, name: str, receipt_runtime) -> bool:
    """Check the actual callback, following only our wrappers with matching captures.

    ``inspect.unwrap`` alone would trust arbitrary replacements that set
    ``__wrapped__`` or borrow a built-in's name via ``functools.wraps``.
    """
    while isinstance(callback, FunctionType):
        if trusted_tool(callback, name):
            return True
        try:
            closure = getclosurevars(callback).nonlocals
        except ValueError:
            return False
        if name == "get_execution_receipt" and callback.__code__ in _RECEIPT_CONTROL_CODES:
            return receipt_runtime is not None and closure.get("runtime") is receipt_runtime
        if callback.__code__ not in _BUILTIN_WRAPPER_CODES:
            return False
        wrapped = getattr(callback, "__wrapped__", None)
        if wrapped is None or not any(
            closure.get(key) is wrapped for key in ("func", "function", "invoke")
        ):
            return False
        callback = wrapped
    return False


def local_selection_root(session_id: str | None) -> str | None:
    """Capture the local registration's root before yielding the selected session."""
    registry = getattr(PluginHub, "_registry", None)
    if config.http_remote_hosted or session_id is None or registry is None:
        return None
    return project_root_digest(registry.local_project_path(session_id))


def _static_discovery_call(tool, name: str, params: dict) -> bool:
    """Only the serving built-in may continue discovery without its saved Editor."""
    if params.get("unity_instance") is not None:
        return False
    if name == "read_unity_resource":
        uri = params.get("uri")
        static = uri is None or uri.startswith("skill://")
    elif name == "manage_tools":
        action = params.get("action")
        static = action in {
            "catalog",
            "describe",
            "inspect_inventory",
            "list_groups",
            "search",
            "read_skill",
        } or (action == "read_resource" and (params.get("uri") or "").startswith("skill://"))
    else:
        static = name == "search_unity_tools"
    return static and _trusted_builtin_callback(getattr(tool, "fn", None), name, None)


def get_unity_instance_middleware() -> "UnityInstanceMiddleware":
    """Get the global Unity instance middleware."""
    global _unity_instance_middleware
    if _unity_instance_middleware is None:
        with _middleware_lock:
            if _unity_instance_middleware is None:
                # Auto-initialize if not set (lazy singleton) to handle import order or test cases
                _unity_instance_middleware = UnityInstanceMiddleware()

    return _unity_instance_middleware


def set_unity_instance_middleware(middleware: "UnityInstanceMiddleware") -> None:
    """Replace the global middleware instance.

    This is a test seam: production code uses ``get_unity_instance_middleware()``
    which lazy-initialises the singleton.  Tests call this function to inject a
    mock or pre-configured middleware before exercising tool/resource code.
    """
    global _unity_instance_middleware
    _unity_instance_middleware = middleware


def _request_target_metadata(ctx) -> dict:
    meta = getattr(getattr(ctx, "request_context", None), "meta", None)
    return meta if isinstance(meta, dict) else {}


_TARGET_UNAVAILABLE = (
    "explicit_unity_target_unavailable: The selected project could not be resolved. "
    "Read mcpforunity://instances and explicitly select the intended project."
)


class _MissingLocalEditor(ValueError):
    """The exact local selector was absent from the completed discovery result."""


class _SavedProjectUnavailable(ToolError):
    """A saved local target cannot authorize this read or dispatch."""


class _InstanceSelectionError(ValidationError, ValueError):
    """Selection failure containing only the caller-visible HTTP inventory."""


def resolve_discovered_instance(
    value: str | int, instances: list, transport: str, *, exact_hash: bool = False
) -> str:
    """Resolve against the caller-visible catalog, retaining stdio port shorthand."""
    if type(value) is int:
        if transport == "http":
            raise _InstanceSelectionError(
                "Port-based targeting is not supported in HTTP transport mode. "
                "Use Name@hash or a hash prefix."
            )
        for inst in instances:
            if getattr(inst, "port", None) == value:
                return inst.id
        raise ValueError(f"No Unity instance found on port {value}.")
    ids = {getattr(inst, "id", None): inst for inst in instances if getattr(inst, "id", None)}

    # Exact Name@hash match
    if "@" in value:
        if transport == "stdio":
            selected = exact_project_instance(value, instances)
            if selected is not None:
                return selected.id
        if value in ids:
            return value
        available = ", ".join(ids) or "none"
        raise ValueError(
            f"Instance '{value}' not found. Available: {available}. "
            "Read mcpforunity://instances for current sessions."
        )

    selected = match_bare_selector(
        value, instances, stdio=transport != "http", exact_hash=exact_hash
    )
    if selected is not None:
        return selected.id
    if exact_hash and transport != "http":
        raise _MissingLocalEditor(_TARGET_UNAVAILABLE)
    if not exact_hash and selector_port(value, instances) is not None:
        if transport == "http":
            raise ValueError(
                f"Port-based targeting ('{value}') is not supported in HTTP transport mode. "
                "Use Name@hash or a hash prefix. Read mcpforunity://instances for available instances."
            )
        available = (
            ", ".join(f"{inst.id} (port {getattr(inst, 'port', '?')})" for inst in instances)
            or "none"
        )
        raise ValueError(f"No Unity instance found on port {value}. Available: {available}.")
    available = ", ".join(ids) or "none"
    raise ValueError(
        f"No running Unity instance matches '{value}'. Available: {available}. "
        "Read mcpforunity://instances for current sessions."
    )


@dataclass
class _StdioCatalogRead:
    retry_at: float
    completed: asyncio.Event = field(default_factory=asyncio.Event)
    abandoned: bool = False


def _observation_retry(name, params, custom):
    if not custom:
        if name == "inspect_editor_state":
            return "retry_editor_state"
        if name == "read_console" and params.get("action") in (None, "get"):
            return "retry_console_read"
    return None


class UnityInstanceMiddleware(Middleware):
    """
    Middleware that manages per-session Unity instance selection.

    Stores active instance per session_id and injects it into request state
    for all tool and resource calls.
    """

    # Key used in FastMCP's session-scoped state store for the active instance.
    _ACTIVE_INSTANCE_STATE_KEY = "mcpforunity.active_instance"
    # Older strict selections used a separate provenance key alongside the active ID.
    _EXPLICIT_INSTANCE_STATE_KEY = "mcpforunity.explicit_instance"
    _TOOL_IDENTITY_STATE_KEY = "mcpforunity.tool_permission_identity"

    def __init__(self):
        super().__init__()
        self._metadata_lock = RLock()
        self._selection_lock = asyncio.Lock()
        self._stdio_catalog_reads: dict[tuple[str, str], _StdioCatalogRead] = {}
        self._unity_managed_tool_names: set[str] = set()
        self._tool_alias_to_unity_target: dict[str, str] = {}
        self._server_only_tool_names: set[str] = set()
        self._tool_visibility_signature: tuple[tuple[str, str], ...] = ()
        self._last_tool_visibility_refresh = 0.0
        self._tool_visibility_refresh_interval_seconds = 0.5
        self._has_logged_empty_registry_warning = False

    async def set_active_instance(
        self, ctx, instance_id: str, *, root_digest: str | None = None
    ) -> None:
        """Store the active instance for this MCP session.

        Persisted via FastMCP's session-scoped state store, which keys by
        ``ctx.session_id`` (the MCP-Session-Id header on HTTP, a per-subprocess
        UUID on stdio). Two MCP sessions cannot share state — see #1023 for the
        bug this replaces, which keyed on the peer-supplied ``client_id`` and
        collapsed multiple clients onto the same record.
        """
        async with self._selection_lock:
            selection = instance_id
            if root_digest:
                selection = {"explicit": instance_id, "root_digest": root_digest}
            elif config.require_explicit_target and not config.http_remote_hosted:
                selection = {"explicit": instance_id}
            await ctx.set_state(self._ACTIVE_INSTANCE_STATE_KEY, selection)

    async def get_active_instance(self, ctx) -> str | None:
        """Retrieve the active instance for this MCP session."""
        return (await self._active_selection(ctx))[0]

    async def _active_selection(self, ctx) -> tuple[str | None, str | None]:
        """Read the selector and its optional local root in one session-store lookup."""
        selection = await ctx.get_state(self._ACTIVE_INSTANCE_STATE_KEY)
        strict = config.require_explicit_target and not config.http_remote_hosted
        if isinstance(selection, dict):
            instance = selection.get("explicit")
            if not strict:
                instance = instance or selection.get("automatic")
            return instance, selection.get("root_digest") if instance else None
        if selection and strict:
            # Only a matching legacy pair identifies a completed explicit selection.
            if await ctx.get_state(self._EXPLICIT_INSTANCE_STATE_KEY) != selection:
                return None, None
        return selection, None

    async def _learn_saved_root(self, ctx, instance: str, root_digest: str | None) -> str | None:
        """Keep the first root learned by concurrent readers of the same legacy ID."""
        async with self._selection_lock:
            current, known = await self._active_selection(ctx)
            if current != instance:
                return None
            if known is not None or root_digest is None:
                return known
            saved = await ctx.get_state(self._ACTIVE_INSTANCE_STATE_KEY)
            explicit = isinstance(saved, dict) and "explicit" in saved
            # A strict legacy pair was already verified by _active_selection.
            key = "explicit" if explicit or config.require_explicit_target else "automatic"
            await ctx.set_state(
                self._ACTIVE_INSTANCE_STATE_KEY, {key: instance, "root_digest": root_digest}
            )
            return root_digest

    async def clear_active_instance(self, ctx) -> None:
        """Clear the stored instance for this MCP session.

        Overwrites with None rather than calling ``delete_state``: the read
        path already treats None as "no active instance", and this keeps the
        method usable from minimal context shims that don't implement
        ``delete_state``.
        """
        async with self._selection_lock:
            await ctx.set_state(
                self._ACTIVE_INSTANCE_STATE_KEY, None, serializable=not is_sessionless(ctx)
            )

    async def _select_if_unset(self, ctx, candidate: str, *, root_digest: str | None = None) -> str:
        """Preserve an explicit choice made while automatic discovery awaited."""
        async with self._selection_lock:
            current = await self.get_active_instance(ctx)
            if current:
                return current
            if config.require_explicit_target and not config.http_remote_hosted:
                return candidate
            selection = (
                {"automatic": candidate, "root_digest": root_digest} if root_digest else candidate
            )
            await ctx.set_state(
                self._ACTIVE_INSTANCE_STATE_KEY, selection, serializable=not is_sessionless(ctx)
            )
            return candidate

    @staticmethod
    async def _remember_endpoint(ctx, resolved, rows):
        selected = next((row for row in rows if row.id == resolved), None)
        if selected is not None and hasattr(ctx, "set_state"):
            await ctx.set_state("unity_discovered_endpoint", selected, serializable=False)
        return resolved

    async def _discover_instances(self, ctx) -> list:
        """
        Return running Unity instances across both HTTP (PluginHub) and stdio transports.

        Returns a list of objects with .id (Name@hash) and .hash attributes.
        """
        from types import SimpleNamespace

        transport = (config.transport_mode or "stdio").lower()
        results: list = []

        if transport == "http" and PluginHub.is_configured():
            try:
                user_id = None
                get_state_fn = getattr(ctx, "get_state", None)
                if callable(get_state_fn) and config.http_remote_hosted:
                    user_id = await get_state_fn("user_id")
                sessions_data = await PluginHub.get_sessions(user_id=user_id)
                sessions = sessions_data.sessions or {}
                for session_id, session_info in sessions.items():
                    project = getattr(session_info, "project", None) or "Unknown"
                    hash_value = getattr(session_info, "hash", None)
                    if hash_value:
                        results.append(
                            SimpleNamespace(
                                id=f"{project}@{hash_value}",
                                hash=hash_value,
                                name=project,
                                session_id=session_id,
                            )
                        )
            except Exception as exc:
                if isinstance(exc, (SystemExit, KeyboardInterrupt)):
                    raise
                logger.debug(
                    "PluginHub instance discovery failed (%s)", type(exc).__name__, exc_info=True
                )

        if not results and transport != "http":
            try:
                from transport.legacy.unity_connection import get_unity_connection_pool

                pool = get_unity_connection_pool()
                # Status files, probes and the discovery lock may all block.
                results = await pool.discover_fresh_inventory()
            except Exception as exc:
                if isinstance(exc, (SystemExit, KeyboardInterrupt)):
                    raise
                logger.debug(
                    "Stdio instance discovery failed (%s)", type(exc).__name__, exc_info=True
                )

        return results

    async def _resolve_instance_value(
        self, value: str | int, ctx, *, allow_reconnect: bool = False, job_target: bool = False
    ) -> str:
        """
        Resolve a unity_instance selector to a validated instance identifier.

        Accepts:
          - Integer port (stdio only, exact port match with no hash fallback)
          - Bare string port like "6401" (legacy stdio shorthand)
          - "Name@hash" exact match
          - Hash prefix (unique prefix match against running instances)
          - Unique project name in stdio after port and hash lookup

        Raises ValueError with a user-friendly message on failure.
        """
        transport = (config.transport_mode or "stdio").lower()
        if type(value) is int:
            # Refuse HTTP integers before discovery or any reconnect work.
            instances = [] if transport == "http" else await self._discover_instances(ctx)
            return await self._remember_endpoint(
                ctx, resolve_discovered_instance(value, instances, transport), instances
            )
        if not isinstance(value, str):
            raise ValueError("unity_instance must be a string identifier or an integer port")
        value = value.strip()
        if not value:
            raise ValueError("unity_instance value must not be empty.")

        job_hash = job_project_hash(value) if job_target else None
        if job_hash and "@" in value:
            value = f"{value.rsplit('@', 1)[0]}@{job_hash}"
        instances = None
        # Local stdio routes through the legacy pool even when startup configured
        # the Hub. Exact IDs need fresh target metadata, not unrelated port probes.
        if transport != "http" and not config.http_remote_hosted:
            from transport.legacy.unity_connection import (
                get_unity_connection_pool,
                UnityConnectionPool,
            )

            if UnityConnectionPool.is_exact_instance_id(value):
                pool = get_unity_connection_pool()
                instances = await pool.discover_exact_instance(value)
                try:
                    return await self._remember_endpoint(
                        ctx, resolve_discovered_instance(value, instances, transport), instances
                    )
                except ValueError as error:
                    raise _MissingLocalEditor(str(error)) from error

        if instances is None:
            instances = await self._discover_instances(ctx)
        target_hash = full_hash(value)
        if (
            allow_reconnect
            and transport == "http"
            and PluginHub.is_configured()
            and http_request_budget.get() is not None
            and target_hash is not None
            and not any(getattr(inst, "hash", "").lower() == target_hash for inst in instances)
        ):
            # Reload removes the registry entry before the plugin reconnects.
            # Wait only for a complete identity, within the tool's existing
            # deadline; prefixes and resource discovery must remain fail-fast.
            user_id = await ctx.get_state("user_id") if config.http_remote_hosted else None
            try:
                await PluginHub._resolve_session_id(target_hash, user_id=user_id)
            except NoUnitySessionError:
                pass  # Preserve the current inventory's selection error below.
            # Recheck the full Name@hash and tenant-visible catalog after waiting.
            instances = await self._discover_instances(ctx)
        try:
            selected = resolve_discovered_instance(
                value, instances, transport, exact_hash=job_hash is not None
            )
        except ValueError as error:
            if transport != "http":
                raise
            raise _InstanceSelectionError(str(error)) from error
        return await self._remember_endpoint(ctx, selected, instances)

    async def _maybe_autoselect_instance(self, ctx, *, job_target: bool = False) -> str | None:
        """
        Resolve the configured local default, or auto-select a sole Unity instance.

        Legacy selection follows the connection. Modern automatic selection lives
        only for this request: its SDK connection ID changes on every call.
        """
        transport = (config.transport_mode or "stdio").lower()
        if job_target and not config.http_remote_hosted:
            if transport == "stdio":
                from transport.legacy.unity_connection import get_unity_connection_pool

                default = get_unity_connection_pool().default_instance_id
            else:
                default = configured_default()
            if default and job_project_hash(default):
                # Do not suppress unavailability here. Passing None to the transport
                # would resolve the same default again with ordinary name semantics.
                selected = await self._resolve_instance_value(default, ctx, job_target=True)
                return await self.get_active_instance(ctx) or selected
        try:
            # This implicit behavior works well for solo-users, but is dangerous for multi-user setups
            if transport == "http" and config.http_remote_hosted:
                return None
            if transport == "stdio" and not config.http_remote_hosted:
                from transport.legacy.unity_connection import get_unity_connection_pool

                pool = get_unity_connection_pool()
                if pool.default_instance_id:
                    # The pool owns default selector semantics (including project names).
                    # A missing default leaves discovery and session controls available;
                    # unbound commands still pass through the same pool default.
                    target = await pool.resolve_fresh_instance(pool.default_instance_id)
                    return await self.get_active_instance(ctx) or await self._remember_endpoint(
                        ctx, target.id, [target]
                    )
            if transport == "http" and PluginHub.is_configured():
                try:
                    sessions_data = await PluginHub.get_sessions()
                    if transport == "http" and (default := configured_default()):
                        session_id, selected = select_local_session(
                            sessions_data, None, default=default
                        )
                        # Keep defaults request-local so explicit session selection wins.
                        from types import SimpleNamespace

                        active = await self.get_active_instance(ctx)
                        if active or selected is None:
                            return active
                        name = f"{selected.project}@{selected.hash}"
                        return await self._remember_endpoint(
                            ctx, name, [SimpleNamespace(id=name, session_id=session_id)]
                        )
                    sessions = sessions_data.sessions or {}
                    candidates = {}
                    for session_id, session_info in sessions.items():
                        project = getattr(session_info, "project", None) or "Unknown"
                        hash_value = getattr(session_info, "hash", None)
                        if hash_value:
                            candidates[session_id] = f"{project}@{hash_value}"
                    if len(candidates) == 1:
                        session_id, instance_id = next(iter(candidates.items()))
                        chosen = await self._select_if_unset(
                            ctx, instance_id, root_digest=local_selection_root(session_id)
                        )
                        logger.info(
                            "Auto-selected sole Unity instance via PluginHub: %s",
                            chosen,
                        )
                        from types import SimpleNamespace

                        return await self._remember_endpoint(
                            ctx,
                            chosen,
                            [SimpleNamespace(id=instance_id, session_id=session_id)],
                        )
                    if len(candidates) > 1:
                        logger.info(
                            "Multiple Unity instances found (%d). Pass unity_instance on any tool call "
                            "or call set_active_instance to choose one. Available: %s",
                            len(candidates),
                            ", ".join(candidates.values()),
                        )
                except SessionStateCapacityError:
                    raise
                except (ConnectionError, ValueError, KeyError, TimeoutError) as exc:
                    logger.debug(
                        "PluginHub auto-select probe failed (%s); no Unity instance selected over HTTP",
                        type(exc).__name__,
                        exc_info=True,
                    )
                except Exception as exc:
                    if isinstance(exc, (SystemExit, KeyboardInterrupt)):
                        raise
                    logger.debug(
                        "PluginHub auto-select probe failed with unexpected error (%s); no Unity instance selected over HTTP",
                        type(exc).__name__,
                        exc_info=True,
                    )

            if transport != "http":
                try:
                    # Import here to avoid circular imports in legacy transport paths.
                    from transport.legacy.unity_connection import get_unity_connection_pool

                    pool = get_unity_connection_pool()
                    instances = await pool.discover_fresh_inventory()
                    ids = [getattr(inst, "id", None) for inst in instances]
                    ids = [inst_id for inst_id in ids if inst_id]
                    if len(ids) == 1:
                        chosen = await self._select_if_unset(ctx, ids[0])
                        logger.info(
                            "Auto-selected sole Unity instance via stdio discovery: %s",
                            chosen,
                        )
                        return await self._remember_endpoint(ctx, chosen, instances)
                    if len(ids) > 1:
                        logger.info(
                            "Multiple Unity instances found (%d). Pass unity_instance on any tool call "
                            "or call set_active_instance to choose one. Available: %s",
                            len(ids),
                            ", ".join(ids),
                        )
                except SessionStateCapacityError:
                    raise
                except (ConnectionError, ValueError, KeyError, TimeoutError, AttributeError) as exc:
                    logger.debug(
                        "Stdio auto-select probe failed (%s)",
                        type(exc).__name__,
                        exc_info=True,
                    )
                except Exception as exc:
                    if isinstance(exc, (SystemExit, KeyboardInterrupt)):
                        raise
                    logger.debug(
                        "Stdio auto-select probe failed with unexpected error (%s)",
                        type(exc).__name__,
                        exc_info=True,
                    )
        except SessionStateCapacityError:
            raise
        except Exception as exc:
            if isinstance(exc, (SystemExit, KeyboardInterrupt)):
                raise
            logger.debug(
                "Auto-select path encountered an unexpected error (%s)",
                type(exc).__name__,
                exc_info=True,
            )

        return None

    async def _resolve_user_id(self) -> str | None:
        """Extract user_id from the current HTTP request's API key."""
        if not config.http_remote_hosted:
            return None
        # Lazy import to avoid circular dependencies (same pattern as _maybe_autoselect_instance).
        from transport.unity_transport import _resolve_user_id_from_request

        return await _resolve_user_id_from_request()

    async def _inject_request_identity(
        self, ctx, authenticated_user_id: str | None = None
    ) -> str | None:
        # Shadow transient values persisted by older server versions in this session.
        for key in (
            "unity_instance",
            "unity_session_id",
            "user_id",
            EXPLICIT_REQUEST_INSTANCE_STATE,
        ):
            await ctx.set_state(key, None, serializable=False)

        # Resolve user_id from the HTTP request's API key header
        user_id = (
            authenticated_user_id
            if authenticated_user_id is not None
            else await self._resolve_user_id()
        )
        if config.http_remote_hosted and user_id is None:
            raise RuntimeError("API key authentication required. Provide a valid X-API-Key header.")
        if user_id:
            await ctx.set_state("user_id", user_id, serializable=False)
        return user_id

    async def _inject_unity_instance(
        self,
        context: MiddlewareContext,
        *,
        authenticated_user_id: str | None = None,
        allow_reconnect: bool = True,
        require_explicit: bool = False,
        job_target: bool = False,
    ) -> None:
        """Inject active Unity instance and user_id into context if available."""
        ctx = context.fastmcp_context
        await ctx.set_state("unity_discovered_endpoint", None, serializable=False)
        user_id = await self._inject_request_identity(ctx, authenticated_user_id)

        # Tools supply the selector in arguments; resource requests use _meta.
        # Remove the tool argument before FastMCP validates the tool signature.
        active_instance: str | None = None
        message = getattr(context, "message", None)
        msg_args = getattr(message, "arguments", None)
        if isinstance(msg_args, dict) and "unity_instance" in msg_args:
            raw = msg_args.pop("unity_instance")
            if raw is not None:
                value = raw.strip() if isinstance(raw, str) else raw
                if value != "":
                    # Raises ValueError with a user-friendly message on invalid input.
                    active_instance = await self._resolve_instance_value(
                        value, ctx, allow_reconnect=allow_reconnect, job_target=job_target
                    )
                    await ctx.set_state(
                        EXPLICIT_REQUEST_INSTANCE_STATE, active_instance, serializable=False
                    )
                    logger.debug("Per-call unity_instance resolved to: %s", active_instance)

        metadata = _request_target_metadata(ctx) if msg_args is None else {}
        if getattr(context, "method", None) == "resources/read":
            nested_target = internal_resource_read_target(ctx, str(getattr(message, "uri", "")))
            if nested_target is not None:
                metadata = {**metadata, "unity_instance": nested_target}
        if "unity_instance" in metadata:
            raw = metadata["unity_instance"]
            if not isinstance(raw, str) or not raw.strip():
                raise _InstanceSelectionError(
                    "Request metadata unity_instance must be a nonempty string"
                )
            active_instance = await self._resolve_instance_value(raw.strip(), ctx)

        expected_root = None
        use_saved = not active_instance
        if not active_instance:
            if config.require_explicit_target and not config.http_remote_hosted:
                # Read/list discovery is request-local and cannot authorize the
                # next write. Ignore legacy state whose selection origin is unknown.
                async with self._selection_lock:
                    active_instance, expected_root = await self._active_selection(ctx)
                if active_instance and require_explicit:
                    active_instance = await self._resolve_instance_value(
                        active_instance, ctx, allow_reconnect=allow_reconnect
                    )
            else:
                active_instance, expected_root = await self._active_selection(ctx)
        if require_explicit and not active_instance:
            raise ToolError(
                "explicit_unity_target_required: Pass unity_instance on this call or select "
                "a project with set_active_instance before editing, running, or testing."
            )
        if not active_instance:
            active_instance = await self._maybe_autoselect_instance(ctx, job_target=job_target)
            if (
                active_instance
                and not config.http_remote_hosted
                and (config.transport_mode or "stdio").lower() == "http"
            ):
                saved, root = await self._active_selection(ctx)
                if saved == active_instance:
                    expected_root = root
        if active_instance:
            # If using HTTP transport (PluginHub configured), validate session
            # But for stdio transport (no PluginHub needed or maybe partially configured),
            # we should be careful not to clear instance just because PluginHub can't resolve it.
            # The 'active_instance' (Name@hash) might be valid for stdio even if PluginHub fails.

            session_id: str | None = None
            # Only validate via PluginHub if we are actually using HTTP transport.
            # For stdio transport, skip PluginHub entirely - we only need the instance ID.
            from transport.unity_transport import _is_http_transport

            if _is_http_transport() and PluginHub.is_configured():
                try:
                    # resolving session_id might fail if the plugin disconnected
                    # We only need session_id for HTTP transport routing.
                    # For stdio, we just need the instance ID.
                    # Pass user_id for remote-hosted mode session isolation
                    session_id = await PluginHub._resolve_session_id(
                        active_instance,
                        user_id=user_id,
                        # The actual tool controls reconnect policy. Preflight
                        # validates its current route under the request budget.
                        retry_on_reload=allow_reconnect and http_request_budget.get() is None,
                    )
                except (
                    ConnectionError,
                    ValueError,
                    KeyError,
                    TimeoutError,
                    NoUnitySessionError,
                ) as exc:
                    if require_explicit or "unity_instance" in metadata:
                        raise ToolError("explicit_unity_target_unavailable") from exc
                    # If resolution fails, it means the Unity instance is not reachable via HTTP/WS.
                    # If we are in stdio mode, this might still be fine if the user is just setting state?
                    # But usually if PluginHub is configured, we expect it to work.
                    # Let's LOG the error but NOT clear the instance immediately to avoid flickering,
                    # or at least debug why it's failing.
                    logger.debug(
                        "PluginHub session resolution failed for %s: %s; leaving active_instance unchanged",
                        active_instance,
                        exc,
                        exc_info=True,
                    )
                except Exception as exc:
                    if require_explicit or "unity_instance" in metadata:
                        raise
                    # Re-raise unexpected system exceptions to avoid swallowing critical failures
                    if isinstance(exc, (SystemExit, KeyboardInterrupt)):
                        raise
                    logger.error(
                        "Unexpected error during PluginHub session resolution for %s: %s",
                        active_instance,
                        exc,
                        exc_info=True,
                    )

            if use_saved and not config.http_remote_hosted and _is_http_transport():
                root = local_selection_root(session_id)
                if expected_root is None:
                    expected_root = await self._learn_saved_root(ctx, active_instance, root)
                if expected_root is not None and root != expected_root:
                    raise _SavedProjectUnavailable(
                        "The saved Unity project root changed or is unavailable. "
                        "Check the current project and use set_active_instance to select it again."
                    )
            await ctx.set_state("unity_instance", active_instance, serializable=False)
            if session_id is not None:
                await ctx.set_state("unity_session_id", session_id, serializable=False)

    async def on_call_tool(self, context: MiddlewareContext, call_next):
        """Expose deliberate receipt refusals as tool errors at the public boundary."""
        try:
            async with foreground_progress(context.fastmcp_context):
                return await self._call_tool_with_receipts(context, call_next)
        except _InstanceSelectionError as error:
            raise ToolError(str(error)) from None
        except _MissingLocalEditor:
            # Keep other projects and the submitted selector out of the public failure.
            raise ToolError(_TARGET_UNAVAILABLE) from None
        except ValidationError as error:
            cause = sdk_argument_validation_cause(error)
            if cause is None:
                raise
            raise tool_argument_error(None, cause) from None
        except OperationPermissionError as error:
            if not config.http_remote_hosted or context.message.name != "set_active_instance":
                raise
            # Both SDK protocols mask unhandled errors. Disclose only
            # that this client's selection was refused, never the Editor or grants.
            from mcp.shared.exceptions import MCPError
            from mcp_types import INTERNAL_ERROR

            raise MCPError(
                INTERNAL_ERROR, "Internal server error", {"reason": "permission_denied"}
            ) from error
        except (
            ReceiptConflict,
            ReceiptInvalid,
            ReceiptNotFound,
            ReceiptUnavailable,
            SessionStateCapacityError,
        ) as error:
            raise ToolError(str(error)) from error

    async def _call_tool_with_receipts(self, context: MiddlewareContext, call_next):
        """Inject active Unity instance into tool context if available."""
        user_id = None
        if config.http_remote_hosted:
            user_id = await self._resolve_user_id()
            if user_id is None:
                raise RuntimeError(
                    "API key authentication required. Provide a valid X-API-Key header."
                )
        ctx = context.fastmcp_context
        server = getattr(ctx, "fastmcp", None)
        name = getattr(context.message, "name", None)
        arguments = getattr(context.message, "arguments", None)
        resolved_tool = None
        tool = None
        if server is not None and hasattr(type(server), "get_tool") and isinstance(name, str):
            version = component_version(ctx)
            resolved_tool = (
                await server.get_tool(name, version=VersionSpec(eq=version))
                if version is not None
                else await server.get_tool(name)
            )
            tool = resolved_tool
            if tool is None and version is None:
                # A modern selection is project-bound and routing has not run yet.
                # Validate the declared built-in schema without enabling execution;
                # the SDK repeats lookup/authorization after routing below.
                discovery = getattr(server, "_tool_discovery", None)
                if discovery is not None:
                    tool = discovery.definitions.get(name)
            if tool is not None:
                if isinstance(tool, SearchResultTool) and arguments is not None:
                    arguments = tool.search_arguments(arguments)
                supplied = dict(arguments or {})
                selector = supplied.pop("unity_instance", None)
                if (
                    selector is not None
                    and not isinstance(selector, str)
                    and type(selector) is not int
                ):
                    raise ValidationError(
                        "unity_instance must be a string identifier or an integer port"
                    )
                # Only the standalone local controls are published independently of Unity.
                # A selected target or execution receipt still needs its own admission.
                show_guidance = (
                    resolved_tool is not None
                    and not config.http_remote_hosted
                    and selector is None
                    and not has_execution_options(ctx.request_context)
                    and name in _LOCAL_TARGET_CONTROL_TOOLS
                    and _trusted_builtin_callback(
                        getattr(resolved_tool, "fn", None),
                        name,
                        getattr(server, "_execution_receipts", None),
                    )
                )
                validate_tool_arguments(
                    tool,
                    supplied,
                    strict=True if server.strict_input_validation else None,
                    show_guidance=show_guidance,
                )
        schema = getattr(tool, "parameters", {}) or {}
        params = {
            key: value["default"]
            for key, value in schema.get("properties", {}).items()
            if "default" in value
        }
        params.update(arguments or {})
        builtin_names = {entry["name"] for entry in get_registered_tools()}
        public_custom = tool is not None and name not in builtin_names
        strict_local_target = config.require_explicit_target and not config.http_remote_hosted
        if strict_local_target:
            public_custom = not _trusted_builtin_callback(
                getattr(tool, "fn", None), name, getattr(server, "_execution_receipts", None)
            )
        public_params = params
        await authorize_remote_operation(name, public_params, custom=public_custom)
        if name == "get_execution_receipt" and (not strict_local_target or not public_custom):
            if execution_options(ctx) is not None:
                raise ReceiptUnavailable("receipt_control_cannot_create_receipt")
            return await call_next(context)
        receipt = None
        options = execution_options(ctx)
        selector = params.get("unity_instance")
        if (
            name == "set_active_instance"
            and not config.http_remote_hosted
            and options is None
            and selector is None
            and _trusted_builtin_callback(getattr(resolved_tool, "fn", None), name, None)
        ):
            # The public control resolves its own destination, including an optional observation.
            arguments.pop("unity_instance", None)
            await self._inject_request_identity(ctx, user_id)
            return await self._call_admitted_tool(context, call_next)
        if connection_inventory_call(server, name, params) and _trusted_builtin_callback(
            getattr(resolved_tool, "fn", None), name, None
        ):
            # Enumerate with the caller's identity even when its last Editor has disconnected.
            # The nested resource read still runs its own visibility and access policies.
            if selector is not None:
                raise ValidationError(
                    "This inventory enumerates the connection. Omit unity_instance."
                )
            if options is not None:
                raise ReceiptUnavailable("connection_inventory_has_no_receipt_project")
            arguments.pop("unity_instance", None)
            await self._inject_request_identity(ctx, user_id)
            return await call_next(context)
        if (
            options is None
            and name == "read_response"
            and isinstance(selector, str)
            and _trusted_builtin_callback(getattr(tool, "fn", None), name, None)
            and full_hash(selector.strip()) is not None
        ):
            # The built-in compares the exact selector to the stored artifact.
            # Keep it out of Unity routing and persistent project selection.
            arguments.pop("unity_instance")
            token = response_lookup_selector.set(selector.strip())
            try:
                return await call_next(context)
            finally:
                response_lookup_selector.reset(token)
        if options is not None:
            reject_continuation(ctx)
            runtime = getattr(server, "_execution_receipts", None)
            if runtime is None:
                raise ReceiptUnavailable("execution_receipts_unavailable")
            receipt = await runtime.prepare(
                options=options,
                surface="mcp-tool",
                name=name,
                # Receipt identity binds the submitted representation, including a structured query.
                arguments=context.message.arguments or {},
                semantic_context={},
                policy_params=public_params,
                custom=public_custom,
                ctx=ctx,
                version_selector=component_version(ctx),
            )
            if isinstance(receipt, ToolResult):
                # A replay bypasses live selection. Only the server-validated
                # project may own its retained bytes, even after disconnect.
                await ctx.set_state("unity_instance", options.project_hash, serializable=False)
                return receipt
            context = context.copy(
                message=context.message.model_copy(update={"arguments": receipt.identity.arguments})
            )
        try:
            if (
                config.http_remote_hosted
                and name == "set_active_instance"
                and _trusted_builtin_callback(getattr(tool, "fn", None), name, None)
            ):
                # This control selects its own destination. Bind hosted admission
                # and any receipt to that Editor, even if the old grant expired.
                await self._inject_request_identity(ctx, user_id)
                destination = await self._resolve_instance_value(params["instance"], ctx)
                if selector is not None and selector not in (params["instance"], destination):
                    routed_instance = await self._resolve_instance_value(selector, ctx)
                    if routed_instance != destination:
                        raise ValidationError(
                            "unity_instance and instance select different Unity instances."
                        )
                routed = {
                    **context.message.arguments,
                    "instance": destination,
                    "unity_instance": destination,
                }
                context = context.copy(
                    message=context.message.model_copy(update={"arguments": routed})
                )
            return await self._route_validated_tool(
                context,
                call_next,
                user_id,
                name,
                params,
                public_params,
                public_custom,
                receipt,
                tool=tool,
            )
        finally:
            if receipt is not None:
                receipt.close()

    async def _route_validated_tool(
        self,
        context,
        call_next,
        user_id,
        name,
        params,
        public_params,
        public_custom,
        receipt,
        *,
        tool,
    ):
        # Authentication and SDK schema validation precede the execution clock.
        # Selection, tenant membership and the tool's transport work share it.
        from transport.unity_transport import _is_http_transport

        if not _is_http_transport() or not PluginHub.is_configured():
            if name == "refresh_unity":
                return await self._call_refresh_with_selection_budget(
                    context, call_next, user_id, public_params, public_custom, receipt
                )
            return await self._call_selected_tool(
                context,
                call_next,
                user_id,
                public_name=name,
                public_params=public_params,
                public_custom=public_custom,
                tool=tool,
                receipt=receipt,
            )
        self._refresh_tool_visibility_metadata_from_registry()
        command = self._tool_alias_to_unity_target.get(name, name)
        if name == "execute_custom_tool":
            command = params.get("tool_name", name)
            params = params.get("parameters") or {}
        from services.registry.operation_budget import derived_command_budget

        timeout_s = PluginHub._command_timeouts(command, params)[1]
        derived = derived_command_budget(name, public_params)
        if derived and _trusted_builtin_callback(getattr(tool, "fn", None), name, None):
            timeout_s = max(timeout_s, derived)
        if command == "refresh_unity" and params.get("wait_for_ready", True):
            from services.tools.refresh_unity import REFRESH_READY_TIMEOUT_SECONDS

            timeout_s = max(timeout_s, REFRESH_READY_TIMEOUT_SECONDS + 5.0)
        started_at = asyncio.get_running_loop().time()
        wait_token = None
        selection_deadline = None
        selector = public_params.get("unity_instance")
        if name == "get_test_job" and isinstance(selector, str) and full_hash(selector.strip()):
            from services.registry.operation_budget import bounded_test_wait_seconds
            from services.tools.test_job_wait import test_job_wait_deadline

            # Selection precedes public operation admission. Start its polling allowance
            # here so reconnects, the handler and an optional Task share the original clock.
            wait_timeout = TypeAdapter(int | None).validate_python(
                public_params.get("wait_timeout")
            )
            if wait_timeout is not None and wait_timeout > 0:
                if _trusted_builtin_callback(getattr(tool, "fn", None), name, None):
                    timeout_s = max(timeout_s, bounded_test_wait_seconds(wait_timeout))
                selection_deadline = started_at + min(wait_timeout, timeout_s)
                wait_token = test_job_wait_deadline.set(selection_deadline)
        budget = _CommandBudget(started_at + timeout_s)
        scope = asyncio.timeout_at(budget.expires_at)
        token = http_request_budget.set(_HttpRequestBudget(started_at, budget, scope))
        try:
            async with scope:
                if name == "refresh_unity":
                    return await self._call_refresh_with_selection_budget(
                        context, call_next, user_id, public_params, public_custom, receipt
                    )
                return await self._call_selected_tool(
                    context,
                    call_next,
                    user_id,
                    public_name=name,
                    public_params=public_params,
                    public_custom=public_custom,
                    tool=tool,
                    receipt=receipt,
                    selection_deadline=selection_deadline,
                )
        except TimeoutError:
            if not scope.expired():
                raise
            result = budget.timeout_response(command)
            if retry := _observation_retry(name, public_params, public_custom):
                from transport.command_budget import unavailable_observation

                result = unavailable_observation(result, retry)
            return ToolResult(structured_content=result, is_error=True)
        finally:
            http_request_budget.reset(token)
            if wait_token is not None:
                test_job_wait_deadline.reset(wait_token)

    async def _call_refresh_with_selection_budget(
        self, context, call_next, user_id, public_params, public_custom, receipt
    ):
        from services.tools.refresh_unity import (
            REFRESH_READY_TIMEOUT_SECONDS,
            refresh_request_deadline,
            refresh_selection_timeout,
        )

        deadline = time.monotonic() + public_params.get(
            "timeout_seconds", REFRESH_READY_TIMEOUT_SECONDS
        )
        token = refresh_request_deadline.set(deadline)
        scope = asyncio.timeout_at(deadline)

        async def selected(selected_context):
            # The handler now owns this same absolute ceiling and classifies
            # native dispatch uncertainty. Only selection is owned by this scope.
            scope.reschedule(None)
            return await call_next(selected_context)

        try:
            async with scope:
                return await self._call_selected_tool(
                    context,
                    selected,
                    user_id,
                    public_name="refresh_unity",
                    public_params=public_params,
                    public_custom=public_custom,
                    receipt=receipt,
                )
        except TimeoutError:
            if not scope.expired():
                raise
            return ToolResult(
                structured_content=refresh_selection_timeout().model_dump(), is_error=True
            )
        finally:
            refresh_request_deadline.reset(token)

    async def _call_selected_tool(
        self,
        context: MiddlewareContext,
        call_next,
        user_id,
        *,
        public_name,
        public_params,
        public_custom,
        tool=None,
        receipt: PreparedExecution | None = None,
        selection_deadline: float | None = None,
    ):
        ctx = context.fastmcp_context
        selection_options = {}
        if not public_custom and addresses_job(public_name, public_params, sdk=True):
            selection_options["job_target"] = True
        if config.require_explicit_target and not config.http_remote_hosted:
            reads_project_resource = (
                public_name == "manage_tools" and public_params.get("action") == "read_resource"
            ) or (public_name == "read_unity_resource" and public_params.get("uri") is not None)
            if (
                public_custom
                or public_name not in _LOCAL_TARGET_CONTROL_TOOLS
                or reads_project_resource
            ):
                try:
                    permissions = required_permissions(
                        public_name, public_params, custom=public_custom
                    )
                except (OperationPermissionError, ValueError) as error:
                    raise ToolError(
                        "explicit_unity_target_classification_failed: Operation permissions "
                        "could not be determined; no Unity operation was dispatched."
                    ) from error
                selection_options["require_explicit"] = bool(permissions - {Permission.READ})
        selection = self._inject_unity_instance(
            context,
            authenticated_user_id=user_id,
            allow_reconnect=(
                public_name == "get_compile_job"
                or selection_deadline is not None
                or (
                    isinstance(public_params.get("unity_instance"), str)
                    and _observation_retry(public_name, public_params, public_custom) is not None
                )
            ),
            **selection_options,
        )
        try:
            if selection_deadline is None:
                await selection
            else:
                scope = asyncio.timeout_at(selection_deadline)
                try:
                    async with scope:
                        await selection
                except TimeoutError:
                    if not scope.expired():
                        raise
                    from services.tools.test_job_wait import unobserved_test_job

                    result = unobserved_test_job(public_params["job_id"])
                    return ToolResult(structured_content=result.model_dump())
        except _SavedProjectUnavailable:
            if receipt is not None or not _static_discovery_call(tool, public_name, public_params):
                raise
        except (ConnectionError, ValueError, NoUnitySessionError) as error:
            if selection_options.get("require_explicit"):
                raise ToolError(_TARGET_UNAVAILABLE) from error
            raise

        await self._admit_selected_tool(context, getattr(context.message, "name", None), user_id)
        if config.http_remote_hosted:
            # Native payloads omit public wrapper work such as ready waits.
            # Admit the selected plugin's complete normalized public operation
            # before the handler can start any of that work.
            await authorize_remote_operation(
                public_name, public_params, custom=public_custom, ctx=ctx
            )
        if receipt is not None:
            selected = await ctx.get_state("unity_instance")
            if not isinstance(selected, str) or full_hash(selected) != receipt.options.project_hash:
                raise ReceiptUnavailable("execution_receipt_project_mismatch")
            captured_session = await ctx.get_state("unity_session_id")
            captured_identity = await ctx.get_state(self._TOOL_IDENTITY_STATE_KEY)
            if captured_identity is None and isinstance(captured_session, str):
                captured_identity = await PluginHub.capture_tool_identity(captured_session)
            if isinstance(captured_identity, _ConnectionReadIdentity):
                receipt.target = captured_identity.session_id, captured_identity.generation

            def matches_selected(identity):
                return (
                    isinstance(identity, _ConnectionReadIdentity)
                    and isinstance(captured_identity, _ConnectionReadIdentity)
                    and (
                        identity.session_id,
                        identity.user_id,
                        identity.socket_id,
                        identity.generation,
                    )
                    == (
                        captured_identity.session_id,
                        captured_identity.user_id,
                        captured_identity.socket_id,
                        captured_identity.generation,
                    )
                )

            async def before_handler():
                if isinstance(captured_session, str):
                    if not matches_selected(
                        await PluginHub.capture_tool_identity(captured_session)
                    ):
                        raise ReceiptUnavailable("execution_receipt_generation_changed")
                if config.http_remote_hosted:
                    await authorize_remote_operation(
                        public_name, public_params, custom=public_custom, ctx=ctx
                    )
                    if not matches_selected(
                        await PluginHub.capture_tool_identity(captured_session)
                    ):
                        raise ReceiptUnavailable("execution_receipt_generation_changed")

            return await receipt.execute(
                lambda: self._call_admitted_tool(context, call_next), before_handler=before_handler
            )
        return await self._call_admitted_tool(context, call_next)

    async def _call_admitted_tool(self, context, call_next):
        try:
            async with selected_project_scope(context.fastmcp_context):
                return await call_next(context)
        except ValidationError as error:
            cause = sdk_argument_validation_cause(error)
            if cause is None:
                raise
            name = context.message.name
            # Admission plus SDK visibility proves the ordinary local projection.
            # Hosted, resource-backed and projected observations have extra listing policy.
            if (
                config.http_remote_hosted
                or name in RESOURCE_INVENTORIES
                or name in FIXED_OBSERVATION_ACTIONS
            ):
                raise tool_argument_error(None, cause) from None
            ctx = context.fastmcp_context
            version = component_version(ctx)
            tool = (
                await ctx.fastmcp.get_tool(name, version=VersionSpec(eq=version))
                if version is not None
                else await ctx.fastmcp.get_tool(name)
            )
            raise tool_argument_error(tool, cause, show_guidance=tool is not None) from None

    async def _admit_selected_tool(self, context, tool_name, user_id):
        self._refresh_tool_visibility_metadata_from_registry()
        if config.http_remote_hosted:
            ctx = context.fastmcp_context
            session_id = await ctx.get_state("unity_session_id")
            identity = (
                await PluginHub.capture_tool_identity(session_id)
                if session_id is not None
                else None
            )
            await ctx.set_state(self._TOOL_IDENTITY_STATE_KEY, identity, serializable=False)
            allowed = await self._selected_tool_is_visible(context, tool_name, user_id)
            if allowed is None:
                enabled_names = await self._resolve_enabled_tool_names_for_context(context)
                allowed = self._is_tool_visible(tool_name, enabled_names or set())
        elif tool_name not in self._server_only_tool_names:
            observed_stdio = await self._prepare_stdio_catalog(context.fastmcp_context)
            enabled_names = await self._resolve_enabled_tool_names_for_context(
                context, checked_stdio=observed_stdio
            )
            allowed = (enabled_names is None and observed_stdio is None) or self._is_tool_visible(
                tool_name, enabled_names or set()
            )
        else:
            return
        if not allowed:
            from mcp.shared.exceptions import MCPError
            from mcp_types import INVALID_PARAMS

            raise MCPError(
                INVALID_PARAMS, "Tool is disabled or unavailable for this Unity instance"
            )

    async def _selected_tool_is_visible(
        self, context, tool_name: str | None, user_id: str
    ) -> bool | None:
        """Use live selected membership; None alone permits the existing fallback."""
        if (
            not isinstance(tool_name, str)
            or not tool_name
            or tool_name in self._server_only_tool_names
        ):
            return True
        ctx = context.fastmcp_context
        identity = await ctx.get_state(self._TOOL_IDENTITY_STATE_KEY)
        if identity is False:
            return False
        if not isinstance(identity, _ConnectionReadIdentity):
            return None
        active_instance = await ctx.get_state("unity_instance")
        project_hashes = self._resolve_candidate_project_hashes(active_instance)
        if not project_hashes:
            return False
        target = self._tool_alias_to_unity_target.get(tool_name)
        names = (tool_name, target) if target else (tool_name,)
        if tool_name in FIXED_OBSERVATION_ACTIONS:
            names = (FIXED_OBSERVATION_ACTIONS[tool_name][0],)
        return await PluginHub.has_tool_for_identity(identity, project_hashes[0], user_id, names)

    async def observed_unavailable_tools(self, ctx: Context, names: set[str]) -> set[str]:
        """Report denials from the resolved Editor's existing catalog, when known."""
        active_instance = await ctx.get_state("unity_instance")
        if not active_instance:
            return set()
        if (config.transport_mode or "stdio").lower() == "stdio":
            enabled_names = await self._resolve_enabled_tool_names_for_context(
                SimpleNamespace(fastmcp_context=ctx), published_only=True
            )
            if enabled_names is None:
                return set()
        else:
            session_id = await ctx.get_state("unity_session_id")
            project_hashes = self._resolve_candidate_project_hashes(active_instance)
            if not isinstance(session_id, str) or not project_hashes:
                return set()
            user_id = await ctx.get_state("user_id") if config.http_remote_hosted else None
            snapshot = await PluginHub.get_catalog_for_project(project_hashes[0], user_id=user_id)
            if snapshot is None or snapshot[0] != session_id or not snapshot[2]:
                return set()
            enabled_names = set(snapshot[3])
        self._refresh_tool_visibility_metadata_from_registry()
        return {name for name in names if not self._is_tool_visible(name, enabled_names)}

    async def check_resource_access(self, context: MiddlewareContext) -> None:
        """Apply the hosted URI grant to SDK metadata checks without selecting an Editor."""
        try:
            await authorize_remote_resource(str(context.message.uri))
        except OperationPermissionError as exc:
            raise AuthorizationError(str(exc)) from exc

    async def on_read_resource(self, context: MiddlewareContext, call_next):
        """Inject active Unity instance into resource context if available."""
        uri = str(getattr(context.message, "uri", ""))
        if (
            uri == "mcpforunity://editor/state"
            and (config.transport_mode or "stdio").lower() == "http"
            and PluginHub.is_configured()
        ):
            return await self._read_http_editor_state(context, call_next)
        await authorize_remote_resource(uri)
        if (
            uri in RESOURCE_INVENTORIES.values()
            and internal_resource_read_target(context.fastmcp_context, uri) is not None
        ):
            return await call_next(context)
        if uri == "mcpforunity://instances":
            # Discovery needs the principal, even if the session's selected Editor is offline.
            await self._inject_request_identity(context.fastmcp_context)
            return await call_next(context)
        if uri in {TEST_RESULTS_URI, "mcpforunity://doctor/runtime", "mcpforunity://doctor/config"}:
            return await call_next(context)
        if uri.startswith("ui:"):
            raise ValueError("Unsupported Apps resource URI")
        if (
            uri
            in {
                "mcpforunity://capabilities",
                "mcpforunity://doctor",
                "mcpforunity://tool-diagnostics",
            }
            or uri.split("?", 1)[0] == "mcpforunity://capabilities/scoped"
            or uri.startswith("mcpforunity://tool-diagnostics/")
        ):
            from services.capabilities import capability_read_scope

            with capability_read_scope() as deadline:
                with anyio.move_on_at(deadline):
                    await self._inject_unity_instance(context, allow_reconnect=False)
                async with selected_project_scope(context.fastmcp_context):
                    return await call_next(context)
        from transport.protocol import editor_read_binding, editor_read_scope

        if editor_read_binding(uri) is not None:
            await self._inject_unity_instance(context, allow_reconnect=False)
            async with (
                selected_project_scope(context.fastmcp_context),
                editor_read_scope(context.fastmcp_context, uri),
            ):
                return await call_next(context)
        if uri in {"mcpforunity://prefab-api", "mcpforunity://scene/gameobject-api"}:
            await self._inject_unity_instance(context, allow_reconnect=False)
            return await call_next(context)
        skill = uri.startswith("skill://")
        try:
            await self._inject_unity_instance(context, allow_reconnect=not skill)
        except _SavedProjectUnavailable:
            from services.resource_inventory import PublishedSnapshotResource

            # A dynamic resource cannot assume this exemption by copying a skill URI.
            if (
                not skill
                or type(await context.fastmcp_context.fastmcp.get_resource(uri))
                is not PublishedSnapshotResource
            ):
                raise
        if parent := editor_observation_parent(uri):
            ctx = context.fastmcp_context
            if not await ctx.get_state("unity_instance"):
                raise ValueError("Select a Unity instance before reading this resource.")
            await self._admit_selected_tool(context, parent, await ctx.get_state("user_id"))
        async with selected_project_scope(context.fastmcp_context):
            return await call_next(context)

    async def _read_http_editor_state(self, context, call_next):
        from services.resources.editor_state import unavailable_editor_state

        started = asyncio.get_running_loop().time()
        deadline = started + PluginHub._command_timeouts("get_editor_state", {})[1]
        if enclosing := http_request_budget.get():
            deadline = min(deadline, enclosing.budget.expires_at)
        budget = _CommandBudget(deadline)
        if enclosing is not None:
            previous = enclosing.budget.execution_evidence()
            if previous.dispatched:
                enclosing.budget.prior_dispatch = previous
            enclosing.budget.active = budget
        scope = asyncio.timeout_at(deadline)
        token = http_request_budget.set(
            _HttpRequestBudget(started, budget, scope, hard_expires_at=deadline)
        )
        try:
            async with scope:
                await authorize_remote_resource(str(context.message.uri))
                await self._inject_unity_instance(context, allow_reconnect=False)
                async with selected_project_scope(context.fastmcp_context):
                    return await call_next(context)
        except TimeoutError:
            if not scope.expired():
                raise
            if budget.active is None:
                # A timeout during selection or SDK access checks cannot serve resource contents.
                raise ResourceError(
                    "Timed out resolving or reading the selected Editor state."
                ) from None
            response = unavailable_editor_state(budget.timeout_response("get_editor_state"))
            return ResourceResult(response.model_dump_json())
        finally:
            http_request_budget.reset(token)

    async def _select_list_instance(self, context):
        try:
            await self._inject_unity_instance(context, allow_reconnect=False)
        except _SavedProjectUnavailable:
            # Static discovery needs no live Editor. Keep the saved choice for future checks.
            return
        except _InstanceSelectionError as error:
            from mcp.shared.exceptions import MCPError
            from mcp_types import INVALID_PARAMS

            raise MCPError(INVALID_PARAMS, str(error)) from None

    async def on_list_resources(self, context: MiddlewareContext, call_next):
        await authorize_remote_resource()
        if not is_internal_resource_list(context):
            await self._select_list_instance(context)
        return await call_next(context)

    async def on_list_resource_templates(self, context: MiddlewareContext, call_next):
        await authorize_remote_resource()
        if not is_internal_resource_list(context):
            await self._select_list_instance(context)
        return await call_next(context)

    async def on_list_tools(self, context: MiddlewareContext, call_next):
        """Filter MCP tool listing to the Unity-enabled set when session data is available."""
        await authorize_remote_resource()
        try:
            if not is_internal_catalog_list(context):
                await self._select_list_instance(context)
        except Exception as exc:
            if "unity_instance" in _request_target_metadata(context.fastmcp_context) or (
                isinstance(exc, RuntimeError) and "authentication" in str(exc).lower()
            ):
                raise
            _diag.warning(
                "on_list_tools: _inject_unity_instance failed (%s: %s), continuing without instance",
                type(exc).__name__,
                exc,
            )

        return await self.list_tools_for_context(
            context.fastmcp_context, lambda: call_next(context)
        )

    async def _prepare_stdio_catalog(self, ctx) -> tuple[str, str | None] | None:
        """Read a newly observed v2 Editor's policy before listing or calling its tools."""
        pool = current_stdio_catalog_pool()
        if pool is None:
            return None
        from services.custom_tool_service import CustomToolService
        from services.tools import sync_tool_visibility_from_unity
        from transport.legacy.unity_connection import get_stdio_catalog_generation

        instance = await ctx.get_state("unity_instance")
        target = pool._known_instances.get(instance)
        service = CustomToolService._instance
        if not getattr(target, "listener_generation", None):
            return None
        if target.status != "running" or service is None or service._mcp is not ctx.fastmcp:
            return instance, None
        generation = await get_stdio_catalog_generation(instance)
        if service.get_stdio_availability(target.hash, generation) is not None:
            return instance, generation

        # Share a bounded read across overlapping lists. Retry a failed launch
        # on the pool's ordinary discovery cadence, or immediately on replacement.
        launch = (instance, target.listener_generation)
        budget = config.framed_receive_timeout
        now = time.monotonic()
        deadline = now + budget
        self._stdio_catalog_reads = {
            key: attempt
            for key, attempt in self._stdio_catalog_reads.items()
            if attempt.retry_at > now or not attempt.completed.is_set()
        }
        with anyio.move_on_after(budget):
            while (attempt := self._stdio_catalog_reads.get(launch)) is not None:
                await attempt.completed.wait()
                if not attempt.abandoned:
                    break
                # The next waiter becomes the owner under its own request context.
                generation = await get_stdio_catalog_generation(instance)
                current = pool._known_instances.get(instance)
                if (
                    current_stdio_catalog_pool() is not pool
                    or getattr(current, "listener_generation", None) != launch[1]
                    or current.status != "running"
                    or CustomToolService._instance is not service
                ):
                    return instance, None
                if service.get_stdio_availability(target.hash, generation) is not None:
                    return instance, generation
        remaining = deadline - time.monotonic()
        if (
            attempt is None
            and remaining > 0
            and len(self._stdio_catalog_reads) < pool.MAX_CONNECTIONS
        ):
            attempt = _StdioCatalogRead(time.monotonic() + pool._scan_interval)
            self._stdio_catalog_reads[launch] = attempt
            try:
                with anyio.move_on_after(remaining):
                    await sync_tool_visibility_from_unity(instance, notify=False, deadline=deadline)
            except asyncio.CancelledError:
                attempt.abandoned = True
                del self._stdio_catalog_reads[launch]
                raise
            finally:
                attempt.completed.set()
        generation = await get_stdio_catalog_generation(instance)
        if (
            attempt is not None
            and attempt.completed.is_set()
            and self._stdio_catalog_reads.get(launch) is attempt
            and service.get_stdio_availability(target.hash, generation) is not None
        ):
            self._stdio_catalog_reads.pop(launch, None)
        return instance, generation

    async def list_tools_for_context(self, ctx, collect):
        """Filter an inventory using this request's already-resolved routing state."""
        observed_stdio = await self._prepare_stdio_catalog(ctx)
        tools = await collect()
        if config.http_remote_hosted:
            builtin_names = {tool["name"] for tool in get_registered_tools()} | {
                "get_execution_receipt"
            }
            tools = [tool for tool in tools if getattr(tool, "name", None) in builtin_names]

        tool_names_from_fastmcp = sorted(getattr(t, "name", "?") for t in tools)
        bindings = {
            name: uri
            for name, uri in RESOURCE_INVENTORIES.items()
            if name in tool_names_from_fastmcp
        }
        if bindings:
            from services.resource_inventory import unavailable_inventories

            unavailable = await unavailable_inventories(ctx, bindings)
            tools = [tool for tool in tools if tool.name not in unavailable]
        # A projected read cannot advertise a parent hidden by this SDK session,
        # even when its Unity-side command is available to the project.
        tools = [
            tool
            for tool in tools
            if tool.name not in FIXED_OBSERVATION_ACTIONS
            or FIXED_OBSERVATION_ACTIONS[tool.name][0] in tool_names_from_fastmcp
        ]
        _diag.debug(
            "on_list_tools: FastMCP returned %d tools: %s",
            len(tools),
            tool_names_from_fastmcp,
        )

        if not self._should_filter_tool_listing() and not config.http_remote_hosted:
            _diag.debug("on_list_tools: skipping middleware filter (HTTP PluginHub not configured)")
            return project_test_results_tools(ctx, tools)

        self._refresh_tool_visibility_metadata_from_registry()
        enabled_tool_names = await self._resolve_enabled_tool_names_for_context(
            SimpleNamespace(fastmcp_context=ctx), checked_stdio=observed_stdio
        )
        if enabled_tool_names is None:
            if not config.http_remote_hosted and not observed_stdio:
                _diag.debug(
                    "on_list_tools: no Unity session data, returning %d tools from FastMCP as-is",
                    len(tools),
                )
                return project_test_results_tools(ctx, tools)
            enabled_tool_names = set()

        filtered = []
        for tool in tools:
            tool_name = getattr(tool, "name", None)
            if self._is_tool_visible(tool_name, enabled_tool_names):
                filtered.append(tool)

        _diag.debug(
            "on_list_tools: filtered %d/%d tools visible (Unity register_tools). enabled_names=%s",
            len(filtered),
            len(tools),
            sorted(enabled_tool_names),
        )
        return project_test_results_tools(ctx, filtered)

    def _should_filter_tool_listing(self) -> bool:
        transport = (config.transport_mode or "stdio").lower()
        return transport == "stdio" or PluginHub.is_configured()

    async def _resolve_enabled_tool_names_for_context(
        self,
        context: MiddlewareContext,
        *,
        checked_stdio: tuple[str, str | None] | None = None,
        published_only: bool = False,
    ) -> set[str] | None:
        ctx = context.fastmcp_context
        user_id = (await ctx.get_state("user_id")) if config.http_remote_hosted else None
        active_instance = await ctx.get_state("unity_instance")
        if (config.transport_mode or "stdio").lower() == "stdio":
            from services.custom_tool_service import CustomToolService
            from transport.legacy.unity_connection import get_stdio_catalog_generation

            service = CustomToolService._instance
            if service is None or service._mcp is not ctx.fastmcp or not active_instance:
                return set() if checked_stdio is not None else None
            project = active_instance.rsplit("@", 1)[-1]
            pool = current_stdio_catalog_pool()
            if checked_stdio is None:
                generation = await get_stdio_catalog_generation(active_instance)
            else:
                selected, generation = checked_stdio
                session = pool.catalog_session_for(active_instance) if pool is not None else None
                if (
                    selected != active_instance
                    or session is None
                    or session.session_generation != generation
                ):
                    return set()
            available = service.get_stdio_availability(project, generation)
            if published_only or available is not None:
                return available
            target = pool._known_instances.get(active_instance) if pool is not None else None
            # Offline/legacy discovery remains available. A resolved v2 peer's
            # unknown catalog admits only the server's locally available controls.
            return set() if getattr(target, "listener_generation", None) else None
        project_hashes = self._resolve_candidate_project_hashes(active_instance)
        try:
            sessions_data = await PluginHub.get_sessions(user_id=user_id)
            sessions = sessions_data.sessions if sessions_data else {}
        except Exception as exc:
            logger.debug(
                "Failed to fetch sessions for tool filtering (user_id=%s, %s)",
                user_id,
                type(exc).__name__,
                exc_info=True,
            )
            return None

        session_hashes = {
            getattr(session, "hash", None)
            for session in sessions.values()
            if getattr(session, "hash", None)
        }

        if project_hashes:
            active_hash = project_hashes[0]
            # Stale active_instance should not hide all Unity-managed tools.
            if active_hash not in session_hashes:
                return None
        else:
            if not sessions:
                return None

            if len(sessions) == 1:
                only_session = next(iter(sessions.values()))
                only_hash = getattr(only_session, "hash", None)
                if only_hash:
                    project_hashes = [only_hash]
            else:
                # Multiple sessions without explicit selection: use a union so we don't
                # hide tools that are valid in at least one visible Unity instance.
                project_hashes = [hash_value for hash_value in session_hashes if hash_value]

        if not project_hashes:
            return None

        enabled_tool_names: set[str] = set()
        resolved_any_project = False
        for project_hash in project_hashes:
            try:
                snapshot = await PluginHub.get_catalog_for_project(project_hash, user_id=user_id)
            except Exception:
                logger.debug("Failed to capture tool availability", exc_info=True)
                continue
            if snapshot is not None and snapshot[2]:
                resolved_any_project = True
                enabled_tool_names.update(snapshot[3])
        return enabled_tool_names if resolved_any_project else None

    def _refresh_tool_visibility_metadata_from_registry(self) -> None:
        now = time.monotonic()
        if (
            now - self._last_tool_visibility_refresh
            < self._tool_visibility_refresh_interval_seconds
        ):
            return

        with self._metadata_lock:
            now = time.monotonic()
            if (
                now - self._last_tool_visibility_refresh
                < self._tool_visibility_refresh_interval_seconds
            ):
                return

            try:
                registry_tools = get_registered_tools()
            except Exception:
                logger.warning(
                    "Failed to refresh tool visibility metadata from registry; keeping previous metadata.",
                    exc_info=True,
                )
                self._last_tool_visibility_refresh = now
                return

            if not registry_tools and not self._has_logged_empty_registry_warning:
                logger.warning(
                    "Tool registry is empty during tool-list filtering; treating tools as unknown/visible."
                )
                self._has_logged_empty_registry_warning = True
            elif registry_tools:
                self._has_logged_empty_registry_warning = False

            unity_managed_tool_names: set[str] = set()
            tool_alias_to_unity_target: dict[str, str] = {}
            server_only_tool_names: set[str] = {"get_execution_receipt"}
            signature_entries: list[tuple[str, str]] = []

            for tool_info in registry_tools:
                tool_name = tool_info.get("name")
                if not isinstance(tool_name, str) or not tool_name:
                    continue

                unity_target = tool_info.get("unity_target", tool_name)
                if unity_target is None:
                    server_only_tool_names.add(tool_name)
                    signature_entries.append((tool_name, "<server-only>"))
                    continue

                if not isinstance(unity_target, str) or not unity_target:
                    logger.debug(
                        "Skipping tool visibility metadata with invalid unity_target: %s",
                        tool_info,
                    )
                    continue

                if unity_target == tool_name:
                    unity_managed_tool_names.add(tool_name)
                    signature_entries.append((tool_name, unity_target))
                    continue

                tool_alias_to_unity_target[tool_name] = unity_target
                unity_managed_tool_names.add(unity_target)
                signature_entries.append((tool_name, unity_target))

            signature = tuple(sorted(signature_entries, key=lambda item: item[0]))
            if signature == self._tool_visibility_signature:
                self._last_tool_visibility_refresh = now
                return

            self._unity_managed_tool_names = unity_managed_tool_names
            self._tool_alias_to_unity_target = tool_alias_to_unity_target
            self._server_only_tool_names = server_only_tool_names
            self._tool_visibility_signature = signature
            self._last_tool_visibility_refresh = now

    @staticmethod
    def _resolve_candidate_project_hashes(active_instance: str | None) -> list[str]:
        if not active_instance:
            return []

        if "@" in active_instance:
            _, _, suffix = active_instance.rpartition("@")
            return [suffix] if suffix else []

        return [active_instance]

    def _is_tool_visible(self, tool_name: str | None, enabled_tool_names: set[str]) -> bool:
        if not isinstance(tool_name, str) or not tool_name:
            return True
        if tool_name in FIXED_OBSERVATION_ACTIONS:
            return FIXED_OBSERVATION_ACTIONS[tool_name][0] in enabled_tool_names

        if tool_name in self._server_only_tool_names:
            return True

        if tool_name in enabled_tool_names:
            return True

        unity_target = self._tool_alias_to_unity_target.get(tool_name)
        if unity_target:
            return unity_target in enabled_tool_names

        # Only local servers expose globally registered extension tools.
        if tool_name not in self._unity_managed_tool_names:
            return not config.http_remote_hosted

        return False

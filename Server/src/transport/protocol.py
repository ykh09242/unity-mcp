"""MCP protocol capabilities and internal resource request context."""

from collections.abc import Iterator
from contextlib import asynccontextmanager, contextmanager
from contextvars import ContextVar

from fastmcp import Context, FastMCP
from fastmcp.server.middleware import MiddlewareContext
from mcp_types.version import MODERN_PROTOCOL_VERSIONS


_RESOURCE_LIST_METHODS = ("resources/list", "resources/templates/list")
_catalog_server: ContextVar[tuple[FastMCP, tuple[str, ...]] | None] = ContextVar(
    "unity_mcp_catalog_server", default=None
)
_resource_read: ContextVar[tuple[FastMCP, str, str | None] | None] = ContextVar(
    "unity_mcp_resource_read", default=None
)


_gameobject_read = ContextVar("unity_gameobject_resource_target", default=None)
_project_info_read = ContextVar("unity_project_info_resource_target", default=None)


def editor_read_binding(uri: str) -> ContextVar | None:
    """Keep the outer selection across nested tool and native resource middleware."""
    if uri == "mcpforunity://project/info":
        return _project_info_read
    if uri.startswith(
        ("mcpforunity://scene/gameobject/", "mcpforunity://scene/gameobject-by-handle/")
    ):
        return _gameobject_read
    return None


@asynccontextmanager
async def editor_read_scope(ctx, uri: str):
    from core.config import config
    from dataclasses import replace
    from transport.plugin_hub import PluginHub, _ConnectionReadIdentity

    binding = editor_read_binding(uri)
    if binding is None or binding.get() is not None:
        yield
        return
    if config.transport_mode.lower() != "http":
        from transport.legacy.unity_connection import capture_stdio_resource

        instance = await ctx.get_state("unity_instance")
        selected = await ctx.get_state("unity_discovered_endpoint")
        borrowed = (
            await capture_stdio_resource(instance, selected)
            if getattr(selected, "id", None) == instance and selected is not None
            else await capture_stdio_resource(instance)
        )
        token = binding.set(borrowed or False)
        try:
            yield
        finally:
            binding.reset(token)
        return
    if not PluginHub.is_configured():
        yield
        return
    session = await ctx.get_state("unity_session_id")
    selected = await ctx.get_state("unity_discovered_endpoint")
    if selected is not None and getattr(selected, "id", None) == await ctx.get_state(
        "unity_instance"
    ):
        session = getattr(selected, "session_id", session)
    user = await ctx.get_state("user_id") if config.http_remote_hosted else None
    identity = await ctx.get_state("mcpforunity.tool_permission_identity")
    if identity is None and isinstance(session, str):
        identity = await PluginHub.capture_tool_identity(session)
    pinned = (
        replace(identity, command_epoch=None)
        if isinstance(identity, _ConnectionReadIdentity)
        and identity.session_id == session
        and identity.user_id == user
        else False
    )
    if pinned is False and session is None and not await ctx.get_state("unity_instance"):
        from transport.plugin_hub import InstanceSelectionRequiredError, NoUnitySessionError

        try:
            await PluginHub._resolve_session_id(None, user_id=user, retry_on_reload=False)
        except InstanceSelectionRequiredError as exc:
            pinned = {
                "success": False,
                "error": str(exc),
                "hint": "select_instance",
                "data": {
                    "reason": "instance_selection_required",
                    "available_instances": exc.available_instances,
                },
            }
        except NoUnitySessionError:
            pass
    token = binding.set(pinned)
    try:
        yield
    finally:
        binding.reset(token)


def gameobject_read_identity():
    return _gameobject_read.get()


def project_info_read_identity():
    return _project_info_read.get()


@contextmanager
def internal_catalog(server: FastMCP, *methods: str) -> Iterator[None]:
    """Run listing policies inside the tool request that already owns routing and delivery."""
    token = _catalog_server.set((server, methods))
    try:
        yield
    finally:
        _catalog_server.reset(token)


def internal_resource_catalog(server: FastMCP):
    return internal_catalog(server, *_RESOURCE_LIST_METHODS)


def is_internal_catalog_list(context: MiddlewareContext) -> bool:
    scope = _catalog_server.get()
    if scope is None or getattr(context, "method", None) not in scope[1]:
        return False
    request_context = getattr(context, "fastmcp_context", None)
    return getattr(request_context, "fastmcp", None) is scope[0]


def is_internal_resource_list(context: MiddlewareContext) -> bool:
    return is_internal_catalog_list(context) and context.method in _RESOURCE_LIST_METHODS


@contextmanager
def internal_resource_read(server: FastMCP, uri: str, instance: str | None) -> Iterator[None]:
    """Run a fixed resource's middleware within the calling tool's response."""
    token = _resource_read.set((server, uri, instance))
    try:
        yield
    finally:
        _resource_read.reset(token)


def internal_resource_read_scope(
    ctx: Context | None, uri: str
) -> tuple[FastMCP, str, str | None] | None:
    """Return the enclosing tool read only for its originating server and URI."""
    scope = _resource_read.get()
    if scope is not None and ctx is not None and ctx.fastmcp is scope[0] and uri == scope[1]:
        return scope
    return None


def internal_resource_read_target(ctx: Context | None, uri: str) -> str | None:
    """A connection-wide inventory has no selected project."""
    scope = internal_resource_read_scope(ctx, uri)
    return scope[2] if scope is not None else None


def is_sessionless(ctx: Context) -> bool:
    request_context = ctx.request_context
    return (
        request_context is not None and request_context.protocol_version in MODERN_PROTOCOL_VERSIONS
    )

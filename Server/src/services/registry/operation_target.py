"""Capture bounded invocation fences without retaining requests or credentials."""

from dataclasses import dataclass, field, replace
from collections.abc import Callable, Awaitable

from core.config import config
from services.registry.operation_scheduler import OperationScope, OperationScopeChanged
from transport.native_arbitration import CAPABILITY, valid_generation
from transport.command_resume import CommandResumeOwner, ORIGIN_CAPABILITY
from transport.local_project_context import (
    full_hash,
    local_project_context,
    project_root_digest,
    selected_project_matches,
)
from services.operation_permissions import JsonValue


@dataclass(frozen=True, slots=True)
class OperationTarget:
    scope: OperationScope
    is_current: Callable[[], bool] = field(repr=False, compare=False)
    negotiated: bool = False
    authorize_public: (
        Callable[[str, dict[str, JsonValue]], Awaitable[Callable[[], None]]] | None
    ) = field(default=None, repr=False, compare=False)
    transport_generation: str | None = None
    public_available: Callable[[tuple[str, ...], object | None], Awaitable[bool]] | None = field(
        default=None, repr=False, compare=False
    )
    capacity_error: Callable[[], dict[str, JsonValue] | None] | None = field(
        default=None, repr=False, compare=False
    )
    resume_generation: str | None = None
    origin_generation: str | None = None
    stdio_project: tuple[str, str] | None = field(default=None, repr=False)
    http_session_id: str | None = field(default=None, repr=False)


async def capture_public_target(
    instance: str | None, *, user_id: str | None = None, deadline: float | None = None
) -> OperationTarget | None:
    """A refused selection cannot fall through to an unbound public callback."""
    return await capture_target(instance, user_id=user_id, deadline=deadline, reject_stale=True)


async def capture_target(
    instance: str | None,
    *,
    user_id: str | None = None,
    deadline: float | None = None,
    reject_stale: bool = False,
) -> OperationTarget | None:
    """Pin a resolved instance's actual socket generation before waiting."""
    guard = local_project_context.get()
    if guard is not None:
        from transport.plugin_hub import PluginHub

        selected = guard.selection
        if (
            selected is None
            or config.transport_mode != "http"
            or config.http_remote_hosted
            or full_hash(instance or "") != selected.project_hash
            or user_id != selected.user_id
        ):
            return None
        target = await capture_http_target(selected.session_id)
        if target is None:
            return None

        def current() -> bool:
            return (
                target.is_current()
                and PluginHub._connections.get(selected.session_id) is selected.websocket
                and selected.matches(
                    PluginHub._registry,
                    selected.session_id,
                    selected.websocket,
                    selected.registry._sessions.get(selected.session_id),
                )
            )

        return replace(target, is_current=current) if current() else None
    if (config.transport_mode or "stdio").lower() == "http":
        from transport.plugin_hub import PluginHub, NoUnitySessionError

        if PluginHub._registry is None:
            return None
        try:
            session_id = await PluginHub._resolve_session_id(
                instance, user_id=user_id, retry_on_reload=False
            )
        except NoUnitySessionError:
            return None
        return await capture_http_target(session_id)
    from transport.legacy import unity_connection as legacy

    owner = CommandResumeOwner(deadline) if reject_stale else None
    try:
        connection = await legacy._select_connection(instance, deadline, None, command_owner=owner)
    except legacy._StdioTargetUnavailable as error:
        if reject_stale and error.reason == "stale_connection":
            raise OperationScopeChanged() from error
        return None
    except (ConnectionError, RuntimeError):
        return None
    target = capture_stdio_target(connection)
    if owner is not None and target.stdio_project != owner.stdio_project:
        raise OperationScopeChanged()
    return target


def capture_stdio_target(connection) -> OperationTarget:
    from transport.legacy import unity_connection as legacy

    pool = legacy._unity_connection_pool
    instance = connection.instance_id or "stdio:" + str(connection.port)
    project = legacy._project_key(connection.selected_target)
    generation = connection.session_generation if connection is not None else None
    native = (
        connection.authenticated_session.arbitration_generation
        if connection is not None and connection.authenticated_session is not None
        else None
    )
    resume = getattr(connection.authenticated_session, "resume_generation", None)
    scope = OperationScope(
        "local",
        instance.rsplit("@", 1)[-1].lower(),
        (generation or "unconnected") + ":" + (native or "legacy"),
    )

    def current() -> bool:
        return (
            legacy._unity_connection_pool is pool
            and (pool is None or pool._connections.get(instance) is connection)
            and (
                connection is None
                or not connection._retired
                and legacy._project_key(connection.selected_target) == project
                and connection.session_generation == generation
                and (
                    connection.authenticated_session.arbitration_generation
                    if connection.authenticated_session is not None
                    else None
                )
                == native
                and getattr(connection.authenticated_session, "resume_generation", None) == resume
            )
        )

    session = connection.authenticated_session if connection is not None else None
    negotiated = (
        session is not None and CAPABILITY in session.capabilities and valid_generation(native)
    )

    async def available(names: tuple[str, ...], server: object | None) -> bool:
        from services.custom_tool_service import CustomToolService

        service = CustomToolService._instance
        if service is None or service._mcp is not server:
            return True
        catalog = service.get_stdio_availability(scope.instance, generation)
        return catalog is None or any(name in catalog for name in names)

    return OperationTarget(
        scope,
        current,
        negotiated,
        transport_generation=generation,
        stdio_project=project,
        public_available=available,
        resume_generation=(
            resume
            if negotiated
            and "command_resume_v1" in session.capabilities
            and valid_generation(resume)
            else None
        ),
        origin_generation=(
            native
            if session is not None
            and ORIGIN_CAPABILITY in session.capabilities
            and valid_generation(native)
            else None
        ),
    )


async def capture_http_target(session_id: str, *, hub=None) -> OperationTarget | None:
    from transport.plugin_hub import PluginHub

    hub = hub or PluginHub
    registry = hub._registry
    if registry is None:
        return None
    session = await registry.get_session(session_id)
    socket = hub._connections.get(session_id)
    if session is None or socket is None or not selected_project_matches(session):
        return None
    generation = getattr(socket.state, "plugin_generation", None)
    native = getattr(socket.state, "plugin_arbitration_generation", None)
    resume = getattr(socket.state, "plugin_resume_generation", None)
    scope = OperationScope(
        "remote:" + session.user_id if session.user_id is not None else "local",
        session.project_hash,
        (generation or "unregistered") + ":" + (native or "legacy"),
        local_root_digest=(
            project_root_digest(session.project_path) if not config.http_remote_hosted else None
        ),
    )

    def current() -> bool:
        return (
            hub._registry is registry
            and hub._connections.get(session_id) is socket
            and getattr(socket.state, "plugin_generation", None) == generation
            and getattr(socket.state, "plugin_arbitration_generation", None) == native
            and getattr(socket.state, "plugin_resume_generation", None) == resume
            and getattr(socket.state, "user_id", None) == session.user_id
        )

    async def authorize(name: str, params: dict[str, JsonValue]) -> Callable[[], None]:
        from services.credential_lease import require_credential_lease, CredentialLeaseError
        from services.operation_permissions import authorize_operation

        requester = await require_credential_lease()
        authority = hub._socket_lease(socket)
        if authority is None or authority.user_id != requester.user_id:
            raise CredentialLeaseError()
        await authority.check()
        authorize_operation(authority.permissions, name, params)

        def check_now() -> None:
            if not current():
                raise OperationScopeChanged()
            if hub._socket_lease(socket) is not authority:
                raise CredentialLeaseError()
            requester.check_now()
            authority.check_now()

        return check_now

    async def available(names: tuple[str, ...], _server: object | None) -> bool:
        fresh = await registry.get_session(session_id)
        return (
            current()
            and fresh is session
            and (not fresh.tools_known or any(name in fresh.tools for name in names))
        )

    return OperationTarget(
        scope,
        current,
        hub._supports(socket, CAPABILITY) and valid_generation(native),
        authorize if config.http_remote_hosted else None,
        generation,
        available,
        lambda: hub._pending_capacity_error(session_id, session.user_id),
        resume if hub._supports(socket, "command_resume_v1") and valid_generation(resume) else None,
        native if hub._supports(socket, ORIGIN_CAPABILITY) and valid_generation(native) else None,
        http_session_id=session_id,
    )

"""Authenticate remote requests and own connected credential authorization lifetimes."""

import asyncio
from contextlib import AsyncExitStack
from ipaddress import IPv4Address, IPv6Address, ip_address
from urllib.parse import parse_qs, urlsplit
from uuid import UUID
from weakref import WeakKeyDictionary

import anyio
from fastmcp.server.auth.middleware import RequireAuthMiddleware
from fastmcp.server.http import StreamableHTTPASGIApp
from mcp.server.streamable_http import MCP_SESSION_ID_HEADER, StreamableHTTPServerTransport
from mcp_types.version import HANDSHAKE_PROTOCOL_VERSIONS
from starlette._utils import get_route_path
from starlette.datastructures import Headers
from starlette.responses import JSONResponse, Response
from starlette.routing import Route
from starlette.types import ASGIApp, Message, Receive, Scope, Send

from core.constants import API_KEY_HEADER
from core.config import config
from services.api_key_service import ApiKeyService
from services.credential_lease import CredentialLeaseError
from transport.socket_write_guard import (
    SOCKET_SEND_BOUNDARY_STATE,
    SocketSendBoundary,
    socket_write_guard,
)

AUTHENTICATED_USER_STATE = "unity_mcp_authenticated_user_id"
AUTHENTICATED_LEASE_STATE = "unity_mcp_authenticated_credential_lease"
VERIFIED_CLIENT_IP_HEADER = "X-Unity-MCP-Client-IP"


class RemoteLegacySseGuard:
    """Bind the SDK's advertised SSE session to the API-key stream owner."""

    def __init__(self, app: ASGIApp, *, stream_path: str, message_path: str) -> None:
        self.app = app
        self.stream_path = stream_path
        self.message_prefix = message_path.rstrip("/") + "/"
        self.owners: dict[UUID, str] = {}

    async def __call__(self, scope: Scope, receive: Receive, send: Send) -> None:
        if scope["type"] != "http":
            await self.app(scope, receive, send)
            return
        path = get_route_path(scope)
        user = scope.get("state", {}).get(AUTHENTICATED_USER_STATE)
        if scope["method"] == "POST" and path.startswith(self.message_prefix):
            values = parse_qs(scope.get("query_string", b"").decode("latin-1")).get(
                "session_id", []
            )
            try:
                session = UUID(values[0]) if len(values) == 1 else None
            except ValueError:
                session = None
            if session is None or not user or self.owners.get(session) != user:
                await Response("Could not find session", status_code=404)(scope, receive, send)
                return
        if scope["method"] != "GET" or path != self.stream_path:
            await self.app(scope, receive, send)
            return

        session = None
        streaming = False
        pending: list[Message] = []
        data = b""

        async def bind_before_send(message: Message) -> None:
            nonlocal session, data, streaming
            if message["type"] == "http.response.start":
                streaming = (
                    Headers(raw=message.get("headers", []))
                    .get("content-type", "")
                    .startswith("text/event-stream")
                )
            if message["type"] != "http.response.body" or not streaming or session is not None:
                await send(message)
                return
            pending.append(message)
            data += message.get("body", b"")
            if len(data) > 65536:
                raise RuntimeError("Legacy SSE endpoint announcement exceeds limit")
            normalized = data.replace(b"\r\n", b"\n")
            if b"\n\n" not in normalized:
                if not message.get("more_body", False):
                    raise RuntimeError("Legacy SSE endpoint announcement missing")
                return
            frame = normalized.split(b"\n\n", 1)[0].split(b"\n")
            event = next((line[7:] for line in frame if line.startswith(b"event: ")), b"")
            endpoint = next((line[6:] for line in frame if line.startswith(b"data: ")), b"")
            values = parse_qs(urlsplit(endpoint.decode("ascii")).query).get("session_id", [])
            try:
                candidate = UUID(values[0]) if event == b"endpoint" and len(values) == 1 else None
            except ValueError:
                candidate = None
            if candidate is None or not user or candidate in self.owners:
                raise RuntimeError("Invalid legacy SSE endpoint announcement")
            session = candidate
            self.owners[session] = user
            for buffered in pending:
                await send(buffered)
            pending.clear()

        try:
            await self.app(scope, receive, bind_before_send)
        finally:
            if session is not None:
                self.owners.pop(session, None)


def _source_ip(value: str) -> IPv4Address | IPv6Address:
    """Normalize equivalent addresses without accepting lists, ports, or zone identifiers."""
    if "%" in value:
        raise ValueError("Scoped source IP is not allowed")
    address = ip_address(value)
    if isinstance(address, IPv6Address) and address.ipv4_mapped is not None:
        return address.ipv4_mapped
    return address


class RemoteSessionTerminationGuard:
    """Bind stateful session requests to the opener for the transport's lifetime."""

    def __init__(self, endpoint: StreamableHTTPASGIApp) -> None:
        self.endpoint = endpoint
        self._owners: WeakKeyDictionary[StreamableHTTPServerTransport, str] = WeakKeyDictionary()

    @classmethod
    def install(cls, app) -> None:
        # Wrap the actual MCP route, including when mounted or configured at a custom
        # path. Keep a configured FastMCP bearer-auth wrapper outside this guard.
        for route in app.routes:
            if isinstance(route, Route) and route.path == app.state.path:
                wrapper = route.app if isinstance(route.app, RequireAuthMiddleware) else route
                if isinstance(wrapper.app, StreamableHTTPASGIApp):
                    wrapper.app = cls(wrapper.app)
                    return
        raise RuntimeError("Unsupported FastMCP streamable HTTP endpoint for hosted sessions")

    async def __call__(self, scope: Scope, receive: Receive, send: Send) -> None:
        manager = self.endpoint.session_manager
        headers = Headers(scope=scope)
        version = headers.get("mcp-protocol-version")
        if (
            manager is None
            or manager.stateless
            or (version is not None and version not in HANDSHAKE_PROTOCOL_VERSIONS)
        ):
            await self.endpoint(scope, receive, send)
            return

        user = scope.get("state", {}).get(AUTHENTICATED_USER_STATE)
        sessions = headers.getlist(MCP_SESSION_ID_HEADER)
        # MCP SDK 2.3 owns this registry and removes transports on termination,
        # idle expiry, failed opening and shutdown. Weak keys do not prolong them.
        transports = manager._server_instances
        if scope["method"] in ("GET", "POST", "DELETE") and sessions:
            transport = transports.get(sessions[0]) if len(sessions) == 1 else None
            if transport is None or not user or self._owners.get(transport) != user:
                await JSONResponse(
                    {
                        "jsonrpc": "2.0",
                        "id": None,
                        "error": {"code": -32600, "message": "Session not found"},
                    },
                    status_code=404,
                )(scope, receive, send)
                return
        if scope["method"] != "POST" or sessions or not user:
            await self.endpoint(scope, receive, send)
            return

        async def bind_opening_response(message: Message) -> None:
            if message["type"] == "http.response.start" and 200 <= message["status"] < 300:
                session_id = Headers(raw=message["headers"]).get(MCP_SESSION_ID_HEADER)
                if session_id is not None and (transport := transports.get(session_id)) is not None:
                    # Record the opener before exposing the new ID to the client.
                    self._owners.setdefault(transport, user)
            await send(message)

        await self.endpoint(scope, receive, bind_opening_response)


class RemoteControlAuthMiddleware:
    def __init__(self, app: ASGIApp, *, stream_path: str = "/mcp") -> None:
        self.stream_path = stream_path
        self.app = app
        self._trusted_proxy_networks = config.http_trusted_proxy_networks

    def _source_id(self, scope: Scope) -> str:
        peer = scope.get("client")
        if not peer:
            return "unknown"
        try:
            address = _source_ip(peer[0])
        except ValueError:
            # Non-IP peers cannot gain proxy trust (including ASGI test/Unix peers).
            return peer[0]
        if any(address in network for network in self._trusted_proxy_networks):
            values = Headers(scope=scope).getlist(VERIFIED_CLIENT_IP_HEADER)
            if len(values) != 1:
                raise ValueError("Trusted proxy must provide one verified client IP")
            return str(_source_ip(values[0]))
        return str(address)

    async def __call__(self, scope: Scope, receive: Receive, send: Send) -> None:
        if scope["type"] not in ("http", "websocket"):
            await self.app(scope, receive, send)
            return
        if (
            scope["type"] == "http"
            and scope["method"] == "GET"
            and scope["path"] in ("/health", "/api/auth/login-url")
        ):
            await self.app(scope, receive, send)
            return

        lease = None
        overloaded = False
        keys = Headers(scope=scope).getlist(API_KEY_HEADER)
        if len(keys) == 1 and keys[0] and ApiKeyService.is_initialized():
            try:
                result = await ApiKeyService.get_instance().validate(
                    keys[0], source_id=self._source_id(scope)
                )
            except (RuntimeError, OSError, ValueError):
                result = None
            if result is not None:
                overloaded = result.overloaded
                if result.valid:
                    lease = result.lease
        # Do not retain request credentials in callback closures or authenticated state.
        del keys
        if lease is None:
            await self._reject(scope, receive, send, overloaded)
            return

        started = False
        websocket_closed = False
        send_boundary = SocketSendBoundary()
        outer_boundary = scope.get("state", {}).get(SOCKET_SEND_BOUNDARY_STATE)
        if not isinstance(outer_boundary, SocketSendBoundary):
            outer_boundary = send_boundary

        async def guarded_receive():
            await lease.check()
            message = await receive()
            await lease.check()
            return message

        async def guarded_send(message):
            nonlocal started, websocket_closed
            await lease.check()
            lease.check_now()
            writer = socket_write_guard.get()
            if (
                scope["type"] == "websocket"
                and writer is not None
                and writer.matches(send_boundary, message)
            ):
                if not await writer.authorize():
                    return
                # Final target admission may itself renew the requester/plugin.
                # Recheck this outer credential without another yielding step.
                lease.check_now()
                writer.dispatch()
            if message["type"] in ("http.response.start", "websocket.accept"):
                # A suspended writer may already have crossed the protocol boundary.
                started = True
            if message["type"] == "websocket.close":
                websocket_closed = True
            await send(message)
            await lease.check()

        authenticated_scope = {
            **scope,
            "state": {
                **scope.get("state", {}),
                AUTHENTICATED_USER_STATE: lease.user_id,
                AUTHENTICATED_LEASE_STATE: lease,
                **(
                    {SOCKET_SEND_BOUNDARY_STATE: outer_boundary}
                    if scope["type"] == "websocket"
                    else {}
                ),
            },
        }
        # Keep the actual ASGI owner charged through policy handling, including a
        # cancellation-resistant writer after the guarded app has stopped.
        async with AsyncExitStack() as lifetime:
            try:
                connection = scope["type"] == "websocket" or (
                    scope.get("method") == "GET" and get_route_path(scope) == self.stream_path
                )
                await lifetime.enter_async_context(lease.owner_lifetime(connection=connection))
                await lease.check()
                await self.app(authenticated_scope, guarded_receive, guarded_send)
                await lease.check()
            except CredentialLeaseError as error:
                overloaded = error.overloaded
            except asyncio.CancelledError:
                if not lease.retired:
                    raise
            else:
                return
            # An established HTTP stream must end, never become a second 401 response
            # or a successful subscription completion. Outer ASGI owns socket closure.
            if not started:
                if scope["type"] == "websocket" and websocket_closed:
                    return
                with anyio.CancelScope(shield=True):
                    await self._reject(scope, receive, send, overloaded)
            elif scope["type"] == "websocket" and not websocket_closed:
                with anyio.move_on_after(1, shield=True):
                    await send(
                        {
                            "type": "websocket.close",
                            "code": 1008,
                            "reason": "Remote authorization ended",
                        }
                    )

    @staticmethod
    async def reject_socket_capacity(scope, send):
        if "websocket.http.response" in scope.get("extensions", {}):
            # A websocket.close before accept normally becomes HTTP 403.
            await send(
                {
                    "type": "websocket.http.response.start",
                    "status": 429,
                    "headers": [(b"retry-after", b"1")],
                }
            )
            await send(
                {"type": "websocket.http.response.body", "body": b"Connection capacity reached"}
            )
        else:
            await send(
                {
                    "type": "websocket.close",
                    "code": 1013,
                    "reason": "Authentication temporarily busy",
                }
            )

    @staticmethod
    async def _reject(scope, receive, send, overloaded):
        if scope["type"] == "websocket":
            if overloaded:
                await RemoteControlAuthMiddleware.reject_socket_capacity(scope, send)
            else:
                await send(
                    {
                        "type": "websocket.close",
                        "code": 1008,
                        "reason": "API key authentication required",
                    }
                )
        else:
            await JSONResponse(
                {
                    "error": "Authentication temporarily busy"
                    if overloaded
                    else "API key authentication required"
                },
                status_code=429 if overloaded else 401,
                headers={"Retry-After": "1"} if overloaded else None,
            )(scope, receive, send)

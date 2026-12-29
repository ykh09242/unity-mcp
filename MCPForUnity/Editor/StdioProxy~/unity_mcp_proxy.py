"""Connect one stdio client to the running local Unity MCP HTTP server."""

import asyncio
import logging
import re
import sys
import threading

import anyio
import httpx2
from mcp.client.streamable_http import streamable_http_client
from mcp.server.stdio import stdio_server
from mcp.shared.inbound import (
    MCP_METHOD_HEADER,
    MCP_NAME_HEADER,
    MCP_PROTOCOL_VERSION_HEADER,
    NAME_BEARING_METHODS,
    encode_header_value,
)
from mcp.shared.message import ClientMessageMetadata
from mcp_types import PROTOCOL_VERSION_META_KEY, JSONRPCRequest, JSONRPCResponse
from mcp_types.version import HANDSHAKE_PROTOCOL_VERSIONS, MODERN_PROTOCOL_VERSIONS

from core.local_auth import LOCAL_AUTH_HEADER, read_local_auth_token

# Match transport.response_delivery.MAX_MCP_RESPONSE_BYTES without importing FastMCP
# and the server's application state into a lightweight transport process.
_MAX_SSE_EVENT_BYTES = 8 * 1024 * 1024


def _endpoint(url: str) -> tuple[str, str, int]:
    match = re.fullmatch(
        r"http://(127\.0\.0\.1|localhost|\[::1\])(?::([0-9]{1,5}))?/mcp/?", url, re.IGNORECASE
    )
    if not match or not 1 <= (port := int(match[2] or 80)) <= 65535:
        raise ValueError("Expected a local Unity MCP HTTP endpoint.")
    # Construct the wire URL ourselves. Never resolve a hostname with a launch token attached.
    host = "[::1]" if match[1] == "[::1]" else "127.0.0.1"
    return f"http://{host}:{port}/mcp", host, port


async def _stdin():
    # Desktop can keep stdin open after a transport failure. A normal worker blocked on
    # readline would hold the interpreter open even after its awaiting task was cancelled.
    loop = asyncio.get_running_loop()
    lines = asyncio.Queue(maxsize=1)

    def read():
        # A separate buffer prevents shutdown from waiting for sys.stdin's stream lock.
        with open(0, encoding="utf-8", errors="replace", closefd=False) as stream:
            while True:
                try:
                    line = stream.readline()
                except OSError:
                    line = ""
                asyncio.run_coroutine_threadsafe(lines.put(line), loop).result()
                if not line:
                    return

    threading.Thread(target=read, daemon=True).start()
    while line := await lines.get():
        yield line


class _LocalTransport(httpx2.AsyncHTTPTransport):
    async def handle_async_request(self, request):
        response = await super().handle_async_request(request)
        if response.is_redirect or response.status_code in (401, 403):
            # Never forward a Location or authentication diagnostic to the stdio client.
            await response.aclose()
            return httpx2.Response(502)
        return response


def _modern_headers(msg: JSONRPCRequest) -> dict[str, str]:
    """Sessionless clients stamp their own identity and version per request."""
    params = msg.params or {}
    meta = params.get("_meta")
    version = meta.get(PROTOCOL_VERSION_META_KEY) if isinstance(meta, dict) else None
    if version not in MODERN_PROTOCOL_VERSIONS:
        return {}
    headers = {MCP_PROTOCOL_VERSION_HEADER: version, MCP_METHOD_HEADER: msg.method}
    name_key = NAME_BEARING_METHODS.get(msg.method)
    if name_key and isinstance(name := params.get(name_key), str):
        headers[MCP_NAME_HEADER] = encode_header_value(name)
    return headers


async def _relay(url: str, token: str) -> None:
    # Bridge SDK transports directly. A second MCP session would negotiate its own capabilities,
    # allocate replacement request IDs and consume server-to-client requests.
    initialize_id = None
    version = None

    async def receive(responses, outgoing):
        nonlocal initialize_id, version
        async for frame in responses:
            if isinstance(frame, Exception):
                raise frame
            msg = frame.message
            if isinstance(msg, JSONRPCResponse) and msg.id == initialize_id:
                initialize_id = None
                negotiated = msg.result.get("protocolVersion")
                if negotiated in HANDSHAKE_PROTOCOL_VERSIONS:
                    version = negotiated
            await outgoing.send(frame)

    async with (
        stdio_server(stdin=_stdin()) as (incoming, outgoing),
        outgoing,
        httpx2.AsyncClient(
            headers={LOCAL_AUTH_HEADER: token},
            trust_env=False,
            follow_redirects=False,
            max_redirects=0,
            transport=_LocalTransport(trust_env=False, retries=0),
            timeout=httpx2.Timeout(30, connect=5, read=300),
        ) as client,
    ):
        # Bound session DELETE as well as cancellation of pending POST/GET streams on EOF.
        with anyio.CancelScope() as lifetime:
            async with (
                streamable_http_client(
                    url, http_client=client, max_sse_event_size=_MAX_SSE_EVENT_BYTES
                ) as (responses, requests),
                anyio.create_task_group() as tasks,
            ):
                tasks.start_soon(receive, responses, outgoing)
                async for frame in incoming:
                    if isinstance(frame, Exception):
                        # The stdio transport owns malformed JSON-RPC handling.
                        continue
                    msg = frame.message
                    headers = {}
                    if isinstance(msg, JSONRPCRequest) and msg.method == "initialize":
                        initialize_id = msg.id
                        version = None
                    elif version:
                        headers[MCP_PROTOCOL_VERSION_HEADER] = version
                    elif isinstance(msg, JSONRPCRequest):
                        headers = _modern_headers(msg)
                    frame.metadata = ClientMessageMetadata(headers=headers)
                    await requests.send(frame)
                lifetime.deadline = anyio.current_time() + 2
                tasks.cancel_scope.cancel()


def main() -> int:
    # The process owns stderr. SDK diagnostics can contain headers or raw response bodies.
    logging.disable(logging.CRITICAL)
    if len(sys.argv) != 3 or sys.argv[1] != "--url":
        print("Usage: unity_mcp_proxy.py --url http://127.0.0.1:8080/mcp", file=sys.stderr)
        return 2
    try:
        url, host, port = _endpoint(sys.argv[2])
    except ValueError:
        print("Expected a loopback HTTP URL ending in /mcp.", file=sys.stderr)
        return 2
    try:
        token = read_local_auth_token(host, port)
        if not token:
            print("Start the Unity MCP local HTTP server before connecting.", file=sys.stderr)
            return 1

        anyio.run(_relay, url, token)
    except Exception:
        print(
            "Unity MCP proxy disconnected. Check the local HTTP server and reconnect.",
            file=sys.stderr,
        )
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())

"""Bound final MCP output and retain result capacity through response handoff."""

from __future__ import annotations

import asyncio
import json
import re
from hashlib import sha256
from typing import Any
from urllib.parse import parse_qs
from uuid import UUID

from fastmcp.server.middleware import MiddlewareContext, CallNext
from fastmcp.tools.base import ToolResult
from fastmcp.resources.base import ResourceResult
from fastmcp.exceptions import FastMCPError
from mcp_types import CallToolResult, TextContent
from mcp.shared.exceptions import MCPError
from pydantic import BaseModel, ConfigDict

from core.batch_limits import ABSOLUTE_MAX_COMMANDS_PER_BATCH
from models.tool_outcome import is_execution_failure, is_outcome_unknown
from models.response_limits import (
    MAX_RESPONSE_BYTES,
    ExecutionState,
    ResponseOwner,
    observation_only,
    response_owner,
    response_size,
    response_limit_error,
)
from services.tools.response_work import needs_response_worker, response_work
from transport.protocol import internal_resource_read_scope
from transport.remote_auth_middleware import AUTHENTICATED_USER_STATE
from transport.stdio_response_delivery import stdio_delivery
from transport.test_job_tasks import CreateWaitTaskResult
from transport.response_catalog_limits import ResponseCatalogLimits
from transport.response_delivery import (
    MCP_RESULT_BYTES,
    ResponseOutcome,
    capture_response_delivery,
    collapse_json_mirror,
    delivery_meta,
    response_delivery,
    response_summary,
    retained_response,
)

# Only owners of admitted plugin results enter this map; PluginHub's global
# retained-byte and pending-command budgets also bound this bookkeeping.
_http_response_owners: dict[tuple[str, str, type, str], list[ResponseOwner]] = {}
_response_envelope = re.compile(
    rb'^\s*\{\s*"jsonrpc"\s*:\s*"2\.0"\s*,\s*"id"\s*:\s*'
    rb'("(?:[^"\\]|\\.)*"|-?[0-9]+)\s*,\s*"(?:result|error)"\s*:'
)
_endpoint_session = re.compile(rb"[?&]session_id=([^&\s]+)")
_LEGACY_POST = "unity_mcp_legacy_sse_post"
_OWNER_STATE = "unity_mcp_response_owners"


def _frame_id(body: bytes) -> str | int | None:
    """Inspect the bounded JSON-RPC envelope prefix, never the result graph."""
    prefix = body[:65_536]
    # Installed SDK envelopes put jsonrpc/id/result in this order. If an SDK
    # changes that order or chunks the prefix, retain until request/stream exit.
    if prefix.startswith((b"id:", b"event:", b"data:")):
        lines = prefix.splitlines()
        prefix = next((line[5:].lstrip() for line in lines if line.startswith(b"data:")), b"")
    match = _response_envelope.match(prefix)
    if match is None:
        return None
    try:
        return json.loads(match.group(1))
    except (ValueError, UnicodeError):
        return None


def _legacy_session(value: str) -> str:
    try:
        return UUID(value).hex
    except ValueError:
        return value


def _scope_session(scope) -> str | None:
    headers = dict(scope.get("headers", []))
    header = headers.get(b"mcp-session-id")
    legacy = scope.get("state", {}).get(_LEGACY_POST)
    if header is not None and not legacy:
        return header.decode("latin-1")
    query = parse_qs(scope.get("query_string", b"").decode("latin-1"))
    sessions = query.get("session_id", [])
    if legacy and sessions:
        # Starlette exposes the last supplied value to the SSE transport.
        return _legacy_session(sessions[-1])
    value = next(iter(sessions), None)
    return value


def _owner_key(scope, session: str, request_id: str | int) -> tuple[str, str, type, str]:
    principal = scope.get("state", {}).get(AUTHENTICATED_USER_STATE) or "local"
    return (
        sha256(principal.encode("utf-8")).hexdigest(),
        session,
        type(request_id),
        sha256(str(request_id).encode("utf-8")).hexdigest(),
    )


def _release_http_owner(key: tuple[str, str, type, str], *, closing: bool = False) -> None:
    owners = _http_response_owners.get(key, [])
    # Concurrent duplicate IDs cannot identify which queued response was sent.
    # Keep all charges until their individual HTTP requests or SSE stream exit.
    if len(owners) > 1 and not closing:
        return
    _http_response_owners.pop(key, None)
    for owner in owners:
        owner.release()


class _RequestOwners(list[tuple[str | int, ResponseOwner]]):
    """The SDK producer can settle after its ASGI POST has unwound."""

    closed = False


class _WireCallToolResult(CallToolResult):
    """Freeze admitted JSON extras using only the trusted SDK result schema."""

    model_config = ConfigDict(extra="allow")


def _bounded_raw_copy(raw: CallToolResult) -> _WireCallToolResult | None:
    if response_size(raw, max_bytes=MAX_RESPONSE_BYTES - 32_768) is None:
        return None
    projection = BaseModel.model_dump(raw, by_alias=True, mode="json", exclude_none=True)
    return _WireCallToolResult.model_validate(projection)


def _limit_tool_result(execution: ExecutionState | None, *sources: BaseModel | None) -> ToolResult:
    if execution == "completed":
        # The rejected model may have extension hooks. Inspect only stored
        # fields, including any public overlay on a raw SDK result.
        for source in sources:
            if source is None:
                continue
            fields = BaseModel.__dict__["__dict__"].__get__(source)
            if is_outcome_unknown(fields.get("structured_content"), fields.get("meta")):
                execution = "unknown"
                break
    error = response_limit_error(execution=execution)
    return ToolResult(
        content=error["error"] if execution else error, structured_content=error, is_error=True
    )


async def prepare_raw_tool_result(raw: CallToolResult) -> ToolResult:
    """Admit native returns before FastMCP converts their structured content."""

    def prepare():
        wire = _bounded_raw_copy(raw)
        if wire is None:
            return _limit_tool_result("completed", raw)
        return ToolResult.from_mcp_result(wire)

    return await response_work(prepare, large=needs_response_worker(raw))


def _compact_execution(request) -> bool:
    name = getattr(request, "name", None)
    arguments = getattr(request, "arguments", None) or {}
    if not isinstance(arguments, dict):
        return False
    if name == "execute_code":
        return arguments.get("response_mode") != "inline"
    if name == "get_execution_receipt":
        return arguments.get("action") == "get" and arguments.get("include_result") is True
    if name != "batch_execute" or arguments.get("validate_only") is True:
        return False
    commands = arguments.get("commands")
    if not isinstance(commands, list) or len(commands) > ABSOLUTE_MAX_COMMANDS_PER_BATCH:
        return False
    return any(
        isinstance(row, dict)
        and isinstance(tool := row.get("tool"), str)
        and len(tool) == len("execute_code")
        and tool.casefold() == "execute_code"
        for row in commands
    )


class ResponseLimitMiddleware(ResponseCatalogLimits):
    """Measure both text and structured content before the final MCP serializer."""

    async def on_message(self, context: MiddlewareContext, call_next: CallNext) -> Any:
        enclosing_owner = response_owner.get()
        if (
            enclosing_owner is not None
            and context.method == "resources/read"
            and internal_resource_read_scope(context.fastmcp_context, str(context.message.uri))
            is not None
        ):
            # A nested read runs the resource middleware under the outer wire ID.
            if enclosing_owner.released:
                raise RuntimeError("Enclosing MCP response ownership expired")
            return await call_next(context)
        owner = ResponseOwner()
        token = response_owner.set(owner)
        task = asyncio.current_task()
        key = None
        ctx = context.fastmcp_context
        rc = ctx.request_context if ctx is not None else None
        request = rc.request if rc is not None else None
        delivery = stdio_delivery.get() if request is None else None
        delivery_entry = None
        if delivery is not None and rc is not None and rc.request_id is not None:
            # FastMCP 4's documented SDK escape hatch preserves int/string IDs.
            try:
                sdk_context = getattr(rc, "_srctx", None)
                if sdk_context is None or not hasattr(sdk_context, "request_id"):
                    raise RuntimeError("Installed FastMCP stdio response context is unsupported")
                delivery_entry = delivery.register(sdk_context.request_id, owner)
            except BaseException:
                owner.release()
                response_owner.reset(token)
                raise
        if request is not None and rc.request_id is not None:
            session = _scope_session(request.scope) or ctx.session_id
            # FastMCP's compatibility wrapper stringifies IDs; the SDK context
            # retains the original JSON-RPC int/string identity.
            request_id = rc._srctx.request_id
            if len(session) > 256 or len(str(request_id)) > 4096:
                owner.release()
                response_owner.reset(token)
                raise ValueError("MCP response identity exceeds supported limits")
            key = _owner_key(request.scope, session, request_id)
            if key in _http_response_owners:
                owner.release()
                response_owner.reset(token)
                raise ValueError("MCP response identity is already active")

        def task_done(completed) -> None:
            # A successful HTTP producer can finish while SDK queues or the
            # socket writer still retain its result. Delivery owns release.
            failed = completed.cancelled() or completed.exception() is not None
            if delivery_entry is not None:
                delivery.producer_done(delivery_entry, failed)
            elif key is None or failed:
                owner.release()

        if task is not None:
            task.add_done_callback(task_done)
        try:
            result = await call_next(context)
            if delivery is not None and delivery_entry is None and owner.entries:
                raise RuntimeError("Installed FastMCP stdio response context is unsupported")
            if delivery_entry is not None and not owner.entries:
                owner.release()
            if key is not None and owner.entries:
                request_owners = request.scope.get("state", {}).get(_OWNER_STATE)
                if isinstance(request_owners, _RequestOwners) and request_owners.closed:
                    # No writer remains. Retain the charge only until the producer settles.
                    key = None
                    if task is None:
                        owner.release()
                    return result
                _http_response_owners.setdefault(key, []).append(owner)

                def forget_owner() -> None:
                    owners = _http_response_owners.get(key, [])
                    owners[:] = [existing for existing in owners if existing is not owner]
                    if not owners:
                        _http_response_owners.pop(key, None)

                owner.on_release.append(forget_owner)
                if request_owners is not None:
                    request_owners.append((request_id, owner))
            return result
        except BaseException as error:
            # SDK dispatch can translate an exception into a protocol error and
            # finish its task successfully. Failed producers own no deliverable
            # plugin result, so release here rather than waiting for task status.
            held_result = bool(owner.entries)
            owner.release()
            if held_result and isinstance(error, Exception):
                # Bounded protocol errors can carry a recoverable resource or
                # prompt-error handle after its original native owner is freed.
                if (
                    isinstance(error, MCPError)
                    and response_size(error.error, max_bytes=MCP_RESULT_BYTES) is not None
                ):
                    raise
                # Do not turn a rejected/failed plugin consumer's arbitrary
                # exception string into another unbounded protocol payload.
                raise ValueError("Unity response could not be completed") from None
            raise
        finally:
            response_owner.reset(token)
            if task is None:
                owner.release()

    async def on_call_tool(self, context: MiddlewareContext, call_next: CallNext) -> ToolResult:
        request = getattr(context, "message", None)
        compact = _compact_execution(request)
        execution: ExecutionState | None = "completed"
        try:
            result = await call_next(context)
        except FastMCPError as error:
            # The SDK normally serializes expected visible errors after this
            # middleware. Keep that path unchanged when its text fits; admit an
            # oversized error through the same recoverable result delivery.
            message = str(error)
            limit = min(MCP_RESULT_BYTES, 56 * 1024) if compact else MCP_RESULT_BYTES
            if response_size(message, max_bytes=limit - 2048) is not None:
                raise
            execution = "unknown"
            result = ToolResult(content=[TextContent(type="text", text=message)], is_error=True)
        if isinstance(name := getattr(request, "name", None), str):
            arguments = getattr(request, "arguments", None) or {}
            if isinstance(arguments, dict) and observation_only(name, arguments, native=False):
                execution = None
        large = needs_response_worker(result)
        delivery = (
            await capture_response_delivery(context.fastmcp_context)
            if (large or compact) and context is not None
            else None
        )

        def admit():
            # Executor workers deliberately do not inherit a live request context.
            token = response_delivery.set(delivery)
            try:
                return self.admit_tool_result(result, compact=compact, execution=execution)
            finally:
                response_delivery.reset(token)

        return await response_work(admit, large=large)

    def admit_tool_result(
        self,
        result,
        *,
        final_delivery=True,
        compact=False,
        execution: ExecutionState | None = "completed",
    ):
        """Share the existing ordinary projection/admission with detached waits."""
        if not final_delivery:
            # Only the detached, read-only wait serializer uses this path.
            execution = None
        if type(result) is CreateWaitTaskResult:
            if (
                response_size(result, max_bytes=min(MCP_RESULT_BYTES, MAX_RESPONSE_BYTES - 32_768))
                is None
            ):
                return _limit_tool_result(None)
            return result
        raw = getattr(result, "_raw_mcp_result", None)
        if raw is not None:
            base = raw if type(raw) is _WireCallToolResult else _bounded_raw_copy(raw)
            if base is None:
                return _limit_tool_result(execution, result, raw)
            # FastMCP 4.2.1 overlays public middleware edits on protocol-only fields.
            # Make that same projection on a trusted model before measuring it.
            wire = base.model_copy(
                update={
                    "content": result.content,
                    "structured_content": result.structured_content,
                    "meta": result.meta,
                    "is_error": result.is_error,
                }
            )
        else:
            wire = {
                "content": result.content,
                "structuredContent": result.structured_content,
                "_meta": result.meta,
                "isError": result.is_error,
            }
        # Ordinary small responses need one admission traversal. A result that
        # exceeds the client's budget still gets the independent workload check.
        # Interactive transcripts can store both MCP representations in one
        # 64 KiB record. Leave room for the client's surrounding envelope.
        delivery_limit = min(MCP_RESULT_BYTES, MAX_RESPONSE_BYTES - 32_768)
        if compact:
            delivery_limit = min(delivery_limit, 56 * 1024)
        fits_delivery = final_delivery and response_size(wire, max_bytes=delivery_limit) is not None
        if not fits_delivery and response_size(wire, max_bytes=MAX_RESPONSE_BYTES - 32_768) is None:
            reduced = (
                collapse_json_mirror(result, MAX_RESPONSE_BYTES - 32_768)
                if final_delivery
                else None
            )
            if reduced is None:
                return _limit_tool_result(execution, result, raw)
            result = reduced
        if raw is not None:
            # Eligibility and stored/alias/extra bounds precede this allocation.
            # Extension serializers are never executed by either this dump or the
            # SDK. Normalization removes subclasses from nested SDK content too.
            projection = BaseModel.model_dump(wire, by_alias=True, mode="json", exclude_none=True)
            result = ToolResult.from_mcp_result(_WireCallToolResult.model_validate(projection))
        if not result.is_error and is_execution_failure(result.structured_content, result.meta):
            # Construct the trusted envelope without subclass copy/serialization hooks.
            # The raw projection above is newly owned; application graphs stay shared.
            admitted_raw = result._raw_mcp_result if raw is not None else None
            result = ToolResult.model_construct(
                content=result.content,
                structured_content=result.structured_content,
                meta=result.meta,
                is_error=True,
            )
            if admitted_raw is not None:
                admitted_raw.is_error = True
                result._raw_mcp_result = admitted_raw
        if final_delivery and not fits_delivery:
            wire = result._raw_mcp_result or {
                "content": result.content,
                "structuredContent": result.structured_content,
                "_meta": result.meta,
                "isError": result.is_error,
            }
            delivery = response_delivery.get()
            handle = retained_response(wire, delivery, compact=compact)
            summary = response_summary(
                handle, ResponseOutcome(result.is_error, result.structured_content, result.meta)
            )
            if compact and handle["state"] == "retained":
                summary["next_call"] = {
                    "tool": "read_response",
                    "arguments": {"response_id": handle["response_id"], "format": "text"},
                }
                if delivery and delivery.authority.scope.project:
                    summary["next_call"]["arguments"]["unity_instance"] = (
                        delivery.authority.scope.project
                    )
                structured = result.structured_content
                data = structured.get("data") if type(structured) is dict else None
                value = data.get("result") if type(data) is dict else None
                if type(value) is str:
                    summary["preview"] = value[:512]
            return ToolResult(
                content=summary,
                structured_content=summary,
                meta=delivery_meta(result.meta),
                is_error=result.is_error,
            )
        return result

    async def on_read_resource(
        self, context: MiddlewareContext, call_next: CallNext
    ) -> ResourceResult:
        try:
            result = await call_next(context)
        except FastMCPError as error:
            bounded = await self._visible_error(error, context)
            if bounded is not None:
                raise bounded from None
            raise
        wire = result.to_mcp_result(str(context.message.uri))

        def inline():
            hard_limit = MAX_RESPONSE_BYTES - 32_768
            if response_size(wire, max_bytes=min(hard_limit, MCP_RESULT_BYTES)) is not None:
                return True
            if hard_limit <= MCP_RESULT_BYTES or response_size(wire, max_bytes=hard_limit) is None:
                return None
            return False

        fits = await response_work(inline, large=needs_response_worker(wire))
        if fits is None:
            return ResourceResult(json.dumps(response_limit_error()))
        if not fits:
            delivery = await capture_response_delivery(context.fastmcp_context)
            handle = await response_work(lambda: retained_response(wire, delivery), large=True)
            return ResourceResult(json.dumps({"delivery": handle}))
        return result


class ResponseRetentionMiddleware:
    """Keep HTTP command/result reservations through slow send and cancellation."""

    def __init__(self, app, *, legacy_sse_message_path: str | None = None):
        self.app = app
        # FastMCP mounts the configured legacy message endpoint as a subtree.
        # Modern HTTP may use the same path or query parameters without sharing
        # its response lifetime with a separate SSE connection.
        self.legacy_sse_message_prefix = (
            legacy_sse_message_path.rstrip("/") + "/"
            if legacy_sse_message_path is not None
            else None
        )

    async def __call__(self, scope, receive, send) -> None:
        if scope["type"] != "http":
            await self.app(scope, receive, send)
            return
        owner = ResponseOwner()
        token = response_owner.set(owner)
        legacy_post = (
            scope.get("method") == "POST"
            and self.legacy_sse_message_prefix is not None
            and scope.get("path", "")
            .removeprefix(scope.get("root_path", ""))
            .startswith(self.legacy_sse_message_prefix)
            and "session_id" in parse_qs(scope.get("query_string", b"").decode("latin-1"))
        )
        sse = False
        legacy_sse = False
        request_owners = _RequestOwners()
        owned_scope = {
            **scope,
            "state": {
                **scope.get("state", {}),
                _OWNER_STATE: request_owners,
                _LEGACY_POST: legacy_post,
            },
        }
        session = _scope_session(owned_scope)

        async def send_owned(message):
            nonlocal session, sse, legacy_sse
            if message["type"] == "http.response.start":
                headers = dict(message.get("headers", []))
                # Legacy SSE's endpoint can emit an empty final Response after
                # EventSourceResponse ends; preserve the stream's cleanup mode.
                sse = sse or headers.get(b"content-type", b"").startswith(b"text/event-stream")
                header = headers.get(b"mcp-session-id")
                if header is not None:
                    session = header.decode("latin-1")
            body = message.get("body", b"")
            # Only legacy SSE advertises a separate POST endpoint. A standalone
            # Streamable HTTP GET has no ownership of concurrent POST replies.
            if (
                scope.get("method") == "GET"
                and self.legacy_sse_message_prefix is not None
                and sse
                and body.startswith((b"event: endpoint\r\n", b"event: endpoint\n"))
            ):
                match = _endpoint_session.search(body[:65_536])
                if match is not None:
                    legacy_sse = True
                    session = _legacy_session(match.group(1).decode("latin-1"))
            request_id = _frame_id(body) if body else None
            await send(message)
            # Release only after the actual socket/ASGI consumer accepts the
            # complete response frame. POST202 is never mistaken for delivery.
            complete = (
                body.endswith((b"\r\n\r\n", b"\n\n"))
                if sse
                else not message.get("more_body", False)
            )
            if request_id is not None and complete:
                if legacy_sse and session is not None:
                    _release_http_owner(_owner_key(scope, session, request_id))
                elif scope.get("method") == "POST":
                    # A rejected duplicate can send an error with the same ID
                    # while the original POST is still blocked in send().
                    for owned_id, request_owner in request_owners:
                        if owned_id == request_id:
                            request_owner.release()

        try:
            await self.app(owned_scope, receive, send_owned)
        finally:
            response_owner.reset(token)
            owner.release()
            if not legacy_post:
                request_owners.closed = True
                for _, request_owner in request_owners:
                    request_owner.release()
            if session is not None:
                if scope.get("method") == "GET" and legacy_sse:
                    for key in tuple(_http_response_owners):
                        if key[1] == session and key[0] == _owner_key(scope, session, 0)[0]:
                            _release_http_owner(key, closing=True)

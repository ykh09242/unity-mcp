"""Adapt authenticated MCP delivery to bounded, recoverable result encodings."""

from __future__ import annotations

from dataclasses import dataclass
from contextvars import ContextVar
import sys

from fastmcp.tools.base import ToolResult
from mcp_types import TextContent

from fastmcp import Context
from pydantic import BaseModel, JsonValue
from pydantic_core import to_json

from core.config import config
from models.response_limits import MAX_RESPONSE_RETAINED_BYTES, ResponseCopyPlan, response_size
from services.credential_lease import require_credential_lease
from services.operation_permissions import Permission
from services.response_delivery import (
    ResponseAuthority,
    ResponseScope,
    ResponseStore,
    response_store,
)
from transport.local_project_context import full_hash
from transport.protocol import is_sessionless

MAX_MCP_RESPONSE_BYTES = 8 * 1024 * 1024
# Covers the typed request ID, JSON-RPC envelope and pinned SDK protocol metadata.
MCP_RESULT_BYTES = MAX_MCP_RESPONSE_BYTES - 32_768
_EXECUTION_META = "io.github.ykh09242.unity-mcp/execution"


@dataclass(frozen=True, slots=True)
class ResponseDelivery:
    store: ResponseStore
    authority: ResponseAuthority


@dataclass(frozen=True, slots=True)
class ResponseOutcome:
    is_error: bool
    structured: dict[str, JsonValue] | None
    meta: dict[str, JsonValue] | None


response_delivery: ContextVar[ResponseDelivery | None] = ContextVar(
    "unity_response_delivery", default=None
)
response_lookup_selector: ContextVar[str | None] = ContextVar(
    "unity_response_lookup_selector", default=None
)


async def capture_response_delivery(
    ctx: Context | None, *, lookup_selector: str | None = None
) -> ResponseDelivery | None:
    """Capture resolved state for writes or a project constraint for an artifact lookup."""
    if ctx is None:
        return None
    instance = (
        lookup_selector if lookup_selector is not None else await ctx.get_state("unity_instance")
    )
    project = full_hash(instance) if isinstance(instance, str) else ""
    if isinstance(instance, str) and project is None:
        return None
    session = "" if is_sessionless(ctx) else ctx.session_id
    if len(session) > 256:
        return None
    if config.http_remote_hosted:
        # An unbound result has no safe retention domain. Scope capture must not
        # add an unrelated credential lookup to an otherwise completed response.
        if not project:
            return None
        lease = await require_credential_lease()
        identity = await ctx.get_state("mcpforunity.tool_permission_identity")
        # A native identity, when present, must agree with the current principal.
        # Server-only reads may have no live socket after the operation finishes.
        if identity is not None and getattr(identity, "user_id", None) != lease.user_id:
            return None
        principal = "remote:" + lease.user_id
        permissions = frozenset(permission.value for permission in lease.permissions.permissions)
    else:
        principal = "local"
        permissions = frozenset(permission.value for permission in Permission)
    return ResponseDelivery(
        response_store(ctx.fastmcp),
        ResponseAuthority(ResponseScope(principal, project or "", session), permissions, instance),
    )


def collapse_json_mirror(result: ToolResult, limit: int) -> ToolResult | None:
    """Recover a plain SDK JSON mirror only when the full envelope has overflowed."""
    if (
        type(result) is not ToolResult
        or result._raw_mcp_result is not None
        or type(result.content) is not list
        or len(result.content) != 1
        or type(result.structured_content) is not dict
    ):
        return None
    block = result.content[0]
    if (
        type(block) is not TextContent
        or block.type != "text"
        or block.annotations is not None
        or block.meta is not None
        or block.model_extra
        or type(block.text) is not str
        or len(block.text) > limit
    ):
        return None
    # Reject extension serializers, shared mutable nodes and oversize
    # application graphs before allocating an encoded comparison buffer.
    plan = ResponseCopyPlan()
    data = result.structured_content
    if response_size(data, max_bytes=limit, copy_plan=plan) is None or not plan.shareable:
        return None
    content = [TextContent(type="text", text="The complete JSON result is in structuredContent.")]
    projection = {
        "content": content,
        "structuredContent": data,
        "_meta": result.meta,
        "isError": result.is_error,
    }
    # response_size already charges the encoded buffer. Add the existing
    # text and space for one comparison chunk, including wide Unicode.
    remaining = MAX_RESPONSE_RETAINED_BYTES - sys.getsizeof(block.text) - 512 * 1024
    if response_size(projection, max_bytes=limit, max_retained=remaining) is None:
        return None
    # Compare the SDK's exact encoding in bounded chunks. Never parse or
    # discard independently authored text, annotations or other blocks.
    try:
        encoded = memoryview(to_json(data))
        offset = 0
        for i in range(0, len(block.text), 65536):
            part = block.text[i : i + 65536].encode("utf-8")
            if encoded[offset : offset + len(part)] != part:
                return None
            offset += len(part)
    except (ValueError, TypeError, OverflowError):
        return None
    if offset != len(encoded):
        return None
    return ToolResult.model_construct(
        content=content, structured_content=data, meta=result.meta, is_error=result.is_error
    )


def retained_response(
    wire: BaseModel | dict[str, JsonValue],
    delivery: ResponseDelivery | None,
    *,
    compact: bool = False,
) -> dict[str, JsonValue]:
    """Retain a trusted graph admitted by the existing internal workload bound."""
    if delivery is not None:
        # Admission excludes extension serializers before this trusted projection.
        projection = (
            BaseModel.model_dump(wire, mode="json", by_alias=True, exclude_none=True)
            if isinstance(wire, BaseModel)
            else wire
        )
        payload = to_json(projection, by_alias=True, exclude_none=True)
        handle = delivery.store.put(payload, delivery.authority, compact=compact)
        if handle is not None:
            return handle
    return {
        "state": "unavailable",
        "reason": "response_retention_unavailable",
        "retry_safe": False,
    }


def response_summary(
    handle: dict[str, JsonValue], outcome: ResponseOutcome
) -> dict[str, JsonValue]:
    """Describe delivery separately from the original operation's observed outcome."""
    summary: dict[str, JsonValue] = {
        "delivery": handle,
        "original_is_error": outcome.is_error,
        "message": "The operation returned an oversized response. Use read_response when a "
        "handle is available. Do not repeat the operation to retrieve its response.",
    }
    structured = outcome.structured
    if type(structured) is dict:
        sdk = outcome.meta.get("fastmcp") if type(outcome.meta) is dict else None
        if (
            type(sdk) is dict
            and sdk.get("wrap_result") is True
            and len(structured) == 1
            and type(structured.get("result")) is dict
        ):
            structured = structured["result"]
        # Only preserve bounded top-level outcome evidence; business data stays in the handle.
        for key in ("success", "status", "code", "error", "receipt_id", "result_available"):
            value = structured.get(key)
            if type(value) in (str, bool, int) and response_size(value, max_bytes=2048) is not None:
                summary[key] = value
        evidence = structured.get("data")
        if type(evidence) is dict:
            if response_size(evidence, max_bytes=8192) is not None:
                summary["data"] = evidence
            else:
                bounded: dict[str, JsonValue] = {}
                for key in (
                    "reason",
                    "command_id",
                    "session_id",
                    "generation",
                    "job_id",
                    "receipt_id",
                    "outcome",
                    "status",
                    "state",
                    "dispatched",
                    "observed",
                    "retry_safe",
                    "phase",
                ):
                    value = evidence.get(key)
                    if (
                        type(value) in (str, bool, int)
                        and response_size(value, max_bytes=2048) is not None
                    ):
                        bounded[key] = value
                if bounded:
                    summary["data"] = bounded
    return summary


def delivery_meta(meta: dict[str, JsonValue] | None) -> dict[str, JsonValue] | None:
    """Keep bounded execution evidence even when unrelated metadata is oversized."""
    if meta is None:
        return None
    if response_size(meta, max_bytes=16_384) is not None:
        # The delivery summary has its own direct object shape. Its original
        # wrapped response and metadata remain unchanged in the retained bytes.
        return {key: value for key, value in meta.items() if key != "fastmcp"}
    execution = meta.get(_EXECUTION_META)
    if execution is not None and response_size(execution, max_bytes=8192) is not None:
        return {_EXECUTION_META: execution}
    return None

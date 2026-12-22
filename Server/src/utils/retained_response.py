"""Explicit bounded assembly on the same connected MCP client that owns a handle."""

import asyncio
import base64
from contextlib import nullcontext
import hashlib
import json
import math
import re

import anyio

from models.response_limits import MAX_RESPONSE_BYTES
from services.response_delivery import COMPACT_PAGE_BYTES, PAGE_BYTES

_assembly_slots = anyio.lowlevel.RunVar("retained_response_assembly_slots", default=None)
_decode_slots = anyio.lowlevel.RunVar("retained_response_decode_slots", default=None)


def _decode_payload(payload, fields):
    value = json.loads(payload.decode("utf-8"))
    if fields is None:
        return value
    if not isinstance(value, dict) or any(field not in value for field in fields):
        raise ValueError("response_field_unavailable")
    return {field: value[field] for field in fields}


async def _decode_large(payload, fields):
    try:
        asyncio.get_running_loop()
    except RuntimeError:
        # Non-asyncio backends support AnyIO's default shielded wait.
        limiter = _decode_slots.get()
        if limiter is None:
            limiter = anyio.CapacityLimiter(2)
            _decode_slots.set(limiter)
        return await anyio.to_thread.run_sync(_decode_payload, payload, fields, limiter=limiter)

    # Raw Task.cancel() bypasses AnyIO shielding. Join actual workers before
    # releasing their slots even across repeated cancellation.
    from services.tools.response_work import response_work

    return await response_work(lambda: _decode_payload(payload, fields), large=True)


async def assemble_response(
    call_tool,
    handle,
    *,
    unity_instance=None,
    max_bytes=1024 * 1024,
    max_pages=None,
    timeout_seconds=15,
    fields=None,
):
    """Read and verify retained bytes, then optionally select top-level JSON fields.

    Pass an existing connected client's call_tool method and the original delivery
    handle. Supply the original per-call unity_instance for project-bound reads.
    Limits are checked before retrieval and before decoding each page.
    Only read_response is called. The original result remains retained on failure.
    """
    if (
        type(max_bytes) is not int
        or not 1 <= max_bytes <= MAX_RESPONSE_BYTES
        or (
            max_pages is not None
            and (
                type(max_pages) is not int
                or not 1 <= max_pages <= MAX_RESPONSE_BYTES // COMPACT_PAGE_BYTES
            )
        )
        or type(timeout_seconds) not in (int, float)
        or not math.isfinite(timeout_seconds)
        or not 0 < timeout_seconds <= 300
    ):
        raise ValueError("invalid_response_limits")
    if fields is not None and (
        not isinstance(fields, (list, tuple))
        or len(fields) > 64
        or any(not isinstance(field, str) or len(field) > 512 for field in fields)
    ):
        raise ValueError("invalid_response_fields")
    if not isinstance(handle, dict):
        raise ValueError("invalid_response_handle")
    page_bytes = handle.get("page_bytes", PAGE_BYTES)
    if type(page_bytes) is not int or page_bytes not in (COMPACT_PAGE_BYTES, PAGE_BYTES):
        raise ValueError("invalid_response_handle")
    if max_pages is None:
        max_pages = 1024 * 1024 // page_bytes
    response_id, digest, total = (
        handle.get("response_id"),
        handle.get("sha256"),
        handle.get("total_bytes"),
    )
    if (
        not isinstance(response_id, str)
        or re.fullmatch(r"[a-f0-9]{32}", response_id) is None
        or not isinstance(digest, str)
        or re.fullmatch(r"[a-f0-9]{64}", digest) is None
        or type(total) is not int
        or not 0 <= total <= max_bytes
        or max(1, (total + page_bytes - 1) // page_bytes) > max_pages
    ):
        raise ValueError("response_handle_exceeds_limits_or_is_invalid")
    # Acquire before the first page. Holding a response worker here would
    # deadlock clients whose read_response runs in this same event loop.
    limiter = nullcontext()
    if total >= 64 * 1024:
        limiter = _assembly_slots.get()
        if limiter is None:
            limiter = anyio.CapacityLimiter(2)
            _assembly_slots.set(limiter)
    with anyio.fail_after(timeout_seconds) as scope:
        async with limiter:
            payload = bytearray()
            verifier = hashlib.sha256()
            for _ in range(max_pages):
                if anyio.current_time() >= scope.deadline:
                    raise TimeoutError
                arguments = {"response_id": response_id, "offset": len(payload)}
                if unity_instance is not None:
                    arguments["unity_instance"] = unity_instance
                result = await call_tool("read_response", arguments)
                if not isinstance(result, dict):
                    result = getattr(result, "structured_content", None)
                if not isinstance(result, dict) or result.get("success") is not True:
                    raise ValueError("response_page_unavailable")
                page = result.get("data")
                if (
                    not isinstance(page, dict)
                    or page.get("response_id") != response_id
                    or page.get("sha256") != digest
                    or type(page.get("total_bytes")) is not int
                    or page["total_bytes"] != total
                    or type(page.get("offset")) is not int
                    or page["offset"] != len(payload)
                    or page.get("encoding") != "base64"
                    or page.get("json_encoding") != "utf-8"
                ):
                    raise ValueError("response_page_identity_mismatch")
                encoded = page.get("data_base64")
                expected = min(page_bytes, total - len(payload))
                if not isinstance(encoded, str) or len(encoded) > 4 * ((expected + 2) // 3):
                    raise ValueError("response_page_exceeds_limits")
                chunk = base64.b64decode(encoded, validate=True)
                end = len(payload) + len(chunk)
                next_offset = page.get("next_offset")
                if (
                    len(chunk) != expected
                    or (end < total and (type(next_offset) is not int or next_offset != end))
                    or (end == total and next_offset is not None)
                ):
                    raise ValueError("response_page_sequence_mismatch")
                verifier.update(chunk)
                payload.extend(chunk)
                if end == total:
                    break
                # In-process clients can have every page ready without yielding.
                await anyio.lowlevel.checkpoint()
            if len(payload) != total or verifier.hexdigest() != digest:
                raise ValueError("response_digest_mismatch")
            if anyio.current_time() >= scope.deadline:
                raise TimeoutError
            if total < 64 * 1024:
                value = _decode_payload(payload, fields)
            else:
                value = await _decode_large(payload, fields)
            # A shielded worker or an immediately-ready page can finish after
            # the deadline without giving the event loop a cancellation turn.
            if anyio.current_time() >= scope.deadline:
                raise TimeoutError
            return value

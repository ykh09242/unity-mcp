"""A bounded, change-monitored MCP tools/list scan shared by CLI readers."""

from collections.abc import Awaitable, Callable
from contextlib import nullcontext

import anyio
from mcp_types import Tool
from mcp_types.version import MODERN_PROTOCOL_VERSIONS

from cli.utils.doctor_connection import DiagnosticClient, DiagnosticLimit

_MAX_PAGES = 8
_MAX_COMPONENTS = 512
_MAX_SCAN_ATTEMPTS = 3
_TOOL_FIELDS = ("name", "title", "description", "inputSchema", "outputSchema", "annotations")


class IncompleteToolInventory(DiagnosticLimit):
    """A complete and coherent tool inventory could not be obtained."""


def public_tool_fields(raw: dict) -> dict:
    return {key: raw[key] for key in _TOOL_FIELDS if key in raw}


def _catalog_stamp(client: DiagnosticClient) -> tuple[int, int | None]:
    return client.tool_inventory_epoch, client.legacy_tool_inventory_stamp


async def _collect_tools(client, meta, deadline, stamp) -> tuple[dict[str, Tool], bool] | None:
    tools: dict[str, Tool] = {}
    cursors = set()
    cursor = None
    for _ in range(_MAX_PAGES):
        if anyio.current_time() >= deadline:
            raise TimeoutError()
        page = await client.list_tools_mcp(cursor=cursor, meta=meta)
        await anyio.lowlevel.checkpoint()
        if _catalog_stamp(client) != stamp:
            return None
        if len(tools) + len(page.tools) > _MAX_COMPONENTS:
            break
        for tool in page.tools:
            if tool.name in tools:
                # Overlap can hide omissions even when the repeated descriptor is identical.
                return None
            tools[tool.name] = tool
        cursor = page.next_cursor
        if cursor is None:
            return tools, bool(cursors)
        if not isinstance(cursor, str) or len(cursor) > 1024 or cursor in cursors:
            break
        cursors.add(cursor)
    raise IncompleteToolInventory()


async def collect_stable_tools(
    client: DiagnosticClient,
    meta: dict[str, str] | None,
    deadline: float,
    *,
    confirm_selection: Callable[[], Awaitable[None]] | None = None,
) -> tuple[dict[str, Tool], str]:
    """Retry invalidated scans with the same routing and bounded total budget."""
    modern = client.protocol_version in MODERN_PROTOCOL_VERSIONS
    watch_seen = False
    for _ in range(_MAX_SCAN_ATTEMPTS):
        if anyio.current_time() >= deadline:
            raise TimeoutError()
        watch = client.watch_modern_tool_inventory() if modern else nullcontext(False)
        async with watch as modern_watch:
            stamp = _catalog_stamp(client)
            watch_available = modern_watch or stamp[1] is not None
            if watch_seen and not watch_available:
                raise IncompleteToolInventory()
            watch_seen |= watch_available
            listing = await _collect_tools(client, meta, deadline, stamp)
            if confirm_selection is not None:
                await confirm_selection()
            await anyio.lowlevel.checkpoint()
        if listing is not None and _catalog_stamp(client) == stamp:
            tools, paginated = listing
            if not paginated:
                return tools, "single_page"
            return tools, "change_monitored" if watch_available else "unverified_multi_page"
    raise IncompleteToolInventory()

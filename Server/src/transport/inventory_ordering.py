"""Normalize authorized inventories before the SDK deduplicates and paginates them."""

import asyncio
from contextlib import contextmanager, suppress
from time import perf_counter

from fastmcp.server.middleware import Middleware, MiddlewareContext

from core import phase_diagnostics
from core.config import config
from transport.protocol import is_internal_catalog_list


@contextmanager
def _discovery_time(method: str, context: MiddlewareContext):
    """Time the public handler only. Never record request IDs, payloads or exception text."""
    if not config.phase_diagnostics or is_internal_catalog_list(context):
        yield
        return
    start = perf_counter()
    outcome = "failed"
    try:
        yield
        outcome = "returned"
    except asyncio.CancelledError:
        outcome = "cancelled"
        raise
    finally:
        with suppress(Exception):
            phase_diagnostics.offer(
                {
                    "event": "mcp_discovery_timing",
                    "method": method,
                    "outcome": outcome,
                    "elapsed_ms": (perf_counter() - start) * 1000,
                }
            )


class InventoryOrderingMiddleware(Middleware):
    """Keep discovery presentation independent of provider registration order."""

    async def on_initialize(self, context: MiddlewareContext, call_next):
        with _discovery_time("initialize", context):
            return await call_next(context)

    async def on_discover(self, context: MiddlewareContext, call_next):
        with _discovery_time("server/discover", context):
            return await call_next(context)

    async def on_list_tools(self, context: MiddlewareContext, call_next):
        with _discovery_time("tools/list", context):
            return sorted(await call_next(context), key=lambda tool: tool.name)

    async def on_list_resources(self, context: MiddlewareContext, call_next):
        return sorted(await call_next(context), key=lambda resource: str(resource.uri))

    async def on_list_resource_templates(self, context: MiddlewareContext, call_next):
        return sorted(await call_next(context), key=lambda template: str(template.uri_template))

    async def on_list_prompts(self, context: MiddlewareContext, call_next):
        return sorted(await call_next(context), key=lambda prompt: prompt.name)

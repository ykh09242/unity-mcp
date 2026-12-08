"""
Defines the execute_menu_item tool for executing and reading Unity Editor menu items.
"""

from typing import Annotated, Any, Literal

from fastmcp import Context
from mcp.types import ToolAnnotations
from pydantic import Field, StrictInt, StrictStr

from models import MCPResponse
from services.registry import mcp_for_unity_tool
from services.registry.capability_catalog import MENU_DECLARATIONS_TOOL, MENU_DECLARATIONS_URI
from services.tools import get_unity_instance_from_context
from transport.unity_transport import send_with_unity_instance
from transport.legacy.unity_connection import async_send_command_with_retry

ALL_ACTIONS = ["execute", "inspect", "exists", "evaluate_availability"]


@mcp_for_unity_tool(
    description=(
        f"Find an unknown menu path with {MENU_DECLARATIONS_TOOL} or read {MENU_DECLARATIONS_URI}. "
        "Use this tool once you know the exact path. inspect/exists checks its declaration "
        "without evaluating validation callbacks. "
        "Opt into evaluate_availability to call Menu.GetEnabled, which can "
        "run project validation callbacks and requires read, edit and run grants plus Editor consent. "
        "Default execution reports invocation only; arbitrary completion and modal handling "
        "are not guaranteed. Only Window/General/Console supports console_window_open observation. "
        "CONTEXT execution is unsupported. Quit (File/Quit, File/Exit) and project-switch "
        "items are blocked, including shortcut-suffixed forms. Inspection and observation "
        "require native support; unsupported peers refuse without falling back to execution."
    ),
    annotations=ToolAnnotations(
        title="Execute Menu Item",
        destructiveHint=True,
    ),
)
async def execute_menu_item(
    ctx: Context,
    menu_path: Annotated[
        StrictStr,
        "Exact declared path, maximum 1024 UTF-16 characters/4096 UTF-8 bytes, no NUL/newlines. "
        "For an unknown path, read mcpforunity://menu-items and copy a matching declaration verbatim.",
    ]
    | None = None,
    action: Annotated[
        Literal["execute", "inspect", "exists", "evaluate_availability"] | None,
        Field(
            description="Default execute; inspect/exists reads declarations only; evaluate_availability opts into validation callbacks."
        ),
    ] = None,
    wait_for: Annotated[
        Literal["none", "console_window_open"] | None,
        Field(
            description="Optional allowlisted window-presence observation, not general menu completion."
        ),
    ] = None,
    timeout_ms: Annotated[
        StrictInt | None,
        Field(
            ge=1,
            le=86400000,
            description="Observation ceiling, default 300000ms; permitted only with a supported wait_for.",
        ),
    ] = None,
) -> MCPResponse:
    # Validate direct callers as well as the registered SDK before resolving an instance.
    invalid = None
    if menu_path is not None:
        if not isinstance(menu_path, str):
            invalid = "menu_path must be a string."
        else:
            try:
                if (
                    len(menu_path.encode("utf-16-le")) // 2 > 1024
                    or len(menu_path.encode("utf-8")) > 4096
                    or any(character in menu_path for character in ("\0", "\r", "\n"))
                ):
                    invalid = "menu_path exceeds its bounds or contains NUL/newlines."
            except UnicodeEncodeError:
                invalid = "menu_path must contain valid Unicode."
    if action is not None and action not in (
        "execute",
        "inspect",
        "exists",
        "evaluate_availability",
    ):
        invalid = "action must be execute, inspect, exists or evaluate_availability."
    if wait_for is not None and wait_for not in ("none", "console_window_open"):
        invalid = "wait_for must be none or console_window_open."
    if wait_for == "console_window_open" and (
        action not in (None, "execute") or menu_path != "Window/General/Console"
    ):
        invalid = "console_window_open is supported only for Window/General/Console execution."
    if timeout_ms is not None and (
        type(timeout_ms) is not int
        or not 1 <= timeout_ms <= 86400000
        or wait_for != "console_window_open"
    ):
        invalid = "timeout_ms must be integer 1..86400000 with a supported wait_for."
    if invalid:
        return MCPResponse(success=False, error=invalid)
    unity_instance = await get_unity_instance_from_context(ctx)
    params_dict: dict[str, Any] = {
        "menuPath": menu_path,
        "action": action,
        "wait_for": wait_for,
        "timeout_ms": timeout_ms,
    }
    params_dict = {k: v for k, v in params_dict.items() if v is not None}
    if wait_for == "console_window_open":
        # Both HTTP and stdio read this explicit envelope budget. Native timeout_ms
        # still owns observation; neither transport may silently keep its old cap.
        params_dict["timeout_seconds"] = (timeout_ms if timeout_ms is not None else 300000) / 1000
    command = (
        "inspect_menu_item_declaration"
        if action in ("inspect", "exists")
        else "evaluate_menu_item"
        if action == "evaluate_availability"
        else "execute_menu_item_observed"
        if wait_for == "console_window_open"
        else "execute_menu_item"
    )
    result = await send_with_unity_instance(
        async_send_command_with_retry,
        unity_instance,
        command,
        params_dict,
        retry_on_reload=command == "inspect_menu_item_declaration",
    )
    return MCPResponse(**result) if isinstance(result, dict) else result

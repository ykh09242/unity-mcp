"""
Execute arbitrary C# code inside the Unity Editor.

Supports execute, history, replay, and clear actions with basic blocked-pattern
checks. Code is compiled in-memory via Roslyn or CodeDom — no script files created.

WARNING: This tool runs arbitrary code in the Unity Editor process.
Safety checks block known dangerous patterns but are NOT a security sandbox.
"""

import re
from typing import Annotated, Any, Literal

from fastmcp import Context
from mcp.types import ToolAnnotations
from pydantic import Field

from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
from transport.unity_transport import send_with_unity_instance
from transport.legacy.unity_connection import async_send_command_with_retry


_OMITTED = object()
_DEFAULT = Field(default_factory=lambda: _OMITTED)


@mcp_for_unity_tool(
    description=(
        "Execute arbitrary C# code inside the Unity Editor. "
        "The code runs as a method body with access to UnityEngine and UnityEditor namespaces; Object aliases UnityEngine.Object. "
        "Use 'return' to send data back. High-precision CLR decimals and decimals with magnitude >= 10^15 use invariant strings. "
        "Large results include a delivery handle. "
        "Read the stored response with read_response instead of replaying code. "
        "Compiled in-memory — no script files created. "
        "For an authorized test that must preserve the current Play state, proactively use this tool "
        "for runtime inspection, setup, state changes or game-specific method calls that dedicated tools cannot express, "
        "when it is exposed, enabled in Unity and execution consent is granted; the user need not name it again. "
        "Inspect the target/API first, guard Play state and target validity, keep safety_checks=true and execution bounded, "
        "and return concise before/after values. Preserve the session: no Play restart, scene reload, temporary script files or project refresh. "
        "Never bypass missing consent or a disabled tool. Verify outcomes; inspect uncertain mutations before retrying. "
        "Use bounded follow-up observations for asynchronous effects, not blocking waits. "
        "Code setup/direct method invocation does not verify the input/UI path; use interaction tools when that path is under test. "
        "For temporary resources or state, track ownership/lifetime and arrange exception-safe cleanup: "
        "restore borrowed state after use and release only owned resources once their consumers finish. "
        "Use lifecycle-appropriate APIs; preserve intended results and unrelated objects. "
        "Actions: execute (run code), get_history (list past executions), "
        "replay (re-run a history entry with its saved safety and compiler settings), clear_history. "
        "NOTE: safety_checks blocks known dangerous patterns but is not a full sandbox. "
        "Compiler options: 'auto' (Roslyn if available, else CodeDom), 'roslyn' (language support depends on the installed Microsoft.CodeAnalysis version), 'codedom' (language support depends on Unity's installed CSharpCodeProvider compiler)."
    ),
    group="scripting_ext",
    annotations=ToolAnnotations(
        title="Execute Code",
        destructiveHint=True,
    ),
)
async def execute_code(
    ctx: Context,
    action: Annotated[
        Literal["execute", "get_history", "replay", "clear_history"],
        "Action to perform.",
    ],
    code: Annotated[
        str,
        "C# code to execute (for 'execute' action). Must be a valid method body. "
        "Access UnityEngine and UnityEditor namespaces. Use 'return' to send data back.",
    ]
    | None = None,
    safety_checks: Annotated[
        bool,
        Field(
            strict=True,
            description="Enable basic blocked-pattern checks (File.Delete, Process.Start, infinite loops, etc). "
            "For 'execute' only; replay uses the saved setting. "
            "Not a full sandbox — advanced bypass is possible. Default: true.",
        ),
    ] = _DEFAULT,
    index: Annotated[
        int | None,
        Field(strict=True, description="History entry index to replay (for 'replay' action)."),
    ] = None,
    limit: Annotated[
        int,
        Field(
            strict=True,
            description="Number of history entries to return (for 'get_history' action, 1-50). Default: 10.",
        ),
    ] = _DEFAULT,
    compiler: Annotated[
        Literal["auto", "roslyn", "codedom"],
        "Compiler backend for 'execute' action. "
        "'auto' uses Roslyn if Microsoft.CodeAnalysis is installed, else falls back to CodeDom. "
        "'roslyn' forces Roslyn; supported language features depend on the installed Microsoft.CodeAnalysis version. "
        "'codedom' forces legacy CSharpCodeProvider; language support depends on the Unity installation. Default: auto.",
    ] = _DEFAULT,
    response_mode: Annotated[
        Literal["auto", "inline"],
        "Auto pages results above 56 KiB including MCP text and structured copies. "
        "Inline uses the standard server limit for clients accepting large responses.",
    ] = "auto",
    history_id: Annotated[
        str | None,
        Field(
            strict=True,
            pattern=r"^[a-f0-9]{32}$",
            description="Stable ID from get_history for replay. Prefer this to a positional index, which can shift after eviction. Supply exactly one selector.",
        ),
    ] = None,
) -> dict[str, Any]:
    if safety_checks is _DEFAULT or safety_checks is _OMITTED:
        safety_checks = None
    if limit is _DEFAULT or limit is _OMITTED:
        limit = None
    if compiler is _DEFAULT or compiler is _OMITTED:
        compiler = None
    fields = {
        "execute": {"code": code, "safety_checks": safety_checks, "compiler": compiler},
        "replay": {"history_id": history_id, "index": index},
        "get_history": {"limit": limit},
    }
    for owner, options in fields.items():
        for key, argument in options.items():
            if action != owner and argument is not None:
                return {"success": False, "message": f"{key} requires {owner}."}
    params_dict: dict[str, Any] = {"action": action}

    if action == "execute":
        if code is None:
            return {
                "success": False,
                "message": "Parameter 'code' is required for 'execute' action.",
            }
        params_dict["code"] = code
        params_dict["safety_checks"] = True if safety_checks is None else safety_checks
        params_dict["compiler"] = compiler or "auto"
    elif action == "replay":
        if (history_id is None) == (index is None):
            return {
                "success": False,
                "message": "Use exactly one of 'history_id' or 'index' for replay.",
            }
        if history_id is not None:
            if not isinstance(history_id, str) or re.fullmatch(r"[a-f0-9]{32}", history_id) is None:
                return {"success": False, "message": "Invalid history_id. Read get_history again."}
            params_dict["history_id"] = history_id
        else:
            params_dict["index"] = index
    elif action == "get_history":
        params_dict["limit"] = max(1, min(limit if limit is not None else 10, 50))

    params_dict = {k: v for k, v in params_dict.items() if v is not None}

    unity_instance = await get_unity_instance_from_context(ctx)
    response = await send_with_unity_instance(
        async_send_command_with_retry,
        unity_instance,
        "execute_code",
        params_dict,
    )

    if not isinstance(response, dict):
        return {"success": False, "message": str(response)}

    return {
        **response,
        "success": response.get("success", False),
        "message": response.get("message") or response.get("error") or "",
        "data": response.get("data"),
    }

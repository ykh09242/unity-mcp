"""Declared public readiness lifecycles, separate from native RPC timeouts.

The declarations follow existing send_mutation callers, including their preview
branches. They grant no permission or concurrency classification.
"""

from dataclasses import dataclass
import importlib
import math
from pathlib import Path

from core.config import config
from services.operation_permissions import JsonValue
from services.registry.capability_catalog import CAPABILITIES
from transport.blender_timeout import SERVER_RESPONSE_GRACE
from transport.command_timeout import MAX_COMMAND_TIMEOUT, configured_wait_timeout

READINESS_CALLBACKS = frozenset(
    {
        ("manage_audio", "manage_audio"),
        ("manage_localization", "manage_localization"),
        ("manage_script", "apply_text_edits"),
        ("manage_script", "create_script"),
        ("manage_script", "delete_script"),
        ("manage_script", "manage_script"),
        ("manage_ugui", "manage_ugui"),
        ("manage_ui", "manage_ui"),
        ("script_apply_edits", "script_apply_edits"),
    }
)


@dataclass(frozen=True, slots=True)
class PublicBudgetPolicy:
    readiness_seconds: float = 0.0
    hard_seconds: float | None = None


def bounded_test_wait_seconds(wait_timeout: object) -> float:
    return float(wait_timeout) if type(wait_timeout) is int and 0 < wait_timeout <= 86400 else 0.0


def derived_command_budget(name: str, params: dict[str, JsonValue]) -> float:
    """Account for timeout_seconds supplied by a trusted adapter after selection.

    Explicit seconds already reach the ordinary command policy. Only the listed
    native requests derive a different wire budget from public arguments.
    """
    if params.get("timeout_seconds") is not None:
        return 0.0
    action = params.get("action")
    if name == "execute_menu_item" and (
        action in (None, "execute")
        and params.get("menu_path") == "Window/General/Console"
        and params.get("wait_for") == "console_window_open"
    ):
        milliseconds = params.get("timeout_ms")
        if milliseconds is None:
            milliseconds = 300000
        if type(milliseconds) is int and 1 <= milliseconds <= MAX_COMMAND_TIMEOUT * 1000:
            return milliseconds / 1000 + SERVER_RESPONSE_GRACE
    if not isinstance(action, str):
        return 0.0
    match name:
        case "manage_editor":
            observed = action == "play" and params.get("wait_until") in (
                "first_frame",
                "scene_loaded",
            )
        case "manage_profiler":
            observed = action.lower() == "memory_take_snapshot"
        case "manage_camera" | "capture_camera":
            observed = (
                action.lower() == "screenshot" and params.get("capture_source") == "scene_view"
            )
        case "manage_play_scenario":
            observed = action in ("run", "suite_run")
        case _:
            return 0.0
    return 300 + SERVER_RESPONSE_GRACE if observed else 0.0


def resolve_public_budget(
    function, name: str, params: dict[str, JsonValue], *, trusted_builtin: bool
) -> PublicBudgetPolicy:
    """Resolve only the trusted callback actually registered for this route."""
    if trusted_builtin is not True:
        return PublicBudgetPolicy()
    declared_name = name
    if function.__module__ == "services.registry.capability_adapter":
        feature = next((entry for entry in CAPABILITIES if entry.name == name), None)
        if feature is None or params.get("action") not in feature.actions:
            return PublicBudgetPolicy()
        from services.registry.capability_adapter import get_capability_implementation

        function = get_capability_implementation(function, name)
        if function is None:
            return PublicBudgetPolicy()
        declared_name = feature.source
    module_name = getattr(function, "__module__", "")
    callback = getattr(function, "__name__", "")
    if callback != declared_name:
        return PublicBudgetPolicy()
    short_module = module_name.removeprefix("services.tools.")
    refresh = (short_module, callback) == ("refresh_unity", "refresh_unity")
    test_wait = (short_module, callback) == ("run_tests", "get_test_job")
    derived = derived_command_budget(callback, params) if short_module == callback else 0.0
    if not (refresh or test_wait or derived or (short_module, callback) in READINESS_CALLBACKS):
        return PublicBudgetPolicy()
    if module_name != "services.tools." + short_module:
        return PublicBudgetPolicy()
    module = importlib.import_module(module_name)
    code = getattr(function, "__code__", None)
    if (
        getattr(module, callback, None) is not function
        or code is None
        or Path(code.co_filename).resolve() != Path(module.__file__).resolve()
    ):
        return PublicBudgetPolicy()
    if refresh:
        value = params.get("timeout_seconds", 300.0)
        if type(value) in (int, float) and math.isfinite(value) and 1 <= value <= 86400:
            return PublicBudgetPolicy(hard_seconds=float(value))
        return PublicBudgetPolicy()
    if test_wait:
        return PublicBudgetPolicy(bounded_test_wait_seconds(params.get("wait_timeout")))
    if derived:
        return PublicBudgetPolicy(derived)
    action = params.get("action")
    if isinstance(action, str):
        action = (
            action.strip().lower()
            if short_module == "manage_ugui"
            else action.lower()
            if short_module == "manage_ui"
            else action
        )
    else:
        action = None
    mutation = False
    hard = None
    if short_module == "manage_script":
        if callback in {"create_script", "delete_script"}:
            mutation = True
        elif callback == "manage_script":
            mutation = action in {"create", "delete"}
        else:
            try:
                options = module._normalize_script_options(params.get("options"))
            except ValueError:
                return PublicBudgetPolicy()
            mutation = not options.get("preview") and not options.get("debug_preview")
    elif short_module == "script_apply_edits":
        try:
            options = module._normalize_script_options(params.get("options"))
        except ValueError:
            return PublicBudgetPolicy()
        mutation = not options.get("preview")
        if options.get("mixed_order") == "request":
            value = float(config.command_total_timeout)
            hard = value if math.isfinite(value) and value > 0 else None
    elif short_module == "manage_audio":
        mutation = action in {"set_routing", "apply_import_settings"}
    elif short_module == "manage_localization":
        mutation = action in {"set_string_entry", "set_asset_entry", "set_fallbacks"}
    elif short_module == "manage_ugui":
        mutation = action in module._MUTATIONS
    elif short_module == "manage_ui":
        mutation = (
            action
            in {
                "create",
                "update",
                "delete",
                "attach_ui_document",
                "detach_ui_document",
                "create_panel_settings",
                "update_panel_settings",
                "render_ui",
                "link_stylesheet",
                "modify_visual_element",
            }
            or action == "patch_source"
            and params.get("preview", True) is False
        )
    ready = configured_wait_timeout("UNITY_MCP_EDITOR_READY_TIMEOUT", 300.0) if mutation else 0.0
    return PublicBudgetPolicy(ready, hard)

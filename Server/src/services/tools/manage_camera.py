from typing import Annotated, Any, Literal

from fastmcp import Context
from fastmcp.server.server import ToolResult
from mcp.types import ToolAnnotations
from pydantic import Field

from services.registry.capability_adapter import capability_command
from services.registry.capability_catalog import CAMERA_INVENTORY_READ, BRAIN_GUIDANCE
from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
from services.tools.rendering_limits import orbit_limits_error, screenshot_limits_error
from services.tools.utils import (
    build_screenshot_params,
    extract_screenshot_images,
    normalize_properties,
)
from transport.unity_transport import send_with_unity_instance
from transport.legacy.unity_connection import async_send_command_with_retry

# All possible actions grouped by category
SETUP_ACTIONS = ["ping", "ensure_brain", "get_brain_status"]

CREATION_ACTIONS = ["create_camera"]

CONFIGURATION_ACTIONS = [
    "set_target",
    "set_priority",
    "set_lens",
    "set_body",
    "set_aim",
    "set_noise",
]

EXTENSION_ACTIONS = ["add_extension", "remove_extension"]

CONTROL_ACTIONS = [
    "set_blend",
    "force_camera",
    "release_override",
    "list_cameras",
]

CAPTURE_ACTIONS = ["screenshot", "screenshot_multiview"]

ALL_ACTIONS = (
    SETUP_ACTIONS
    + CREATION_ACTIONS
    + CONFIGURATION_ACTIONS
    + EXTENSION_ACTIONS
    + CONTROL_ACTIONS
    + CAPTURE_ACTIONS
)


_ORBIT_FIELDS = ("orbit_angles", "orbit_elevations", "orbit_distance", "orbit_fov")
# The surround capture uses its own camera and always returns its six images inline.
_MULTIVIEW_IGNORED = (
    "camera",
    "screenshot_file_name",
    "screenshot_super_size",
    "view_position",
    "view_rotation",
    *_ORBIT_FIELDS,
)


def _ignored_capture_inputs(action: str, **inputs: Any) -> str | None:
    """Name capture inputs the Editor would not apply, or None."""
    ignored = [
        name for name in ("target", "search_method", "properties") if inputs[name] is not None
    ]
    if action == "screenshot_multiview" or str(inputs["batch"] or "").lower() == "surround":
        ignored += [name for name in _MULTIVIEW_IGNORED if inputs[name] is not None]
        if inputs["batch"] is not None and str(inputs["batch"]).lower() != "surround":
            ignored.append("batch")
        if inputs["include_image"] is not None and str(inputs["include_image"]).strip().lower() in {
            "false",
            "0",
        }:
            ignored.append("include_image")
        if inputs["capture_source"] == "scene_view":
            return "capture_source='scene_view' does not support batch modes."
    else:
        orbit = str(inputs["batch"] or "").lower() == "orbit"
        positioned = inputs["capture_source"] != "scene_view" and (
            inputs["view_target"] is not None or inputs["view_position"] is not None
        )
        unused = _MULTIVIEW_IGNORED[:5] if orbit else _ORBIT_FIELDS
        ignored += [name for name in unused if inputs[name] is not None]
        if positioned and not orbit:
            ignored += [
                name for name in ("camera", "screenshot_super_size") if inputs[name] is not None
            ]
        if not orbit and not positioned and inputs["view_rotation"] is not None:
            ignored.append("view_rotation")
        if (
            (orbit or positioned)
            and inputs["include_image"] is not None
            and str(inputs["include_image"]).strip().lower() in {"false", "0"}
        ):
            ignored.append("include_image")
    if not ignored:
        return None
    return f"{action} does not apply " + ", ".join(ignored) + "."


@mcp_for_unity_tool(
    group="legacy",
    description=(
        "Manage cameras (Unity Camera + Cinemachine). Works without Cinemachine using basic Camera; "
        "unlocks presets, pipelines, and blending when Cinemachine is installed. "
        "Authoring writes include bounded verification of the affected camera or component. "
        "Activation and blend completion have separate observations. "
        f"Use ping to check Cinemachine availability. {CAMERA_INVENTORY_READ}\n\n"
        "SETUP:\n"
        "- ping: Check if Cinemachine is available\n"
        "- ensure_brain: Ensure CinemachineBrain exists on main camera\n"
        "- get_brain_status: Get Brain state (active camera, blend, etc.)\n\n"
        "CAMERA CREATION:\n"
        "- create_camera: Create a camera. Explicit preset (third_person, freelook, follow, dolly, "
        "static, top_down, side_scroller) and priority require Cinemachine. Omit both to allow "
        "creation of a basic Camera without Cinemachine.\n\n"
        "CAMERA CONFIGURATION:\n"
        "- set_target: Set Follow and/or LookAt targets on a camera\n"
        "- set_priority: Set camera priority for Brain selection\n"
        "- set_lens: Configure lens (fieldOfView, nearClipPlane, farClipPlane, orthographicSize, dutch)\n"
        "- set_body: Configure Body component (bodyType to swap, plus component properties)\n"
        "- set_aim: Configure Aim component (aimType to swap, plus component properties)\n"
        "- set_noise: Configure Noise component (amplitudeGain, frequencyGain)\n\n"
        "EXTENSIONS:\n"
        "- add_extension: Add extension (extensionType: CinemachineConfiner2D, CinemachineDeoccluder, "
        "CinemachineImpulseListener, CinemachineFollowZoom, CinemachineRecomposer, etc.)\n"
        "- remove_extension: Remove extension by type\n\n"
        "CAMERA CONTROL:\n"
        "- set_blend: Configure default blend (style: Cut/EaseInOut/Linear/etc., duration)\n"
        f"- force_camera: Override Brain to use specific camera. {BRAIN_GUIDANCE}\n"
        "- release_override: Release camera override\n"
        "- list_cameras: List all cameras with status\n\n"
        "CAPTURE:\n"
        "- screenshot: Capture a screenshot. When no camera is specified, file-only requests use "
        "native Game View capture when available, and inline images use a composited Play mode frame "
        "when available. An automatic camera render reports camera_fallback and its reason. "
        "Specifying a camera renders that viewpoint directly. Camera renders omit Screen Space - Overlay "
        "canvases and UI Toolkit panels. "
        "Supports include_image=true for inline base64 PNG, "
        "batch='surround' for 6-angle contact sheet, batch='orbit' for configurable grid, "
        "view_target/view_position for positioned capture, and capture_source='scene_view' to capture "
        "the active Unity Scene View viewport.\n"
        "- screenshot_multiview: Shorthand for screenshot with batch='surround' and include_image=true."
    ),
    annotations=ToolAnnotations(
        title="Manage Camera",
        destructiveHint=True,
    ),
)
async def manage_camera(
    ctx: Context,
    action: Annotated[str, Literal[*ALL_ACTIONS], "The camera action to perform."],
    target: Annotated[str | None, "Target camera (name, path, or instance ID)."] = None,
    search_method: Annotated[
        Literal["by_id", "by_name", "by_path"] | None,
        "How to find target.",
    ] = None,
    properties: Annotated[
        dict[str, Any] | str | None,
        "Action-specific parameters (dict or JSON string).",
    ] = None,
    # --- screenshot params ---
    screenshot_file_name: Annotated[
        str | None, "Screenshot file name (optional). Defaults to timestamp."
    ] = None,
    screenshot_super_size: Annotated[
        int | str | None, "Screenshot supersize multiplier (integer 1 to 4)."
    ] = None,
    camera: Annotated[
        str | None,
        "Camera to capture from (name, path, or instance ID). "
        "Omit for default Game View capture, which can fall back to an existing camera. "
        "Camera renders omit Screen Space - Overlay canvases and UI Toolkit panels.",
    ] = None,
    include_image: Annotated[
        bool | str | None, "If true, return screenshot as inline base64 PNG. Default false."
    ] = None,
    max_resolution: Annotated[
        int | str | None,
        "Max resolution (longest edge px) for inline image, 1 to 8192. Default 640. "
        "The Editor also enforces frame and aggregate pixel budgets.",
    ] = None,
    capture_source: Annotated[
        Literal["game_view", "scene_view"] | None,
        "Screenshot source. 'game_view' (default) captures the game/camera path; "
        "'scene_view' captures the active Unity Scene View viewport.",
    ] = None,
    batch: Annotated[
        str | None, "Batch capture mode: 'surround' (6 angles) or 'orbit' (configurable grid)."
    ] = None,
    view_target: Annotated[
        str | int | list[float] | None,
        "Target to focus on. GameObject name/path/ID or three finite world coordinates [x,y,z]. "
        "For game_view: aims camera at target. For scene_view: frames the Scene View on the target.",
    ] = None,
    view_position: Annotated[
        list[float] | str | None, "World position [x,y,z] to place camera for positioned capture."
    ] = None,
    view_rotation: Annotated[
        list[float] | str | None,
        "Euler rotation [x,y,z] for camera. Overrides view_target if both provided.",
    ] = None,
    orbit_angles: Annotated[
        int | str | None, "Number of azimuth samples for batch='orbit' (default 8, max 36)."
    ] = None,
    orbit_elevations: Annotated[
        list[float] | str | None,
        "Elevation angles in degrees for batch='orbit' (default [0, 30, -15]). "
        "1 to 16 finite angles; at most 128 total orbit shots.",
    ] = None,
    orbit_distance: Annotated[
        float | str | None, "Camera distance from target for batch='orbit' (default auto)."
    ] = None,
    orbit_fov: Annotated[
        float | str | None, "Camera FOV in degrees for batch='orbit' (default 60)."
    ] = None,
    output_folder: Annotated[
        str | None,
        "Optional folder for screenshot output. Project-relative (e.g. 'Assets/Screenshots' or 'Captures') "
        "or absolute path inside the project. Overrides the user's Editor preference. "
        "If omitted, falls back to the Editor preference, then to the built-in default (Assets/Screenshots).",
    ] = None,
    timeout_seconds: Annotated[
        int | None,
        Field(ge=1, le=86400, strict=True),
        "Scene View repaint wait budget in seconds. The default for Scene View is 300.",
    ] = None,
) -> dict[str, Any] | ToolResult:
    """Unified camera management tool (Unity Camera + Cinemachine)."""

    action_normalized = action.lower()

    if action_normalized not in ALL_ACTIONS:
        categories = {
            "Setup": SETUP_ACTIONS,
            "Creation": CREATION_ACTIONS,
            "Configuration": CONFIGURATION_ACTIONS,
            "Extensions": EXTENSION_ACTIONS,
            "Control": CONTROL_ACTIONS,
            "Capture": CAPTURE_ACTIONS,
        }
        category_list = "; ".join(
            f"{cat}: {', '.join(actions)}" for cat, actions in categories.items()
        )
        return {
            "success": False,
            "message": (
                f"Unknown action '{action}'. Available actions by category — {category_list}. "
                "Run with action='ping' to check Cinemachine availability."
            ),
        }

    _, properties_error = normalize_properties(properties)
    if properties_error:
        return {"success": False, "message": properties_error}

    params_dict: dict[str, Any] = {"action": action_normalized}
    if properties is not None:
        params_dict["properties"] = properties
    if target is not None:
        params_dict["target"] = target
    if search_method is not None:
        params_dict["searchMethod"] = search_method

    if action_normalized not in CAPTURE_ACTIONS:
        fields = {
            "screenshot_file_name": screenshot_file_name,
            "screenshot_super_size": screenshot_super_size,
            "camera": camera,
            "include_image": include_image,
            "max_resolution": max_resolution,
            "capture_source": capture_source,
            "batch": batch,
            "view_target": view_target,
            "view_position": view_position,
            "view_rotation": view_rotation,
            "orbit_angles": orbit_angles,
            "orbit_elevations": orbit_elevations,
            "orbit_distance": orbit_distance,
            "orbit_fov": orbit_fov,
            "output_folder": output_folder,
        }
        ignored = [name for name, value in fields.items() if value is not None]
        if ignored:
            return {
                "success": False,
                "message": f"{action_normalized} does not apply " + ", ".join(ignored) + ".",
            }

    if action_normalized in CAPTURE_ACTIONS:
        ignored_error = _ignored_capture_inputs(
            action_normalized,
            target=target,
            search_method=search_method,
            properties=properties,
            batch=batch,
            include_image=include_image,
            capture_source=capture_source,
            camera=camera,
            screenshot_file_name=screenshot_file_name,
            screenshot_super_size=screenshot_super_size,
            view_target=view_target,
            view_position=view_position,
            view_rotation=view_rotation,
            orbit_angles=orbit_angles,
            orbit_elevations=orbit_elevations,
            orbit_distance=orbit_distance,
            orbit_fov=orbit_fov,
        )
        if ignored_error:
            return {"success": False, "message": ignored_error}

    # Screenshot params — only relevant for screenshot/screenshot_multiview actions
    if action_normalized in CAPTURE_ACTIONS:
        err = build_screenshot_params(
            params_dict,
            screenshot_file_name=screenshot_file_name,
            screenshot_super_size=screenshot_super_size,
            camera=camera,
            include_image=include_image,
            max_resolution=max_resolution,
            capture_source=capture_source,
            batch=batch,
            view_target=view_target,
            orbit_angles=orbit_angles,
            orbit_elevations=orbit_elevations,
            orbit_distance=orbit_distance,
            orbit_fov=orbit_fov,
            view_position=view_position,
            view_rotation=view_rotation,
            output_folder=output_folder,
        )
        if err is not None:
            return err

        capture_error = screenshot_limits_error(
            params_dict.get("superSize", 1),
            params_dict.get("maxResolution", 640),
        )
        # The native shorthand always selects surround. Nested properties are
        # not used by the native screenshot dispatcher.
        if (
            action_normalized == "screenshot"
            and str(params_dict.get("batch", "")).lower() == "orbit"
        ):
            capture_error = capture_error or orbit_limits_error(
                params_dict.get("orbitAngles", 8),
                params_dict.get("orbitElevations", [0.0, 30.0, -15.0]),
            )
        if capture_error:
            return {"success": False, "message": capture_error}

    scene_capture = (
        action_normalized in CAPTURE_ACTIONS
        and params_dict.get("captureSource", "").strip().lower() == "scene_view"
    )
    if not scene_capture and timeout_seconds is not None:
        return {
            "success": False,
            "message": "timeout_seconds applies only to a Scene View capture.",
        }
    if scene_capture:
        if timeout_seconds is None:
            timeout_seconds = 300
        if type(timeout_seconds) is not int or not 1 <= timeout_seconds <= 86400:
            return {
                "success": False,
                "message": "timeout_seconds must be an integer between 1 and 86400",
            }
        params_dict["timeout_seconds"] = timeout_seconds

    unity_instance = await get_unity_instance_from_context(ctx)
    result = await send_with_unity_instance(
        async_send_command_with_retry,
        unity_instance,
        capability_command("manage_camera"),
        params_dict,
        **({"retry_on_reload": False} if scene_capture else {}),
    )

    if not isinstance(result, dict):
        return {"success": False, "message": str(result)}

    # For capture actions, check for inline images to return as ImageContent
    if action_normalized in CAPTURE_ACTIONS:
        image_result = extract_screenshot_images(result)
        if image_result is not None:
            return image_result

    return result

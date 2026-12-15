"""Bounded, explicitly polled Editor video recording jobs."""

import math
import re
from functools import partial
from pathlib import PurePosixPath
from typing import Annotated, Any, Final, Literal, assert_never
from uuid import uuid4

from fastmcp import Context
from mcp.types import ToolAnnotations
from pydantic import Field

from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
from transport.legacy.unity_connection import async_send_command_with_retry
from transport.unity_transport import send_with_unity_instance

MAX_PIXEL_FRAMES: Final = 20_000_000_000_000


@mcp_for_unity_tool(
    description=(
        "Start, poll or stop a bounded silent MP4 recording of Unity Game View or Scene View. "
        "start returns job_id immediately; poll status explicitly or stop to finalize. Game View requires "
        "running unpaused Play Mode and rendered end-of-frame callbacks; Scene View must stay visible. "
        "Focus is not checked or changed. Keep Game View rendering: switching views or hiding it may "
        "suspend callbacks; five seconds without a rendered frame fails the job. "
        "Windows/macOS interactive Editors only, subject to native MediaEncoder codec availability; "
        "capabilities reports support. Frames carry actual capture timestamps (variable frame rate); "
        "status reports actual frames and skipped sample slots. Output paths are local to the Unity host, "
        "inside project Captures/Recordings, with no overwrite or inline base64. Interrupted/failed jobs "
        "discard partial video. aspect_mode defaults to stretch; fit preserves the full source with "
        "black padding and crop fills the output with a centered crop. "
        "Both encoded pixels and source plus encoded pixels have a 20 trillion total pixel-frame budget."
    ),
    annotations=ToolAnnotations(title="Manage Recording", readOnlyHint=False, destructiveHint=True),
)
async def manage_recording(
    ctx: Context,
    action: Annotated[Literal["capabilities", "start", "status", "stop"], "Recording operation."],
    job_id: Annotated[
        str | None,
        "Optional 32 lowercase hexadecimal characters for an idempotent start in this Editor session. "
        "Generated if omitted. Use the returned ID for status/stop.",
    ] = None,
    capture_source: Annotated[Literal["game_view", "scene_view"], "View to capture."] = "game_view",
    duration_seconds: Annotated[
        float, Field(ge=0.1, le=3600, allow_inf_nan=False), "Maximum wall-clock recording duration."
    ] = 10,
    fps: Annotated[
        int, Field(ge=1, le=60), "Maximum sampling rate; missing frames are not synthesized."
    ] = 15,
    width: Annotated[int, Field(ge=16, le=4096), "Even output width."] = 1280,
    height: Annotated[int, Field(ge=16, le=4096), "Even output height."] = 720,
    output_folder: Annotated[
        str | None,
        "Project-relative directory within Captures/Recordings, or an absolute path inside it.",
    ] = None,
    file_name: Annotated[
        str | None, "New plain filename, optionally ending in .mp4; generated if omitted."
    ] = None,
    aspect_mode: Annotated[
        Literal["stretch", "fit", "crop"],
        "Resize policy: stretch (default), fit with black padding, or centered crop.",
    ] = "stretch",
    wait_timeout: Annotated[
        int, Field(strict=True, ge=0, le=60), "Optional bounded completion observation, in seconds."
    ] = 0,
) -> dict[str, Any]:
    """Validate recording bounds and route one operation to the selected Unity instance."""
    from services.job_completion import prepare_wait, complete_job, recording_observations

    observation_target = await prepare_wait(ctx, wait_timeout)
    params: dict[str, Any] = {"action": action}
    match action:
        case "start":
            if job_id is not None and not re.fullmatch("[0-9a-f]{32}", job_id):
                return {
                    "success": False,
                    "error": "A start job_id must be 32 lowercase hexadecimal characters.",
                }
            if width % 2 or height % 2:
                return {"success": False, "error": "Recording width/height must be even integers."}
            if width * height * math.ceil(duration_seconds * fps) > MAX_PIXEL_FRAMES:
                return {
                    "success": False,
                    "error": "Recording exceeds the total pixel-frame budget; reduce resolution, fps or duration.",
                }
            if (
                output_folder is not None
                and ".." in PurePosixPath(output_folder.replace("\\", "/")).parts
            ):
                return {
                    "success": False,
                    "error": "Recording output paths must not contain traversal segments.",
                }
            if file_name is not None and (
                not file_name.strip()
                or len(file_name) > 128
                or file_name != file_name.strip()
                or any(ord(char) < 32 or char in '<>:"/\\|?*' for char in file_name)
            ):
                return {
                    "success": False,
                    "error": "file_name must be a plain filename without paths or reserved characters (up to 128 characters).",
                }
            params.update(
                job_id=job_id if job_id is not None else uuid4().hex,
                capture_source=capture_source,
                duration_seconds=duration_seconds,
                fps=fps,
                width=width,
                height=height,
            )
            if output_folder is not None:
                params["output_folder"] = output_folder
            if file_name is not None:
                params["file_name"] = file_name
            if aspect_mode != "stretch":
                params["aspect_mode"] = aspect_mode
        case "status" | "stop":
            if job_id is None or not job_id.strip():
                return {"success": False, "error": "job_id is required for recording status/stop."}
            params["job_id"] = job_id
        case "capabilities":
            pass
        case unreachable:
            assert_never(unreachable)
    unity_instance = await get_unity_instance_from_context(ctx)
    response = await send_with_unity_instance(
        async_send_command_with_retry,
        unity_instance,
        "manage_recording",
        params,
    )
    if action == "start" and isinstance(response, dict) and response.get("success") is False:
        detail = response.get("data")
        if isinstance(detail, dict) and (
            detail.get("reason") == "outcome_unknown"
            or detail.get("dispatch") == "dispatched"
            and detail.get("phase") == "result_delivery"
        ):
            return {
                **response,
                "message": response.get("message")
                or (
                    "Check recording status with this job_id on the same Editor. Older Editor packages "
                    "assign their own ID and may not recognize the submitted ID after a lost reply."
                ),
                "data": {**detail, "job_id": params["job_id"]},
            }
        # A rejected start can carry the already-active recording's snapshot.
        return response
    from models.unity_response import checked_job_receipt

    response = checked_job_receipt("manage_recording", params, response)
    if not isinstance(response, dict) or response.get("success") is not True:
        return response
    pending = recording_observations.get()
    if wait_timeout and pending is not None and isinstance(response, dict):
        observe = partial(
            complete_job, ctx, observation_target, "recording", wait_timeout=wait_timeout
        )
        pending.append((response, observe))
        return response
    return await complete_job(ctx, observation_target, "recording", response, wait_timeout)

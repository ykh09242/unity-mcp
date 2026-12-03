"""Prepare and run bounded source-linked verification profiles."""

from typing import Annotated, Any

from fastmcp import Context
from mcp.types import ToolAnnotations

from models.verification import VerificationAction
from services.composed_project import execute_composed
from services.registry import mcp_for_unity_tool
from services.verification.service import VerificationService


@mcp_for_unity_tool(
    group="testing",
    description=(
        "Run project verification with source-linked stage reports. profiles reads defaults and explicit project overrides without writing. "
        "set_profile requires profile_id, profile and expected_hash from profiles (missing for a new file). "
        "observe_assembly reads an asmdef path and source from Editor and active-target Player compiler inputs. "
        "observe_texture reads a texture .meta path, importer platform and direct material/scene references within search_folder. "
        "For scripts, prepare takes paths XOR change_set_id and optional profile_id, capture_baseline or baseline_id. "
        "For registered local standalone builds, prepare or run takes candidate_id with optional baseline_candidate_id and source_mode (current or frozen). "
        "execute_selected_checks=true also runs mapped checks in the selected Editor. Mapped tests accept selected_test_mode and selected_test_scene_save_policy. Mapped profiles use their own policy. "
        "It freezes selection and profile; poll status with preparation_id until ready before editing after a requested baseline. "
        "run takes preparation_id, or paths XOR change_set_id with an optional profile_id/baseline_id to prepare and start together. "
        "wait_seconds (0..5, default 0) observes the original run without canceling it on expiry. "
        "Repeating run with preparation_id observes that same run. Capture pre-edit baselines through prepare. status accepts run_id XOR preparation_id. "
        "cancel and report take run_id. Cancellation intent does not prove child termination: inspect native_settled and retained child IDs. "
        "Defaults are script-check, editmode-check and playmode-check. Profiles allow refresh_policy, analysis_required, diagnostic_scope, "
        "fail_on severities, impact, test_mode and explicit test/assembly/category selectors plus bounded stage deadlines. "
        "Test profiles accept scene_save_policy: preserve refuses dirty scenes, save writes named dirty scenes and refuses untitled edits. Omission saves named dirty scenes and skips untitled scenes. "
        "Saved scenarios may enter Play Mode and load their declared scenes. Unknown console loss prevents a clean pass. "
        "Reports last 30 minutes after settlement, bounded to 16 per owner/project and 64 shared; expired or restarted handles never rerun work."
    ),
    annotations=ToolAnnotations(title="Manage Verification", destructiveHint=True),
)
async def manage_verification(
    ctx: Context,
    action: VerificationAction,
    options: Annotated[
        dict[str, Any] | None, "Action-specific profile, selection or owned handle parameters."
    ] = None,
) -> dict[str, Any]:
    service = getattr(ctx.fastmcp, "_verification_service", None)
    if service is None:
        service = VerificationService()
        ctx.fastmcp._verification_service = service
    return await execute_composed(service, ctx, action, options)

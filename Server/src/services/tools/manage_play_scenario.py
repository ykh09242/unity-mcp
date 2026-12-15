"""Save and run bounded Unity-owned Play Mode scenarios without Python polling."""

from typing import Annotated

from fastmcp import Context
from mcp.types import ToolAnnotations
from models.models import MCPResponse
from models.play_scenarios import (
    HistoryOffset,
    HistoryPageSize,
    JobId,
    PlayScenario,
    PlayScenarioCommand,
    PlayScenarioSuite,
    RepeatCount,
    RunTimeout,
    ScenarioAction,
    ScenarioName,
)
from pydantic import JsonValue, ValidationError
from services.registry import mcp_for_unity_tool
from services.workflow_summaries import attach_summary
from services.tools import get_unity_instance_from_context
from transport.legacy.unity_connection import async_send_command_with_retry
from transport.unity_transport import send_with_unity_instance
from typing_extensions import TypedDict


class PlayScenarioResponse(TypedDict, total=False):
    """Preserve Unity job state, per-step results and bounded failure logs."""

    success: bool
    message: str | None
    error: str | None
    code: str
    hint: str | None
    data: JsonValue


@mcp_for_unity_tool(
    group="testing",
    description=(
        "Save/get/list/delete scenarios and suites; reports history and run/status/cancel Unity-owned jobs. "
        "Suite actions use suite_ prefixes, suite_save takes suite and suite_status/cancel take suite_id. "
        "run accepts an optional dataset; typed explicit scalar bindings are expanded and validated before saving. "
        "save takes a whole definition; get/delete/run take its name. reports and suite_reports accept a name filter. "
        "Set page_size or offset to list compact IDs, then status or suite_status for one full report. "
        "status reads the existing job's runtime step results and terminal outcome; run only starts it. "
        "status/cancel require a 32-character lowercase hexadecimal job_id. "
        "run returns immediately; each repeat executes setup_steps, steps, then bounded cleanup_steps. "
        "Steps load_scene/wait_scene use Assets/... .unity paths; click_ui/wait_object/wait_ui_focus use target_id or exact "
        "hierarchy paths in the active or explicitly selected scene. wait_ui_focus reads native uGUI "
        "EventSystem selection. uGUI click_mode direct dispatches events; raycast verifies a visible hit. "
        "wait conditions support stability and object count/active/component/property. log_policy defaults "
        "strict; metrics are diagnostic, resources assert registered growth and screenshots/timeline opt-in. "
        "wait_state reads an explicit registered state_id scalar without reflection; reset_state invokes registered reset_ids explicitly; query_budget bounds actual target searches. Tags select "
        "sequential suite children in one Editor. Unity polls; Python does not. End leaves Play "
        "unchanged; load_scene does not reset DontDestroyOnLoad or static state without explicit reset participants."
    ),
    annotations=ToolAnnotations(
        title="Manage Play Scenario", readOnlyHint=False, destructiveHint=True
    ),
)
async def manage_play_scenario(
    ctx: Context,
    action: Annotated[ScenarioAction, "save, get, list, delete, run, status, cancel or reports"],
    scenario: Annotated[PlayScenario | None, "Whole scenario definition for save"] = None,
    suite: Annotated[PlayScenarioSuite | None, "Whole suite definition for suite_save"] = None,
    suite_id: Annotated[
        JobId | None, "suite_status/suite_cancel ID; optional suite_run key"
    ] = None,
    dataset: Annotated[
        ScenarioName | None, "Optional saved dataset case for run; omission uses parameter defaults"
    ] = None,
    source_revision: Annotated[
        str | None, "Optional caller-provided run revision label, at most 128 UTF-16 units"
    ] = None,
    name: Annotated[
        ScenarioName | None, "Saved name for get/delete/run; optional reports filter"
    ] = None,
    job_id: Annotated[JobId | None, "Required for status/cancel; optional run request key"] = None,
    repeat_count: Annotated[RepeatCount | None, "run repetitions, default 1"] = None,
    timeout_seconds: Annotated[
        RunTimeout | None, "run total timeout in seconds, default 300"
    ] = None,
    page_size: Annotated[
        HistoryPageSize | None, "reports/suite_reports summary page size (1-20)"
    ] = None,
    offset: Annotated[
        HistoryOffset | None, "Zero-based summary offset (0-20); continue with next_offset"
    ] = None,
) -> PlayScenarioResponse:
    """Validate once, resolve the selected instance once and dispatch without replay."""
    try:
        command = PlayScenarioCommand(
            action=action,
            scenario=scenario,
            suite=suite,
            suite_id=suite_id,
            source_revision=source_revision,
            dataset=dataset,
            name=name,
            job_id=job_id,
            repeat_count=repeat_count,
            timeout_seconds=timeout_seconds,
            page_size=page_size,
            offset=offset,
        )
    except ValidationError as exc:
        return {"success": False, "error": f"Invalid play scenario parameters: {exc}"}
    unity_instance = await get_unity_instance_from_context(ctx)
    params = command.wire_parameters()
    response = await send_with_unity_instance(
        async_send_command_with_retry,
        unity_instance,
        "manage_play_scenario",
        params,
        retry_on_reload=False,
    )
    if isinstance(response, MCPResponse):
        response = response.model_dump(exclude_none=True)
    from models.unity_response import checked_job_receipt

    response = checked_job_receipt("manage_play_scenario", params, response)
    return attach_summary(response, "scenario")

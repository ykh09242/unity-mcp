"""Explicit native cancellation intent; a receipt is not completed termination."""

from typing import Annotated, Any, Self

from fastmcp import Context
from mcp.types import ToolAnnotations
from pydantic import BaseModel, Field, ValidationError, model_validator

from models import MCPResponse
from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
from transport.legacy.unity_connection import async_send_command_with_retry
from transport.unity_transport import send_with_unity_instance


class CancelTestJobData(BaseModel):
    job_id: str = Field(max_length=256)
    status: str = Field(max_length=64)
    native_control: dict[str, Any] | None = None
    completion: dict[str, Any] | None = Field(default=None, exclude_if=lambda value: value is None)

    @model_validator(mode="after")
    def require_native_control_after_start(self) -> Self:
        if self.native_control is None and self.status != "cancelled":
            raise ValueError("Only a cancelled job may return without native control")
        return self


class CancelTestJobResponse(MCPResponse):
    data: CancelTestJobData


@mcp_for_unity_tool(
    group="testing",
    description="Request cancellation of an owned native test job. A queued job cancelled before native execution can return status=cancelled with null native_control. For a started job, poll native_control for confirmed framework scheduler termination after task-cleanup attempts. User iterator finally, NUnit TearDown and UnityTearDown are not guaranteed. Cancelling a started job requires native control support.",
    annotations=ToolAnnotations(
        title="Cancel Test Job",
        readOnlyHint=False,
        destructiveHint=False,
        idempotentHint=True,
        openWorldHint=False,
    ),
)
async def cancel_test_job(
    ctx: Context,
    job_id: Annotated[str, Field(pattern=r"^[a-f0-9]{32}$"), "Job ID returned by run_tests"],
    wait_timeout: Annotated[
        int, Field(strict=True, ge=0, le=60), "Optional wait for native settlement, in seconds."
    ] = 0,
) -> CancelTestJobResponse | MCPResponse:
    from services.job_completion import prepare_wait, complete_job

    observation_target = await prepare_wait(ctx, wait_timeout)
    instance = await get_unity_instance_from_context(ctx)
    response = await send_with_unity_instance(
        async_send_command_with_retry, instance, "cancel_test_job", {"job_id": job_id}
    )
    value = response.model_dump() if isinstance(response, MCPResponse) else response
    if not isinstance(value, dict):
        return MCPResponse(success=False, error="Invalid native test cancellation response")
    from services.test_selectors import normalize_requested_job

    value = normalize_requested_job(value, {"job_id": job_id}, command="cancel_test_job")
    try:
        return (
            await complete_job(
                ctx,
                observation_target,
                "test",
                CancelTestJobResponse.model_validate(value),
                wait_timeout,
            )
            if value.get("success")
            else MCPResponse.model_validate(value)
        )
    except (ValidationError, UnicodeError):
        return MCPResponse(success=False, error="Invalid native test cancellation response")

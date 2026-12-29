from pydantic import BaseModel, Field
from fastmcp import Context

from models import MCPResponse
from models.unity_response import parse_resource_response
from services.registry import mcp_for_unity_resource
from services.tools import get_unity_instance_from_context
from transport.unity_transport import send_with_unity_instance
from transport.legacy.unity_connection import StdioResourceConnection, async_send_command_with_retry
from transport.protocol import project_info_read_identity


class ProjectInfoData(BaseModel):
    """Project info data fields."""

    projectRoot: str = ""
    projectName: str = ""
    unityVersion: str = ""
    platform: str = ""
    assetsPath: str = ""
    renderPipeline: str = ""
    activeInputHandler: str = ""
    packages: dict[str, bool] = Field(default_factory=dict)


class ProjectInfoResponse(MCPResponse):
    """Static project configuration information."""

    data: ProjectInfoData = ProjectInfoData()


@mcp_for_unity_resource(
    uri="mcpforunity://project/info",
    name="project_info",
    catalog_observation=True,
    read_scope="editor",
    description=(
        "Selected Editor projectRoot for Unity-relative Assets paths, Unity version and platform. "
        "The complete installed package inventory is available at mcpforunity://project/packages."
    ),
)
async def get_project_info(ctx: Context) -> ProjectInfoResponse | MCPResponse:
    """Get static project configuration information."""
    unity_instance = await get_unity_instance_from_context(ctx)
    identity = project_info_read_identity()
    if isinstance(identity, dict):
        return MCPResponse(**identity)
    if identity is False:
        return MCPResponse(
            success=False,
            error="project_info_identity_unavailable",
            message="Rediscover the selected Editor before reading its project information.",
        )
    options = {}
    if identity is not None:
        options = {"_expected_generation": identity.generation, "retry_on_reload": False}
        if isinstance(identity, StdioResourceConnection):
            options["_resource_connection"] = identity
    response = await send_with_unity_instance(
        async_send_command_with_retry, unity_instance, "get_project_info", {}, **options
    )
    return parse_resource_response(response, ProjectInfoResponse)

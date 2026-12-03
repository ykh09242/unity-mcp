from typing import Annotated, Literal, Optional
from pydantic import BaseModel, Field

from fastmcp import Context

from models import MCPResponse
from models.unity_response import parse_resource_response
from services.registry import mcp_for_unity_resource
from services.tools import get_unity_instance_from_context
from transport.unity_transport import send_with_unity_instance
from transport.legacy.unity_connection import async_send_command_with_retry
from transport.plugin_hub import extend_http_request_deadline
from transport.command_timeout import configured_wait_timeout


TestMode = Literal["EditMode", "PlayMode"]
ResourceMode = Literal["All", "EditMode", "PlayMode"]
_MAX_CURSOR = 2147483647
_TEST_PAGE_URI = "mcpforunity://tests/page/{mode}/{cursor}"
Snapshot = Annotated[str, Field(pattern=r"^[0-9a-f]{32}$")]


class TestItem(BaseModel):
    case_id: str | None = Field(
        None,
        exclude_if=lambda value: value is None,
        description="Case identity within this discovery mode.",
    )
    name: Annotated[str, Field(description="The name of the test.")]
    full_name: Annotated[str, Field(description="The full name of the test.")]
    path: Annotated[str | None, Field(description="The hierarchical path of the test.")] = None
    mode: Annotated[TestMode, Field(description="The mode the test is for.")]


class PaginatedTestsData(BaseModel):
    """Paginated test results."""

    items: list[TestItem] = Field(description="Tests on current page")
    cursor: int = Field(description="Current page cursor (0-based)")
    nextCursor: Optional[int] = Field(None, description="Next page cursor, null if last page")
    totalCount: int = Field(description="Total number of tests across all pages")
    pageSize: int = Field(description="Number of items per page")
    hasMore: bool = Field(description="Whether there are more items after this page")
    snapshot: Snapshot | None = Field(
        None,
        exclude_if=lambda value: value is None,
        description="Pass with nextCursor to reuse discovery, or with a row's case_id and mode to run one addressable case.",
    )


class GetTestsResponse(MCPResponse):
    """Response containing paginated test data."""

    data: PaginatedTestsData = Field(description="Paginated test data")
    next_uri: str | None = Field(
        default=None,
        exclude_if=lambda value: value is None,
        description="URI of the next tests resource page with the same mode.",
    )


def parse_discovery_page(response, response_type: type[MCPResponse], snapshot: str | None):
    result = parse_resource_response(response, response_type)
    if (
        isinstance(result, response_type)
        and snapshot is not None
        and result.data.snapshot != snapshot
    ):
        # An older Editor may accept the new argument but return an unrelated fresh page.
        return MCPResponse(
            success=False,
            error="test_discovery_snapshot_invalid",
            message="Restart at cursor 0 without a snapshot on the selected Editor.",
        )
    return result


async def _read_tests_page(
    ctx: Context, mode: ResourceMode, cursor: int | None = None, snapshot: str | None = None
) -> GetTestsResponse | MCPResponse:
    timeout_seconds = configured_wait_timeout("UNITY_MCP_TEST_DISCOVERY_TIMEOUT", 300) or 300
    extend_http_request_deadline(timeout_seconds + 5)
    unity_instance = await get_unity_instance_from_context(ctx)

    params: dict[str, int | str] = {"timeout_seconds": timeout_seconds}
    command = "get_tests"
    if mode != "All":
        params["mode"] = mode
        command = "get_tests_for_mode"
    if cursor is not None:
        params["cursor"] = cursor
    if snapshot is not None:
        params["snapshot"] = snapshot
    response = await send_with_unity_instance(
        async_send_command_with_retry, unity_instance, command, params
    )
    result = parse_discovery_page(response, GetTestsResponse, snapshot)
    if isinstance(result, GetTestsResponse):
        page = result.data
        result.next_uri = None
        if (
            page.hasMore
            and page.nextCursor is not None
            and max(page.cursor, cursor or 0) < page.nextCursor <= _MAX_CURSOR
        ):
            continuation = str(page.nextCursor)
            if page.snapshot:
                continuation += "." + page.snapshot
            result.next_uri = _TEST_PAGE_URI.format(mode=mode, cursor=continuation)
    return result


@mcp_for_unity_resource(
    uri="mcpforunity://tests",
    name="get_tests",
    description="Provides the first page of Unity tests (default 50 items). "
    "For mode filtering, read mcpforunity://tests/{mode}. "
    "Read next_uri from the response to continue. The get_tests tool supports name filtering.\n\n"
    "URI: mcpforunity://tests",
)
async def get_tests(ctx: Context) -> GetTestsResponse | MCPResponse:
    """Read the first page of both Unity test modes."""
    return await _read_tests_page(ctx, "All")


@mcp_for_unity_resource(
    uri="mcpforunity://tests/{mode}",
    name="get_tests_for_mode",
    description="Provides the first page of tests for a specific mode (EditMode or PlayMode). "
    "Read next_uri from the response to continue with the same mode. "
    "The get_tests tool supports name filtering.\n\nURI: mcpforunity://tests/{mode}",
)
async def get_tests_for_mode(
    ctx: Context,
    mode: Annotated[TestMode, Field(description="The mode to filter tests by.")],
) -> GetTestsResponse | MCPResponse:
    """Read the first page of one Unity test mode."""
    return await _read_tests_page(ctx, mode)


@mcp_for_unity_resource(
    uri=_TEST_PAGE_URI,
    name="get_tests_page",
    description="Reads a page of Unity tests for All, EditMode, or PlayMode. "
    "Follow the returned next_uri to preserve its mode, offset and optional discovery snapshot.",
)
async def get_tests_page(
    ctx: Context,
    mode: Annotated[ResourceMode, Field(description="The test mode, or All for both modes.")],
    cursor: Annotated[
        str,
        Field(
            pattern=r"^[0-9]{1,10}(?:\.[0-9a-f]{32})?$",
            description="Cursor segment from next_uri, either a decimal offset or offset.snapshot with a 32-character lowercase hexadecimal snapshot ID.",
        ),
    ],
) -> GetTestsResponse | MCPResponse:
    """Read a continuation page without depending on the optional testing tool group."""
    offset, _, snapshot = cursor.partition(".")
    if int(offset) > _MAX_CURSOR:
        raise ValueError("Test discovery cursor exceeds the maximum offset.")
    return await _read_tests_page(ctx, mode, int(offset), snapshot or None)

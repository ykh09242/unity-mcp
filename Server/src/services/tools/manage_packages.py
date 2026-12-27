from typing import Annotated, Any, Optional, Literal
from urllib.parse import unquote, urlsplit
import re

from fastmcp import Context
from mcp.types import ToolAnnotations
from models.package_query import attach_package_job_id, recover_package_response

from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
from transport.unity_transport import send_with_unity_instance
from transport.legacy.unity_connection import async_send_command_with_retry

ALL_ACTIONS = [
    "list_packages",
    "search_packages",
    "get_package_info",
    "ping",
    "status",
    "add_package",
    "remove_package",
    "embed_package",
    "resolve_packages",
    "add_registry",
    "remove_registry",
    "list_registries",
]


def _is_valid_registry_url(url: str) -> bool:
    try:
        parsed = urlsplit(url)
        # Accessing port also rejects malformed and out-of-range explicit ports.
        _ = parsed.port
        return (
            parsed.scheme in {"http", "https"}
            and bool(parsed.hostname)
            and not any(char.isspace() for char in parsed.hostname)
            and parsed.username is None
            and not parsed.query
            and not parsed.fragment
        )
    except ValueError:
        return False


def _has_source_credentials(value: str) -> bool:
    """Accept only credential-free Git sources and UPM's package path query."""
    source = value[4:] if value.lower().startswith("git+") else value
    if "://" not in source:
        return bool(re.match(r"^[^\s/]*:[^\s/]*@[^\s/]+:", source))
    try:
        parsed = urlsplit(source)
        _ = parsed.port
        if not parsed.scheme or not parsed.netloc and parsed.scheme != "file":
            return True
        if parsed.username is not None and (
            parsed.scheme != "ssh" or parsed.password is not None or ":" in unquote(parsed.username)
        ):
            return True
        return bool(parsed.query and not re.fullmatch(r"path=[^&#]*", parsed.query, re.I))
    except ValueError:
        return True


async def _send_packages_command(
    unity_instance: str | None,
    params_dict: dict[str, Any],
) -> dict[str, Any]:
    result = await send_with_unity_instance(
        async_send_command_with_retry, unity_instance, "manage_packages", params_dict
    )
    return result if isinstance(result, dict) else {"success": False, "message": str(result)}


@mcp_for_unity_tool(
    group="core",
    description=(
        "Manage Unity packages: query, install, remove, embed, and configure registries. "
        "Requires Editor consent for manage_packages. The read-only mcpforunity://project/packages "
        "resource lists registered versions, with details at /{package_name}.\n\n"
        "Mutations require edit+run. Sources must use external Git/UPM authentication; "
        "embedded credentials and URL queries other than Git ?path= are rejected.\n\n"
        "QUERY (read-only):\n"
        "- list_packages: Start a Package Manager dependency list request\n"
        "- search_packages: Search Unity registry by keyword\n"
        "- get_package_info: Get details about a specific installed package\n"
        "- ping: Check package manager availability\n"
        "- status: Poll async job status (job_id required for list/search; optional for add/remove/embed/resolve)\n\n"
        "INSTALL/REMOVE:\n"
        "- add_package: Install a package (name, name@version, git URL, or file: path)\n"
        "- remove_package: Remove a package (checks dependents; use force=true to override)\n\n"
        "REGISTRIES:\n"
        "- list_registries: List all scoped registries\n"
        "- add_registry: Add a scoped registry (e.g., OpenUPM)\n"
        "- remove_registry: Remove a scoped registry\n\n"
        "UTILITY:\n"
        "- embed_package: Copy package to local Packages/ for editing\n"
        "- resolve_packages: Trigger re-resolution; completion stays unknown (void Unity API).\n"
        "  Session-only job observations do not prove idleness or safe retry; status never repeats Resolve."
    ),
    annotations=ToolAnnotations(
        title="Manage Packages",
        destructiveHint=True,
        readOnlyHint=False,
    ),
)
async def manage_packages(
    ctx: Context,
    action: Annotated[str, Literal[*ALL_ACTIONS], "The package action to perform."],
    package: Annotated[
        Optional[str], "Package identifier (name, name@version, git URL, or file: path)."
    ] = None,
    force: Annotated[Optional[bool], "Force removal even if other packages depend on it."] = None,
    query: Annotated[Optional[str], "Search query for search_packages."] = None,
    job_id: Annotated[
        Optional[str],
        "Job ID for status. Mutations retain identity for 24 hours in the accepting Editor session. After result eviction, status reports job_result_evicted.",
    ] = None,
    name: Annotated[Optional[str], "Registry name for add_registry/remove_registry."] = None,
    url: Annotated[Optional[str], "Registry URL for add_registry."] = None,
    scopes: Annotated[Optional[list[str]], "Registry scopes for add_registry."] = None,
    wait_timeout: Annotated[int, "Optional initial job observation, 0..60 seconds."] = 0,
) -> dict[str, Any]:
    from services.job_completion import prepare_wait, complete_job

    observation_target = await prepare_wait(ctx, wait_timeout)
    action_lower = action.lower()
    if any(_has_source_credentials(value) for value in (package, url, query) if value is not None):
        return {
            "success": False,
            "message": "Package sources must not contain credentials or unsupported URL queries. Use external Git/UPM authentication.",
        }
    if action_lower not in ALL_ACTIONS:
        return {
            "success": False,
            "message": f"Unknown action '{action}'. Valid actions: {', '.join(ALL_ACTIONS)}",
        }

    if action_lower == "add_registry" and url is not None and not _is_valid_registry_url(url):
        return {
            "success": False,
            "message": "'url' must be an absolute HTTP or HTTPS registry URL with a valid host and port.",
        }

    params_dict: dict[str, Any] = {"action": action_lower}
    param_map = {
        "package": package,
        "force": force,
        "query": query,
        "job_id": job_id,
        "name": name,
        "url": url,
        "scopes": scopes,
    }
    for key, val in param_map.items():
        if val is not None:
            params_dict[key] = val

    from models.unity_response import job_request_error

    if problem := job_request_error("manage_packages", action_lower, params_dict):
        return {"success": False, "message": problem}
    owned_id = attach_package_job_id(params_dict)
    unity_instance = await get_unity_instance_from_context(ctx)
    response = await _send_packages_command(unity_instance, params_dict)
    if owned_id and response.get("success") is False:
        return recover_package_response(response, owned_id, unity_instance)
    from models.unity_response import checked_job_receipt

    response = checked_job_receipt("manage_packages", params_dict, response)
    if response.get("success") is not True:
        return response
    return await complete_job(ctx, observation_target, "package", response, wait_timeout)

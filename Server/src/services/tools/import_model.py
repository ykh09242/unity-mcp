"""
Defines the import_model tool for importing 3D models from the Sketchfab
marketplace into Unity.

Thin pass-through: this tool carries NO API keys and NO file bytes. The C# side
reads the user's Sketchfab token from the OS secure store, performs the search /
download, and imports the model into the Unity project.
"""

from typing import Annotated, Any, Literal

from fastmcp import Context
from mcp.types import ToolAnnotations

from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
from services.tools.import_model_file import _normalize_archive_model_path
from transport.unity_transport import send_with_unity_instance
from transport.legacy.unity_connection import async_send_command_with_retry


@mcp_for_unity_tool(
    group="asset_gen",
    description=(
        "Import 3D models from the Sketchfab marketplace into the Unity project. "
        "Bring-your-own-key: the Sketchfab token lives in the editor's secure store and "
        "never crosses the bridge.\n\n"
        "ACTIONS:\n"
        "- search: Search Sketchfab. Params: query, categories, downloadable, count, "
        "cursor -> results with model uids.\n"
        "- preview: Fetch model metadata (name, thumbnail URLs, license, vertex/face counts) "
        "for a uid before import.\n"
        "- import: Download + import a model by uid. Returns { job_id } immediately; poll "
        "with the status action. Params: uid, target_size, name, output_folder, archive_model_path. "
        "archive_model_path selects an exact case-sensitive relative ZIP entry; omission prefers FBX/OBJ "
        "then GLB/glTF with ordinal path ordering. At most 1024 model candidates, 512 UTF-8 bytes per "
        "path and 32 segments. Status archive_selection reports candidates, chosen paths and extraction "
        "state; failed selection/import retains evidence and never falls back to another model. "
        "target_size applies only when Auto-Normalize Imported Models is enabled; finite zero or negative values preserve imported scale. Successful normalization of a model without ModelImporter may return a prefab variant while retaining its source model.\n"
        "- status: Poll an async import job by job_id for state, progress_detail, asset_path, recovery_state "
        "and recovery_code. On checkpoint_write_failed, retry cancel with the same job_id before restarting Unity.\n"
        "- cancel: Cancel an in-flight import by job_id.\n"
        "- list_providers: List configured marketplace providers (no key values)."
    ),
    annotations=ToolAnnotations(
        title="Import Model",
        destructiveHint=False,
    ),
)
async def import_model(
    ctx: Context,
    action: Annotated[
        Literal["search", "preview", "import", "status", "cancel", "list_providers"],
        "Action to perform.",
    ],
    query: Annotated[str, "Search query for the search action."] | None = None,
    categories: Annotated[str, "Filter search by category."] | None = None,
    downloadable: Annotated[bool, "Restrict search to downloadable models."] | None = None,
    count: Annotated[int, "Maximum number of search results."] | None = None,
    cursor: Annotated[str, "Pagination cursor for search."] | None = None,
    uid: Annotated[str, "Sketchfab model uid for preview/import."] | None = None,
    target_size: Annotated[
        float,
        "Largest default-pose mesh-bounds dimension in meters when Auto-Normalize Imported Models is enabled; "
        "finite zero/negative values preserve scale. Omitted defaults to 1. Normalized glTF may return a prefab variant.",
    ]
    | None = None,
    name: Annotated[str, "Base name for the imported asset."] | None = None,
    output_folder: Annotated[str, "Destination folder under Assets/ for the import."] | None = None,
    job_id: Annotated[str, "Job id for status/cancel."] | None = None,
    archive_model_path: Annotated[
        str,
        "Import only: exact case-sensitive relative ZIP model entry. Omit for deterministic FBX/OBJ-first "
        "selection; no basename search or fallback. At most 512 UTF-8 bytes and 32 segments.",
    ]
    | None = None,
) -> dict[str, Any]:
    if action.lower() == "import":
        try:
            archive_model_path = _normalize_archive_model_path(archive_model_path)
        except ValueError as error:
            return {
                "success": False,
                "error": str(error),
                "data": {"model_import_error_code": "archive_model_path_invalid"},
            }
    unity_instance = await get_unity_instance_from_context(ctx)

    params_dict = {
        "action": action.lower(),
        "query": query,
        "categories": categories,
        "downloadable": downloadable,
        "count": count,
        "cursor": cursor,
        "uid": uid,
        "targetSize": target_size,
        "name": name,
        "outputFolder": output_folder,
        "jobId": job_id,
        "archiveModelPath": archive_model_path if action.lower() == "import" else None,
    }

    # Remove None values
    params_dict = {k: v for k, v in params_dict.items() if v is not None}

    result = await send_with_unity_instance(
        async_send_command_with_retry,
        unity_instance,
        "import_model",
        params_dict,
    )

    return result if isinstance(result, dict) else {"success": False, "message": str(result)}

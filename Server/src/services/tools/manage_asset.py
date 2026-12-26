"""
Defines the manage_asset tool for interacting with Unity assets.
"""

import asyncio
import json
import logging
import math
import re
import unicodedata
from typing import Annotated, Any, Literal, get_args

from fastmcp import Context
from mcp.types import ToolAnnotations
from pydantic import BaseModel, ConfigDict, Field, StrictStr, ValidationError

from services.declared_action_contracts import ASSET_REFERENCE_WIRE, ASSET_SEARCH_WIRE
from services.registry.capability_adapter import capability_command
from services.registry.action_contracts import used_by_actions
from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
from services.tools.utils import parse_json_payload, coerce_int, normalize_properties
from transport.unity_transport import send_with_unity_instance
from transport.legacy.unity_connection import async_send_command_with_retry
from services.tools.preflight import RefreshIfDirty, preflight
from services.tools.pagination import validate_page, page_integer
from services.tools.reference_diagnostics import (
    ASSET_REFERENCE_ACTIONS,
    reference_page,
    reference_path,
)

logger = logging.getLogger("mcp-for-unity-server")


async def _send_asset(ctx, instance, params, *, await_graph_seconds=None, **kwargs):
    from services.reference_graph.mutation_tracking import (
        prepare_duplicate,
        target_paths,
        tracked_mutation,
    )

    params, preparation_error = await prepare_duplicate(ctx, instance, params)
    if target_paths("manage_asset", params):
        kwargs["retry_on_reload"] = False
    return await tracked_mutation(
        ctx,
        instance,
        "manage_asset",
        params,
        lambda: send_with_unity_instance(
            async_send_command_with_retry,
            instance,
            capability_command("manage_asset"),
            params,
            **kwargs,
        ),
        preparation_error=preparation_error,
        await_graph_seconds=await_graph_seconds,
    )


class AssetLabelTarget(BaseModel):
    """One closed label target; mutation revisions are checked by action admission."""

    model_config = ConfigDict(extra="forbid", frozen=True, strict=True)
    path: StrictStr
    revision: StrictStr | None = None


def asset_label_params(
    action: str,
    path: str | None = None,
    labels: list[str] | None = None,
    label_targets: list[AssetLabelTarget | dict[str, Any]] | None = None,
    label_revision: str | None = None,
) -> dict[str, Any]:
    """Admit label inputs before context, preflight, confirmation or transport I/O.

    Shared with the CLI so its JSON options have the same intrinsic limits. Native
    resolution, editability and revision observations remain authoritative.
    """
    mutation = action != "get_labels"
    if action not in {"get_labels", "set_labels", "add_labels", "remove_labels"}:
        raise ValueError("Unknown label action.")
    params = {"action": action}
    if label_targets is not None:
        if path is not None or label_revision is not None:
            raise ValueError("Use either path/revision or label_targets.")
        if type(label_targets) is not list or not 1 <= len(label_targets) <= 1024:
            raise ValueError("label_targets must contain 1-1024 closed target rows.")
        try:
            rows = [AssetLabelTarget.model_validate(row) for row in label_targets]
        except ValidationError as exc:
            raise ValueError(
                "Each target requires a string path and only an optional revision."
            ) from exc
        if not mutation and any("revision" in row.model_fields_set for row in rows):
            raise ValueError("get_labels does not accept revisions.")
        params["labelTargets"] = [row.model_dump(exclude_unset=True) for row in rows]
    else:
        if type(path) is not str or (
            label_revision is not None and type(label_revision) is not str
        ):
            raise ValueError("A single target requires a string path and optional string revision.")
        rows = [AssetLabelTarget(path=path, revision=label_revision)]
        params["path"] = path
        if mutation:
            params["labelRevision"] = label_revision
        elif label_revision is not None:
            raise ValueError("get_labels does not accept a revision.")
    paths = [row.path for row in rows]
    if any(
        not value or value != value.strip() or any(unicodedata.category(c) == "Cc" for c in value)
        for value in paths
    ):
        raise ValueError(
            "Target paths must be nonempty strings without edge whitespace or controls."
        )
    if len(set(paths)) != len(paths):
        raise ValueError("Duplicate target paths are not allowed.")
    try:
        if sum(len(value.encode("utf-8")) for value in paths) > 1024 * 1024:
            raise ValueError("Target paths exceed 1 MiB.")
        if mutation:
            if any(
                row.revision is None
                or re.fullmatch(r"mcp-al-v1_[0-9a-f]{32}_[0-9a-f]{64}_[0-9a-f]{64}", row.revision)
                is None
                for row in rows
            ):
                raise ValueError("Each mutation requires an observed label revision.")
            if (
                type(labels) is not list
                or len(labels) > 1024
                or any(type(value) is not str for value in labels)
            ):
                raise ValueError("labels must be an array of at most 1024 strings.")
            if any(
                not value
                or value != value.strip()
                or any(unicodedata.category(c) == "Cc" for c in value)
                or len(value.encode("utf-16-le")) // 2 > 256
                for value in labels
            ):
                raise ValueError(
                    "Labels require 1-256 UTF-16 units, no controls or edge whitespace."
                )
            if sum(len(value.encode("utf-8")) for value in labels) > 256 * 1024:
                raise ValueError("Requested labels exceed 256 KiB.")
            params["labels"] = labels
        elif labels is not None:
            raise ValueError("get_labels does not accept labels.")
    except UnicodeError as exc:
        raise ValueError("Paths and labels must be valid Unicode.") from exc
    return params


AssetRefreshAction = Literal[
    "import",
    "create",
    "modify",
    "delete",
    "duplicate",
    "move",
    "rename",
    "search",
    "get_info",
    "create_folder",
    "get_components",
]


@mcp_for_unity_tool(
    group="legacy",
    description=(
        "Performs asset operations (import, create, modify, delete, etc.) in Unity. "
        "Read-only get_dependencies/get_reverse_references/preview_move/preview_delete use bounded "
        "AssetDatabase references, explicit scan_root, work/assets budgets and pages up to 100. "
        "reference_snapshot retains scalar pages; reference_cursor reuses them until expiry/import changes. "
        "reference_revision rechecks observations and optionally guards move/delete using matching scan options. "
        "String/custom-loader/Addressables references are not comprehensively discovered. "
        "Read-only list_asset_bundles/get_bundle_assets/get_bundle_dependencies inspect AssetDatabase "
        "assignments, not built bundle files; use bundle_name and pages of at most 100.\n\n"
        'Tip (payload safety): for `action="search"`, prefer paging (`page_size`, `page_number`) and keep '
        "`generate_preview=false` (previews can add large base64 blobs). "
        "Opt-in metadata_only search avoids explicit object/preview loads and returns a short-lived "
        "search_snapshot for reusable pages; keep query, scope, date and page_size unchanged."
        " Label actions get/set/add/remove support 1-1024 targets; mutations require observed revisions, "
        "are sequential rather than atomic, and never automatically retry an uncertain write."
    ),
    annotations=ToolAnnotations(
        title="Manage Asset",
        destructiveHint=True,
    ),
)
async def manage_asset(
    ctx: Context,
    action: Annotated[
        Literal[
            AssetRefreshAction,
            "list_asset_bundles",
            "get_bundle_assets",
            "get_bundle_dependencies",
            "get_dependencies",
            "get_reverse_references",
            "preview_move",
            "preview_delete",
            "get_labels",
            "set_labels",
            "add_labels",
            "remove_labels",
        ],
        "Perform CRUD operations on assets.",
    ],
    path: Annotated[
        str,
        "Asset path required for asset operations; search defaults to Assets. "
        "Ignored for bundle assignment inspection.",
    ]
    | None = None,
    asset_type: Annotated[
        str,
        "Asset type (e.g., 'Material', 'Folder') - required for 'create'. Note: For ScriptableObjects, use manage_scriptable_object.",
    ]
    | None = None,
    properties: Annotated[
        dict[str, Any] | str,
        "Dictionary of properties for 'create'/'modify'. Keys are property names, values are property values.",
    ]
    | None = None,
    destination: Annotated[str, "Target path for 'duplicate'/'move'."] | None = None,
    generate_preview: Annotated[
        bool,
        "Generate previews up to 256 pixels per edge and 256 KiB PNG each; "
        "search allows at most 32 results and 4 MiB aggregate base64.",
    ] = False,
    search_pattern: Annotated[
        str,
        "Search pattern (e.g., '*.prefab' or AssetDatabase filters like 't:MonoScript'). "
        "Recommended: put queries like 't:MonoScript' here and set path='Assets'.",
    ]
    | None = None,
    filter_type: Annotated[str, "Filter type for search"] | None = None,
    filter_date_after: Annotated[str, "Date after which to filter"] | None = None,
    page_size: Annotated[
        int | str,
        "Page size: search 1-1000 (default 50), previews 1-32 (default 32), "
        "bundle inspection 1-100 (default 50).",
    ]
    | None = None,
    page_number: Annotated[int | str, "Page number for pagination (1-based)."] | None = None,
    bundle_name: Annotated[str, "Registered bundle assignment name for get_bundle_* actions."]
    | None = None,
    recursive: Annotated[bool, "Include indirect bundle dependencies (default false)."] = False,
    metadata_only: Annotated[
        bool,
        Field(strict=True),
        "Search only: return metadata with instanceID=0. Snapshots expire after 1800 seconds from creation and may be invalidated or evicted earlier. "
        "No explicit object or preview loads. Default false preserves legacy behavior.",
    ] = False,
    search_snapshot: Annotated[
        str,
        "Search only: opaque token from metadata_only=true; repeat the effective query and page_size.",
    ]
    | None = None,
    labels: Annotated[
        list[StrictStr], Field(max_length=1024), "Exact labels; set replaces, empty set clears."
    ]
    | None = None,
    label_targets: Annotated[
        list[AssetLabelTarget],
        Field(min_length=1, max_length=1024),
        "Common-operation batch; each mutation row requires revision.",
    ]
    | None = None,
    label_revision: Annotated[
        StrictStr, "Opaque revision from get_labels for a single-target mutation."
    ]
    | None = None,
    scan_root: Annotated[str, "Reference actions: candidate/dependency folder (Assets by default)."]
    | None = None,
    max_assets: Annotated[
        int | str,
        "Reference actions: 1-250000; default 1024. Reverse scans count distinct eligible files, excluding folders/duplicates; forward scans count visited assets including the source.",
    ]
    | None = None,
    max_work: Annotated[
        int | str, "Reference actions: at most 1-4000000 node/edge work units; default 10000."
    ]
    | None = None,
    reference_snapshot: Annotated[
        bool,
        Field(strict=True),
        "Reference reads/previews only: retain captured scalar pages for ten minutes idle.",
    ]
    | None = None,
    reference_cursor: Annotated[
        StrictStr,
        "Reference reads/previews only: continue a captured observation with identical scan options. Imported changes invalidate it.",
    ]
    | None = None,
    reference_revision: Annotated[
        str,
        "Recheck the same bounded read/preview or guard move/delete immediately before mutation.",
    ]
    | None = None,
    await_graph_seconds: Annotated[
        float | None,
        "Asset writes only: wait 0..30 seconds for the existing active graph receipt and first diff page; never activates a graph.",
    ] = None,
    include_dependencies: Annotated[
        bool,
        "get_bundle_assets only: include the first bounded dependency page without building bundles.",
    ] = False,
    refresh_if_dirty: Annotated[
        RefreshIfDirty, used_by_actions(*get_args(AssetRefreshAction))
    ] = True,
) -> dict[str, Any]:
    if type(refresh_if_dirty) is not bool:
        return {"success": False, "message": "refresh_if_dirty must be a boolean."}
    action_l = (action or "").lower()
    if action_l == "delete" and any(
        option is not None
        for option in (search_pattern, filter_type, filter_date_after, asset_type)
    ):
        return {
            "success": False,
            "message": "delete acts on the exact path and does not apply search filters or asset_type.",
        }
    if await_graph_seconds is not None and (
        isinstance(await_graph_seconds, bool)
        or not isinstance(await_graph_seconds, (int, float))
        or not math.isfinite(await_graph_seconds)
        or not 0 <= await_graph_seconds <= 30
        or action_l
        not in {
            "create",
            "create_folder",
            "modify",
            "move",
            "rename",
            "delete",
            "duplicate",
            "set_labels",
            "add_labels",
            "remove_labels",
        }
    ):
        return {
            "success": False,
            "message": "await_graph_seconds requires an asset write and a finite value from 0 to 30.",
        }
    if (
        not isinstance(include_dependencies, bool)
        or include_dependencies
        and action_l != "get_bundle_assets"
    ):
        return {
            "success": False,
            "message": "include_dependencies is only available for get_bundle_assets.",
        }
    guarded_mutation = action_l in {"move", "delete"} and reference_revision is not None
    if action_l in ASSET_REFERENCE_ACTIONS or guarded_mutation:
        try:
            if (
                any(
                    value is not None
                    for value in (
                        asset_type,
                        properties,
                        search_pattern,
                        filter_type,
                        filter_date_after,
                        bundle_name,
                        search_snapshot,
                        labels,
                        label_targets,
                        label_revision,
                    )
                )
                or generate_preview is not False
                or metadata_only is not False
            ):
                raise ValueError(
                    "Reference diagnostics do not accept mutation/search/label options."
                )
            if type(recursive) is not bool:
                raise ValueError("recursive must be a boolean.")
            if guarded_mutation and (
                reference_snapshot is not None or reference_cursor is not None
            ):
                raise ValueError("Guarded mutations require live checks without snapshot options.")
            params = reference_page(
                page_size,
                page_number,
                max_work,
                reference_revision,
                reference_snapshot=reference_snapshot,
                reference_cursor=reference_cursor,
            )
            params["action"] = action_l
            params[ASSET_REFERENCE_WIRE["path"]] = reference_path(path, "path")
            params[ASSET_REFERENCE_WIRE["scan_root"]] = reference_path(
                "Assets" if scan_root is None else scan_root, "scan_root", root=True
            )
            params[ASSET_REFERENCE_WIRE["recursive"]] = recursive
            params[ASSET_REFERENCE_WIRE["max_assets"]] = page_integer(
                max_assets, 1024, 1, 250000, "max_assets"
            )
            if action_l in {"preview_move", "move"}:
                params[ASSET_REFERENCE_WIRE["destination"]] = reference_path(
                    destination, "destination"
                )
            elif destination is not None:
                raise ValueError(
                    "Only move/preview_move accepts destination for reference diagnostics."
                )
        except (ValueError, TypeError) as exc:
            return {
                "success": False,
                "code": "invalid_reference_diagnostics",
                "message": str(exc)[:512],
            }
        instance = await get_unity_instance_from_context(ctx)
        gate = await preflight(ctx, wait_for_no_compile=True, refresh_if_dirty=False)
        if gate is not None:
            return gate.model_dump()
        result = await _send_asset(
            ctx,
            instance,
            params,
            loop=asyncio.get_running_loop(),
            retry_on_reload=not guarded_mutation,
            await_graph_seconds=await_graph_seconds,
        )
        return result if isinstance(result, dict) else {"success": False, "message": str(result)}
    if any(
        value is not None
        for value in (
            scan_root,
            max_assets,
            max_work,
            reference_revision,
            reference_snapshot,
            reference_cursor,
        )
    ):
        return {
            "success": False,
            "code": "invalid_reference_diagnostics",
            "message": "Reference options require a reference action or move/delete with reference_revision.",
        }
    label_action = action_l in {"get_labels", "set_labels", "add_labels", "remove_labels"}
    if label_action:
        try:
            if (
                any(
                    value is not None
                    for value in (
                        asset_type,
                        properties,
                        destination,
                        search_pattern,
                        filter_type,
                        filter_date_after,
                        page_size,
                        page_number,
                        bundle_name,
                        search_snapshot,
                    )
                )
                or generate_preview is not False
                or recursive is not False
                or metadata_only is not False
            ):
                raise ValueError("Label actions do not accept other asset options.")
            params = asset_label_params(action_l, path, labels, label_targets, label_revision)
        except (ValueError, TypeError) as exc:
            return {"success": False, "code": "invalid_asset_labels", "message": str(exc)[:512]}
        instance = await get_unity_instance_from_context(ctx)
        gate = await preflight(ctx, wait_for_no_compile=True, refresh_if_dirty=False)
        if gate is not None:
            return gate.model_dump()
        result = await _send_asset(
            ctx,
            instance,
            params,
            loop=asyncio.get_running_loop(),
            retry_on_reload=action_l == "get_labels",
            await_graph_seconds=await_graph_seconds,
        )
        return result if isinstance(result, dict) else {"success": False, "message": str(result)}
    if any(value is not None for value in (labels, label_targets, label_revision)):
        return {
            "success": False,
            "code": "invalid_asset_labels",
            "message": "Label options require a label action.",
        }
    if type(metadata_only) is not bool:
        return {
            "success": False,
            "code": "invalid_metadata_search",
            "message": "metadata_only must be a boolean.",
        }
    if (metadata_only or search_snapshot is not None) and action_l != "search":
        return {
            "success": False,
            "code": "invalid_metadata_search",
            "message": "Snapshot options require action='search'.",
        }
    if search_snapshot is not None and (
        not metadata_only
        or not isinstance(search_snapshot, str)
        or len(search_snapshot) != 75
        or re.fullmatch(r"mcp-as-v1_[0-9a-f]{32}_[0-9a-f]{32}", search_snapshot) is None
    ):
        return {
            "success": False,
            "code": "invalid_search_snapshot",
            "message": "A valid search_snapshot requires metadata_only=true.",
        }
    if metadata_only and generate_preview:
        return {
            "success": False,
            "code": "invalid_metadata_search",
            "message": "Metadata search does not generate previews.",
        }
    bundle_inspection = action_l in {
        "list_asset_bundles",
        "get_bundle_assets",
        "get_bundle_dependencies",
    }
    if not bundle_inspection and action_l not in get_args(AssetRefreshAction):
        return {"success": False, "message": f"Unknown asset action: '{action}'."}
    if action_l != "search" and not bundle_inspection and not path:
        return {"success": False, "message": f"Action '{action}' requires parameter 'path'."}
    if action_l == "search" and path is None:
        path = "Assets"
    if action_l == "create" and not asset_type:
        return {"success": False, "message": "Action 'create' requires parameter 'asset_type'."}
    if action_l == "create" and asset_type.lower() not in {"folder", "material", "physicsmaterial"}:
        return {
            "success": False,
            "message": f"Creating asset type '{asset_type}' is not supported. Supported: Folder, Material, PhysicsMaterial.",
        }
    if action_l in {"move", "rename"} and not destination:
        return {"success": False, "message": f"Action '{action}' requires parameter 'destination'."}
    if action_l in {"get_bundle_assets", "get_bundle_dependencies"} and (
        not bundle_name or not bundle_name.strip() or len(bundle_name) > 512
    ):
        return {
            "success": False,
            "message": "A registered bundle_name of 1-512 characters is required.",
        }

    try:
        page_size = coerce_int(page_size)
    except ValueError as exc:
        return {"success": False, "message": f"Invalid 'page_size': {exc}"}
    try:
        page_number = coerce_int(page_number)
    except ValueError as exc:
        return {"success": False, "message": f"Invalid 'page_number': {exc}"}

    if bundle_inspection:
        try:
            page_size = page_integer(page_size, 50, 1, 100, "page_size")
            page_number = page_integer(page_number, 1, 1, 2_147_483_647, "page_number")
        except ValueError as exc:
            return {"success": False, "message": str(exc)}
    elif action_l == "search":
        try:
            page_size, page_number = validate_page(page_size, page_number, preview=generate_preview)
        except ValueError as exc:
            return {"success": False, "message": str(exc)}

    # --- Normalize properties using robust module-level helper ---
    properties, parse_error = normalize_properties(properties)
    if parse_error:
        logger.error("manage_asset: invalid properties")
        return {"success": False, "message": parse_error}
    if action_l == "modify" and properties is None:
        return {"success": False, "message": "Action 'modify' requires parameter 'properties'."}

    # --- Payload-safe normalization for common LLM mistakes (search) ---
    # Unity's C# handler treats `path` as a folder scope. If a model mistakenly puts a query like
    # "t:MonoScript" into `path`, Unity will consider it an invalid folder and fall back to searching
    # the entire project, which is token-heavy. Normalize such cases into search_pattern + Assets scope.
    if action_l == "search":
        try:
            raw_path = (path or "").strip()
        except (AttributeError, TypeError):
            # Handle case where path is not a string despite type annotation
            raw_path = ""

        # If the caller put an AssetDatabase query into `path`, treat it as `search_pattern`.
        if (not search_pattern) and raw_path.startswith("t:"):
            search_pattern = raw_path
            path = "Assets"
            logger.info(
                "manage_asset(search): normalized query from `path` into `search_pattern` and set path='Assets'"
            )

        # If the caller used `asset_type` to mean a search filter, map it to filter_type.
        # (In Unity, filterType becomes `t:<filterType>`.)
        if filter_type and asset_type and asset_type != filter_type:
            return {
                "success": False,
                "message": "search filters by filter_type; asset_type is only its alias. "
                "Supply one of them, or the same value for both.",
            }
        if (not filter_type) and asset_type and isinstance(asset_type, str):
            filter_type = asset_type
            logger.info(
                "manage_asset(search): mapped `asset_type` into `filter_type` for safer server-side filtering"
            )

    # Prepare parameters for the C# handler
    params_dict = {
        "action": action.lower(),
        ASSET_REFERENCE_WIRE["path"]: path,
        "assetType": asset_type,
        "properties": properties,
        ASSET_REFERENCE_WIRE["destination"]: destination,
        "generatePreview": generate_preview,
        ASSET_SEARCH_WIRE["search_pattern"]: search_pattern,
        ASSET_SEARCH_WIRE["filter_type"]: filter_type,
        "filterDateAfter": filter_date_after,
        ASSET_REFERENCE_WIRE["page_size"]: page_size,
        ASSET_REFERENCE_WIRE["page_number"]: page_number,
    }

    # Remove None values to avoid sending unnecessary nulls
    params_dict = {k: v for k, v in params_dict.items() if v is not None}
    if metadata_only:
        params_dict["action"] = "search_metadata_v1"
        if search_snapshot is not None:
            params_dict["searchSnapshot"] = search_snapshot
    if bundle_inspection:
        if bundle_name is not None:
            params_dict["bundleName"] = bundle_name
        if action_l == "get_bundle_dependencies":
            params_dict["recursive"] = recursive

    unity_instance = await get_unity_instance_from_context(ctx)
    if not bundle_inspection:
        gate = await preflight(ctx, wait_for_no_compile=True, refresh_if_dirty=refresh_if_dirty)
        if gate is not None:
            return gate.model_dump()

    # Get the current asyncio event loop
    loop = asyncio.get_running_loop()

    # Use centralized async retry helper with instance routing
    result = await _send_asset(
        ctx,
        unity_instance,
        params_dict,
        loop=loop,
        await_graph_seconds=await_graph_seconds,
    )
    if include_dependencies and isinstance(result, dict) and result.get("success"):
        original = result
        try:
            dependency_result = await _send_asset(
                ctx,
                unity_instance,
                {
                    "action": "get_bundle_dependencies",
                    "bundleName": bundle_name,
                    "recursive": recursive,
                    "pageSize": page_size,
                    "pageNumber": 1,
                },
            )
            result = {
                **original,
                "data": {
                    **(original.get("data") or {}),
                    "dependency_projection": dependency_result,
                },
            }
        except Exception as error:
            result = {
                **original,
                "data": {
                    **(original.get("data") or {}),
                    "dependency_projection": {
                        "success": False,
                        "state": "unavailable",
                        "reason": type(error).__name__,
                    },
                },
            }
    # Return the result obtained from Unity
    return result if isinstance(result, dict) else {"success": False, "message": str(result)}

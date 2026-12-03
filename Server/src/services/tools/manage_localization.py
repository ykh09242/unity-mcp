"""Bounded Localization table diagnostics and explicit existing-key corrections."""

import re
from typing import Annotated, Literal

from fastmcp import Context
from mcp.types import ToolAnnotations
from pydantic import Field, JsonValue, StrictBool, StrictStr

from models import MCPResponse
from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
from services.tools.refresh_unity import send_mutation
from transport.legacy.unity_connection import async_send_command_with_retry
from transport.unity_transport import send_with_unity_instance

AssetPath = Annotated[StrictStr, Field(min_length=8, max_length=512)]
PathList = Annotated[list[AssetPath], Field(min_length=1, max_length=256)]


def _asset_path(value: str) -> bool:
    return (
        value.startswith("Assets/")
        and "\\" not in value
        and not any(part in ("", ".", "..") for part in value.split("/"))
        and not any(ord(char) < 32 or char == ":" for char in value)
    )


@mcp_for_unity_tool(
    group="core",
    description=(
        "Inspect optional Unity Localization locale/table identities, shared keys, missing translations, "
        "static Smart String selectors and asset GUID references. No runtime formatting, loading or locale activation. "
        "inspect requires 1..256 explicit table_paths. For one large table, supply limit (1..4096) or offset. "
        "Each page covers shared keys in serialized order and then orphan entries by ID, with findings for those positions. "
        "Pages fit 1 MiB. Continue with data.next_offset and expected_revision=data.revision until next_offset is null. "
        "argument_names is the caller's available root-selector inventory, "
        "not proof of custom formatter or runtime variable behavior. list_locales/list_tables use optional exact paths "
        "or bounded Assets discovery. set_string_entry uses key_id for shared keys or key_name for early "
        "name-only tables. capabilities reports the native identity, Smart String support and fallback limit. "
        "Omit is_smart to preserve it. set_fallbacks replaces explicit fallbacks, refusing cycles. "
        "String/fallback writes require the inspected asset revision. For modern asset tables, preview_asset_entry "
        "binds a key, main/subasset, Addressables settings and existing group. Pass its data.revision to "
        "set_asset_entry. This adds the locale label and any needed registration/type metadata, preserves prior "
        "registrations and labels, and saves affected assets. External process races are not excluded."
    ),
    annotations=ToolAnnotations(title="Manage Localization", destructiveHint=True),
)
async def manage_localization(
    ctx: Context,
    action: Annotated[
        Literal[
            "capabilities",
            "list_locales",
            "list_tables",
            "inspect",
            "set_string_entry",
            "preview_asset_entry",
            "set_asset_entry",
            "set_fallbacks",
        ],
        "Explicit read or correction action.",
    ],
    paths: Annotated[PathList | None, "Optional exact asset paths for discovery."] = None,
    table_paths: Annotated[PathList | None, "Explicit tables to inspect, at most 256."] = None,
    table_path: Annotated[AssetPath | None, "Exact table asset for correction."] = None,
    locale_path: Annotated[AssetPath | None, "Exact Locale asset for fallback correction."] = None,
    key_id: Annotated[
        StrictStr | None, "Existing positive Int64 shared key ID as a decimal string."
    ] = None,
    value: Annotated[
        StrictStr | None,
        Field(max_length=65536),
        "New string value, including an explicit empty value.",
    ] = None,
    is_smart: Annotated[StrictBool | None, "Explicit Smart String flag; omit to preserve."] = None,
    asset_path: Annotated[AssetPath | None, "Exact persistent localized asset path."] = None,
    argument_names: Annotated[
        list[Annotated[StrictStr, Field(min_length=1, max_length=128)]] | None,
        Field(max_length=128),
        "Available root selectors for static smart diagnostics.",
    ] = None,
    fallback_locale_paths: Annotated[
        list[AssetPath] | None,
        Field(max_length=32),
        "Ordered fallbacks; explicit empty list clears fallback metadata only.",
    ] = None,
    expected_revision: Annotated[
        StrictStr | None,
        Field(pattern="^[0-9a-f]{64}$"),
        "Asset revision for correction, or data.revision for an inspection page.",
    ] = None,
    offset: Annotated[int | None, Field(strict=True, ge=0, le=200000), "Page offset."] = None,
    limit: Annotated[
        int | None,
        Field(strict=True, ge=1, le=4096),
        "Page size, 1..100 for discovery or 1..4096 for one-table inspection. Default 50 in paged mode.",
    ] = None,
    key_name: Annotated[
        StrictStr | None, Field(max_length=65536), "Exact existing key in a name-only string table."
    ] = None,
    settings_path: Annotated[AssetPath | None, "Active Addressables settings asset."] = None,
    group_guid: Annotated[
        StrictStr | None, Field(pattern="^[a-f0-9]{32}$"), "Existing destination group GUID."
    ] = None,
    subasset_local_id: Annotated[
        StrictStr | None,
        Field(pattern=r"^-?[1-9][0-9]{0,18}$"),
        "Exact signed local file ID for a uniquely named subasset; omit for the main asset.",
    ] = None,
) -> dict[str, JsonValue]:
    """Validate corrections before dispatching to the selected Editor."""
    fields = {
        "paths": paths,
        "table_paths": table_paths,
        "table_path": table_path,
        "locale_path": locale_path,
        "key_id": key_id,
        "key_name": key_name,
        "value": value,
        "is_smart": is_smart,
        "asset_path": asset_path,
        "settings_path": settings_path,
        "group_guid": group_guid,
        "subasset_local_id": subasset_local_id,
        "argument_names": argument_names,
        "fallback_locale_paths": fallback_locale_paths,
        "expected_revision": expected_revision,
        "offset": offset,
        "limit": limit,
    }
    asset_fields = {
        "table_path",
        "key_id",
        "asset_path",
        "settings_path",
        "group_guid",
        "subasset_local_id",
    }
    allowed = {
        "capabilities": set(),
        "list_locales": {"paths", "offset", "limit"},
        "list_tables": {"paths", "offset", "limit"},
        "inspect": {"table_paths", "argument_names", "offset", "limit", "expected_revision"},
        "set_string_entry": {
            "table_path",
            "key_id",
            "key_name",
            "value",
            "is_smart",
            "expected_revision",
        },
        "preview_asset_entry": asset_fields,
        "set_asset_entry": asset_fields | {"expected_revision"},
        "set_fallbacks": {"locale_path", "fallback_locale_paths", "expected_revision"},
    }

    def failure(message: str) -> dict[str, JsonValue]:
        return {"success": False, "message": message}

    if action not in allowed or any(
        v is not None and k not in allowed[action] for k, v in fields.items()
    ):
        return failure("Unsupported action or fields for action.")
    for name in ("paths", "table_paths", "fallback_locale_paths"):
        items = fields[name]
        if items is not None and (
            len(set(items)) != len(items) or any(not _asset_path(p) for p in items)
        ):
            return failure("Asset paths must be unique canonical paths under Assets/.")
    for name in ("table_path", "locale_path", "asset_path", "settings_path"):
        if fields[name] is not None and not _asset_path(fields[name]):
            return failure("Asset paths must be canonical paths under Assets/.")
    if action == "inspect" and not table_paths:
        return failure("inspect requires explicit table_paths.")
    if action == "inspect" and any(v is not None for v in (offset, limit, expected_revision)):
        if len(table_paths) != 1:
            return failure("Paged inspect requires exactly one table path.")
        if offset and expected_revision is None:
            return failure("Continuation requires expected_revision from the first page.")
    if action in ("list_locales", "list_tables") and ((limit or 0) > 100 or (offset or 0) > 100000):
        return failure("Discovery requires limit <= 100 and offset <= 100000.")
    if action.startswith("set_") and not expected_revision:
        return failure("Corrections require expected_revision from inspection.")
    if action in ("set_string_entry", "preview_asset_entry", "set_asset_entry"):
        if not table_path or (key_id is None) == (key_name is None):
            return failure("Correction requires table_path and exactly one native key identity.")
        if key_id is not None and (
            not re.fullmatch(r"[1-9][0-9]{0,18}", key_id) or int(key_id) > 9223372036854775807
        ):
            return failure("Correction requires table_path and a positive Int64 key_id string.")
        if action == "set_string_entry" and value is None:
            return failure("set_string_entry requires value.")
        if action.endswith("asset_entry"):
            if not (asset_path and settings_path and group_guid):
                return failure("An asset entry requires asset_path, settings_path and group_guid.")
            if subasset_local_id is not None and not -(2**63) <= int(subasset_local_id) < 2**63:
                return failure("subasset_local_id must fit a signed Int64.")
    if action == "set_fallbacks" and (not locale_path or fallback_locale_paths is None):
        return failure("set_fallbacks requires locale_path and explicit fallback_locale_paths.")
    params: dict[str, JsonValue] = {"action": action}
    params.update({k: v for k, v in fields.items() if v is not None})
    selected = await get_unity_instance_from_context(ctx)
    if action.startswith("set_"):
        result = await send_mutation(ctx, selected, "manage_localization", params)
    else:
        result = await send_with_unity_instance(
            async_send_command_with_retry, selected, "manage_localization", params
        )
    if isinstance(result, MCPResponse):
        return result.model_dump(exclude_none=True)
    return result if isinstance(result, dict) else failure(str(result))

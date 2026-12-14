"""Bounded Addressables settings inspection, guarded edits and existing build-layout analysis."""

import re
from typing import Any, Annotated, Literal

from fastmcp import Context
from mcp.types import ToolAnnotations
from pydantic import StrictInt

from services.addressable_prefab import prefab_parameters
from services.addressable_snapshot import SNAPSHOT_ACTIONS, snapshot_owner
from services.declared_action_contracts import PREFAB_PAGING_DEFAULTS
from services.registry import mcp_for_unity_tool
from services.registry.action_contracts import (
    action_help,
    input_actions,
    required_for_actions,
    used_by_actions,
)
from services.tools import get_unity_instance_from_context
from transport.legacy.unity_connection import async_send_command_with_retry
from transport.unity_transport import send_with_unity_instance

PREFAB_ACTIONS = (
    "preview_prefab",
    "create_prefab",
    "register_prefab",
    "prefab_status",
    "cancel_prefab",
    "reconcile_prefab",
    "replan_prefab",
)
SETTINGS_AND_LAYOUT_ACTIONS = (
    "inspect",
    "preflight",
    "set_address",
    "move_entry",
    "set_profile_value",
    "preview_registration",
    "register_existing",
    "analyze_layout",
)
ALL_ACTIONS = ("capabilities",) + SETTINGS_AND_LAYOUT_ACTIONS + PREFAB_ACTIONS + SNAPSHOT_ACTIONS
_GUID = re.compile(r"[0-9a-f]{32}\Z")


def _path(value: Any, prefixes: tuple[str, ...]) -> bool:
    return (
        isinstance(value, str)
        and 1 <= len(value) <= 512
        and value.startswith(prefixes)
        and "\\" not in value
        and all(p not in ("", ".", "..") for p in value.split("/"))
    )


def _validate(action: str, args: dict[str, Any]) -> str | None:
    if action not in ALL_ACTIONS:
        return "Unknown Addressables action; content builds and remote deployment are not actions."
    allowed = {"action", "page_number", "page_size", "expected_revision"}
    if type(args["page_number"]) is not int or not 1 <= args["page_number"] <= 1000000:
        return "page_number must be a strict integer from1 through1000000."
    if type(args["page_size"]) is not int or not 1 <= args["page_size"] <= 100:
        return "page_size must be a strict integer from1 through100."
    layout = action == "analyze_layout"
    revision = args.get("expected_revision")
    prefix = "addr-layout1:" if layout else "addr1:"
    if revision is not None and (
        not isinstance(revision, str)
        or not re.fullmatch(re.escape(prefix) + r"[0-9a-f]{64}", revision)
    ):
        return "expected_revision has the wrong format or scope."
    registration = action in ("preview_registration", "register_existing")
    write = action.startswith("set_") or action in ("move_entry", "register_existing")
    if "include_preflight" in args:
        if not write or type(args["include_preflight"]) is not bool:
            return "include_preflight must be a boolean supplied only for metadata edits."
        allowed.add("include_preflight")
    if (write or args["page_number"] > 1) and revision is None:
        return "Writes and continuation pages require expected_revision."
    if layout:
        allowed.add("layout_path")
        if not _path(
            args.get("layout_path"),
            (
                "Library/com.unity.addressables/BuildReports/",
                "Library/com.unity.addressables/buildReports/",
                "Library/MCPForUnity/Addressables/",
            ),
        ) or not args["layout_path"].lower().endswith(".json"):
            return "layout_path must name an existing contained Addressables JSON report."
    else:
        allowed.add("settings_path")
        if not _path(args.get("settings_path"), ("Assets/",)) or not args[
            "settings_path"
        ].lower().endswith(".asset"):
            return "settings_path must name an existing project settings asset."
    if action in SNAPSHOT_ACTIONS:
        if args["page_number"] != 1 or (action == "close_snapshot" and args["page_size"] != 50):
            return "Use snapshot_offset for snapshot pages. Close accepts no paging options."
        if action != "open_snapshot":
            allowed.add("snapshot_id")
            handle = args.get("snapshot_id")
            if not isinstance(handle, str) or not _GUID.fullmatch(handle) or not revision:
                return "Snapshot reads and release require snapshot_id and expected_revision."
        if action == "read_snapshot":
            allowed.add("snapshot_offset")
            offset = args.get("snapshot_offset")
            if type(offset) is not int or not 0 <= offset <= 65536:
                return "snapshot_offset must be a strict integer from 0 through 65536."
    if action in ("inspect", "open_snapshot"):
        allowed.add("section")
        if args.get("section", "entries") not in ("entries", "groups", "profiles"):
            return "section must be entries, groups or profiles."
    if registration:
        allowed.add("asset_path")
        if not _path(args.get("asset_path"), ("Assets/",)):
            return "asset_path must be the exact existing Assets path of the supplied GUID."
    if registration or action in ("set_address", "move_entry"):
        allowed.add("entry_guid")
        if not isinstance(args.get("entry_guid"), str) or not _GUID.fullmatch(args["entry_guid"]):
            return "entry_guid must be a lowercase 32-character asset GUID."
    if action == "set_address" or (registration and "address" in args):
        allowed.add("address")
        if (
            not isinstance(args.get("address"), str)
            or not args["address"].strip()
            or len(args["address"]) > 512
            or ("[" in args["address"] and "]" in args["address"])
        ):
            return (
                "address must contain1..512 characters and cannot contain both bracket characters."
            )
    if (
        registration
        or action == "move_entry"
        or (
            action in ("inspect", "open_snapshot")
            and args.get("section", "entries") == "entries"
            and "group_guid" in args
        )
    ):
        allowed.add("group_guid")
        if not isinstance(args.get("group_guid"), str) or not _GUID.fullmatch(args["group_guid"]):
            return "group_guid must identify an existing group."
    if action == "set_profile_value":
        allowed |= {"profile_id", "variable_name", "value"}
        if not isinstance(args.get("profile_id"), str) or not _GUID.fullmatch(args["profile_id"]):
            return "profile_id must identify an existing profile."
        if (
            not isinstance(args.get("variable_name"), str)
            or not 1 <= len(args["variable_name"]) <= 128
        ):
            return "variable_name must contain1..128 characters."
        if not isinstance(args.get("value"), str) or len(args["value"]) > 2048:
            return "value must be a string of at most2048 characters."
    if set(args) - allowed:
        return "A supplied field does not apply to this Addressables action."
    return None


@mcp_for_unity_tool(
    group="core",
    description=(
        "Use capabilities without a settings asset for per-action provider availability. "
        "Inspect existing optional Addressables settings (groups, explicit entries and raw profiles), "
        "run bounded preflight for duplicate addresses/missing references/profile issues, or analyze "
        "an existing native build-layout report for duplicated content. Settings actions require compatible "
        "installed APIs and stored profile schema 1. Layout reports must declare their Addressables producer "
        "and match the installed serialized schema. Content Directory coverage is unsupported: reports "
        "whose native schema declares ContentDirectories require an empty array, and nonempty or malformed group ContentDirectoryName "
        "values are refused, including managed-reference data. Reads never create "
        "settings, evaluate arbitrary static profile properties or start content builds. "
        "Guarded set_address/move_entry/set_profile_value preserve existing GUIDs/labels. "
        "preview_registration and register_existing add an existing asset by exact asset_path, entry_guid and group_guid. "
        "The address defaults to asset_path. Apply against the preview revision. "
        "Supply explicit settings_path and exact expected_revision for edits/continuation pages. "
        "A receipt-protected prefab workflow previews copying a source prefab and registering its new GUID. "
        "Use the same operation_id for create_prefab, register_prefab, prefab_status or cancel_prefab. "
        "Inspect entries by group_guid to page membership when a large group omits entry_guids. "
        "For bulk reads, open_snapshot freezes one section for 30 minutes on the selected project. "
        "Use read_snapshot with the returned next_offset as snapshot_offset, then close_snapshot. "
        "Both need the same settings_path, snapshot_id and captured expected_revision. "
        "Use live inspect for current state. Frozen pages cannot authorize writes. "
        "Up to 1,024 groups, 65,536 explicit entries, 16 Mi characters, 64 MiB snapshot, 32 profiles, "
        "64 variables. Full preflight scans up to 256 entries. Pages hold up to 100 rows or 256 KiB. "
        "Native layout files are bounded to16MiB. " + action_help("manage_addressables")
    ),
    annotations=ToolAnnotations(
        title="Manage Addressables", destructiveHint=True, readOnlyHint=False
    ),
)
async def manage_addressables(
    ctx: Context,
    action: Annotated[str, Literal[*ALL_ACTIONS], "Addressables action."],
    settings_path: Annotated[str | None, required_for_actions(*SNAPSHOT_ACTIONS)] = None,
    section: Annotated[str | None, used_by_actions("inspect", "open_snapshot")] = None,
    page_number: StrictInt = PREFAB_PAGING_DEFAULTS["page_number"],
    page_size: Annotated[
        StrictInt,
        "Maximum requested rows (1–100). Snapshot responses can be shorter to fit the byte limit.",
        used_by_actions("inspect", "preflight", "analyze_layout", "open_snapshot", "read_snapshot"),
    ] = PREFAB_PAGING_DEFAULTS["page_size"],
    expected_revision: Annotated[
        str | None,
        required_for_actions("read_snapshot", "close_snapshot"),
        used_by_actions(
            "inspect", "preflight", "analyze_layout", "preview_registration", "open_snapshot"
        ),
    ] = None,
    entry_guid: str | None = None,
    group_guid: Annotated[str | None, used_by_actions("inspect", "open_snapshot")] = None,
    address: str | None = None,
    profile_id: str | None = None,
    variable_name: str | None = None,
    value: str | None = None,
    layout_path: str | None = None,
    include_preflight: bool | None = None,
    operation_id: str | None = None,
    source_prefab: str | None = None,
    prefab_path: str | None = None,
    previous_operation_id: str | None = None,
    expected_observation: str | None = None,
    asset_path: str | None = None,
    snapshot_id: Annotated[
        str | None,
        "Opaque ID returned by open_snapshot.",
        input_actions("read_snapshot", "close_snapshot"),
        required_for_actions("read_snapshot", "close_snapshot"),
    ] = None,
    snapshot_offset: Annotated[
        StrictInt | None,
        "Zero-based position. Follow next_offset, including after a short page.",
        input_actions("read_snapshot"),
        required_for_actions("read_snapshot"),
    ] = None,
) -> dict[str, Any]:
    args = {
        k: v
        for k, v in {
            "action": action.lower(),
            "settings_path": settings_path,
            "section": section,
            "page_number": page_number,
            "page_size": page_size,
            "expected_revision": expected_revision,
            "entry_guid": entry_guid,
            "group_guid": group_guid,
            "address": address,
            "profile_id": profile_id,
            "variable_name": variable_name,
            "value": value,
            "layout_path": layout_path,
            "include_preflight": include_preflight,
            "operation_id": operation_id,
            "source_prefab": source_prefab,
            "prefab_path": prefab_path,
            "previous_operation_id": previous_operation_id,
            "expected_observation": expected_observation,
            "asset_path": asset_path,
            "snapshot_id": snapshot_id,
            "snapshot_offset": snapshot_offset,
        }.items()
        if v is not None
    }
    if args["action"] == "capabilities":
        if (
            type(page_number) is not int
            or type(page_size) is not int
            or args != {"action": "capabilities", "page_number": 1, "page_size": 50}
        ):
            return {"success": False, "message": "capabilities takes only the action."}
        args = {"action": "capabilities"}
    elif args["action"] in PREFAB_ACTIONS:
        if any(args.pop(name) != value for name, value in PREFAB_PAGING_DEFAULTS.items()):
            return {"success": False, "message": "Prefab workflows do not support paging."}
        try:
            args = prefab_parameters(args)
        except ValueError as error:
            return {"success": False, "message": str(error)}
    else:
        error = _validate(args["action"], args)
        if error:
            return {"success": False, "message": error}
    instance = await get_unity_instance_from_context(ctx)
    if args["action"] in SNAPSHOT_ACTIONS:
        owner = await snapshot_owner(ctx, instance)
        if not owner:
            return {
                "success": False,
                "message": "Select an explicit Unity project before using snapshots.",
            }
        args["snapshot_owner"] = owner
    result = await send_with_unity_instance(
        async_send_command_with_retry, instance, "manage_addressables", args
    )
    return result if isinstance(result, dict) else {"success": False, "message": str(result)}

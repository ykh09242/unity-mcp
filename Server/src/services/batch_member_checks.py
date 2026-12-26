"""Server-side reply checks that also hold for members of a native batch."""

from __future__ import annotations

import json
from services.animator_actions import unique_input_fields
import re
from typing import Any

from models.ui_snapshots import checked_snapshot_reply, snapshot_failure
from services.addressable_snapshot import SNAPSHOT_ACTIONS
from services.registry.capability_catalog import CAPABILITIES

# These reads publish only what their MCP wrapper validates against the request
# (error allowlists, schema/privacy validators and budget echoes). Their batched
# replies would skip those checks, so they must be called directly.
DIRECT_ONLY_READS = frozenset(
    {
        ("manage_ugui", "diagnose_device_profiles"),
        ("manage_ugui", "diagnose_projection"),
        ("manage_ugui", "diagnose_text"),
        ("manage_ugui", "diagnose_raycast"),
        ("manage_ui", "diagnose"),
    }
)


def gameobject_input_error(action, target, name, removals) -> str | None:
    if action == "create" and (not isinstance(name, str) or not name.strip()):
        return "Action 'create' requires parameter 'name'."
    if action == "create" and removals is not None and removals != []:
        return "components_to_remove requires modify."
    if action == "delete":
        selector = target if target is not None else name
        if not (
            isinstance(selector, str)
            and selector.strip()
            or type(target) is int
            and -(2**31) <= target < 2**31
            and target != 0
        ):
            return "Action 'delete' requires parameter 'target' or its nonempty 'name' alias."
    return None


def selector_conflict(source, params):
    if source not in {"manage_vfx", "manage_audio", "manage_material"}:
        return None
    if (
        "searchMethod" in params
        and "search_method" in params
        and params["searchMethod"] != params["search_method"]
    ):
        return "Conflicting search methods."
    if source != "manage_vfx":
        return None
    properties = next(
        (v for k, v in params.items() if isinstance(k, str) and k.lower() == "properties"), None
    )
    if isinstance(properties, str):
        try:
            properties = json.loads(properties, object_pairs_hook=unique_input_fields)
        except (ValueError, RecursionError):
            return "VFX properties must contain valid JSON with unique fields."
    if isinstance(properties, dict) and any(
        k in properties for k in ("target", "searchMethod", "search_method")
    ):
        return "VFX target and search method must be top-level parameters."
    indices = [
        obj[k]
        for obj in (params, properties)
        if isinstance(obj, dict)
        for k in ("componentIndex", "component_index")
        if k in obj
    ]
    if any(type(i) is not type(indices[0]) or i != indices[0] for i in indices):
        return "Conflicting componentIndex values."
    return None


def normalize_component_entries(
    items: Any,
) -> tuple[list[str | dict[str, Any]] | None, str | None]:
    """Check only addition descriptors. Component properties belong to the selected component."""
    if not isinstance(items, list):
        return None, "components_to_add must be an array."
    normalized = []
    for item in items:
        if isinstance(item, str) and item.strip():
            normalized.append(item)
            continue
        if not isinstance(item, dict):
            return None, "components_to_add entries must be strings or objects with nonblank types."
        if reason := unsupported_key_error(item, ("typeName", "type_name", "properties")):
            return None, f"components_to_add entry has {reason}"
        name = item.get("typeName", item.get("type_name"))
        if "type_name" in item and item["type_name"] != name:
            return None, "components_to_add entry has conflicting 'typeName' and 'type_name'."
        if not isinstance(name, str) or not name.strip():
            return (
                None,
                "components_to_add object entries must include a nonblank string 'typeName'.",
            )
        entry = {"typeName": name}
        if (properties := item.get("properties")) is not None:
            if not isinstance(properties, dict):
                return None, f"components_to_add entry for '{name}' has a non-object 'properties'."
            entry["properties"] = properties
        normalized.append(entry)
    return normalized, None


def _same_alias_value(left: Any, right: Any) -> bool:
    """Match JSON structure and scalar types, even for opaque nested properties."""
    if type(left) is not type(right):
        return False
    if isinstance(left, dict):
        return left.keys() == right.keys() and all(
            _same_alias_value(value, right[key]) for key, value in left.items()
        )
    if isinstance(left, list):
        return len(left) == len(right) and all(_same_alias_value(a, b) for a, b in zip(left, right))
    return left == right


def _alias_conflict(params: dict, canonical: str, alias: str) -> str | None:
    if (
        canonical in params
        and alias in params
        and not _same_alias_value(params[canonical], params[alias])
    ):
        return f"Conflicting aliases '{canonical}' and '{alias}'."
    return None


def normalize_addition_fields(params: dict) -> tuple[dict, str | None]:
    result = dict(params)
    for field in ("componentsToAdd", "components_to_add"):
        if params.get(field) is not None:
            result[field], error = normalize_component_entries(params[field])
            if error:
                return {}, error
    if error := _alias_conflict(params, "componentsToAdd", "components_to_add"):
        return {}, error
    if "componentsToAdd" in result:
        result.pop("components_to_add", None)
    return result, None


PREFAB_CHILD_KEYS = (
    "name",
    "parent",
    "sourcePrefabPath",
    "source_prefab_path",
    "primitiveType",
    "primitive_type",
    "position",
    "rotation",
    "scale",
    "componentsToAdd",
    "components_to_add",
    "tag",
    "layer",
    "setActive",
    "set_active",
)


def normalize_prefab_child(child: dict) -> tuple[dict, str | None]:
    if error := unsupported_key_error(child, PREFAB_CHILD_KEYS):
        return {}, error
    for canonical, alias in (
        ("sourcePrefabPath", "source_prefab_path"),
        ("primitiveType", "primitive_type"),
        ("setActive", "set_active"),
    ):
        if error := _alias_conflict(child, canonical, alias):
            return {}, error
    return normalize_addition_fields(child)


def _addition_error(source: str, params: dict) -> str | None:
    # Raw callers and batches retain their original wire spelling for signed previews.
    _, error = normalize_addition_fields(params)
    if error or source != "manage_prefabs":
        return error
    for field in ("createChild", "create_child"):
        if field not in params:
            continue
        children = params[field]
        for index, child in enumerate(children if isinstance(children, list) else [children]):
            if not isinstance(child, dict):
                return f"{field}[{index}] must be an object."
            _, error = normalize_prefab_child(child)
            if error:
                return f"{field}[{index}].{error}"
    return _alias_conflict(params, "createChild", "create_child")


def refused_member_input(tool, params):
    if not isinstance(tool, str) or not isinstance(params, dict):
        return None
    tool = tool.lower()
    source = next((feature.source for feature in CAPABILITIES if feature.name == tool), tool)
    action = str(params.get("action", "")).strip().lower()
    if source in ("manage_graphics", "manage_physics"):
        from services.physics_graphics_inputs import operation_input_error

        if reason := operation_input_error(source, action, params):
            return reason
    if source in ("manage_gameobject", "manage_prefabs"):
        if reason := _addition_error(source, params):
            return reason
    if (
        source == "manage_vfx"
        and sum(isinstance(k, str) and k.lower() == "properties" for k in params) > 1
    ):
        return "Only one VFX properties container is allowed."
    if reason := selector_conflict(source, params):
        return reason
    from models.unity_response import job_request_error

    if reason := job_request_error(source, action, params):
        return reason
    if source == "manage_build":
        for field, alias, allowed in (
            ("dry_run", "dryRun", "clean_output"),
            ("expected_plan_sha256", "expectedPlanSha256", "build_from_plan"),
        ):
            if (
                field in params
                and alias in params
                and (
                    type(params[field]) is not type(params[alias]) or params[field] != params[alias]
                )
            ):
                return f"Conflicting aliases for {field}."
            if params.get(field, params.get(alias)) is not None and action != allowed:
                return f"{field} is supported only for {allowed}."
    if (
        source == "manage_gameobject"
        and action != "placement"
        and {"preview", "previewToken", "preview_token"}.intersection(params)
    ):
        return "preview and preview_token require placement."
    if source == "manage_gameobject":
        # An empty canonical list must not mask an actual removal under the other spelling.
        for key in ("componentsToRemove", "components_to_remove"):
            if error := gameobject_input_error(
                "create" if tool == "gameobject_create" else action,
                params.get("target"),
                params.get("name"),
                params.get(key),
            ):
                return error
    if source == "manage_ui" and (
        ("preview" in params and action != "patch_source")
        or {"previewToken", "preview_token"}.intersection(params)
    ):
        return "Only patch_source accepts preview. UI does not accept preview_token."
    if (
        source == "manage_physics"
        and "dimension" in params
        and action in {"remove_joint", "configure_joint", "assign_physics_material"}
    ):
        return f"{action} cannot select by dimension."
    return None


def direct_only_member(tool: object, params: object) -> str | None:
    """Name a batch member that must be called on its own, if any."""
    action = params.get("action") if isinstance(params, dict) else None
    if not isinstance(tool, str) or not isinstance(action, str):
        return None
    action = action.strip().lower()
    tool = tool.lower()
    source = next((feature.source for feature in CAPABILITIES if feature.name == tool), tool)
    # Refuse the entire envelope before sending even to older Editors. A batch
    # cannot derive the private owner that the individual snapshot routes bind.
    if source == "manage_addressables" and action in SNAPSHOT_ACTIONS:
        return f"{tool} {action}"
    if (
        source in {"manage_camera", "manage_scene"}
        and action == "screenshot"
        and any(
            str(params.get(key, "")).strip().lower() == "scene_view"
            for key in ("capture_source", "captureSource")
        )
    ):
        return f"{tool} {action} (Scene View has an independent deadline)"
    if (tool, action) in DIRECT_ONLY_READS or any(
        tool == feature.name
        and action in feature.native_actions
        and (feature.source, action) in DIRECT_ONLY_READS
        for feature in CAPABILITIES
    ):
        return f"{tool} {action}"
    return None


def reject_member_routing(values):
    if isinstance(values, dict) and any(
        key.replace("_", "").lower() == "unityinstance" for key in values if isinstance(key, str)
    ):
        raise ValueError("Set unity_instance on the outer batch only.")


def unsupported_key_error(entry: dict, supported: tuple[str, ...]) -> str | None:
    """Name the keys an adapter would otherwise drop, so the Editor's defaults are not silent."""
    unsupported = [repr(key) for key in entry if key not in supported]
    if not unsupported:
        return None
    return (
        f"unsupported key{'s' if len(unsupported) > 1 else ''} {', '.join(unsupported)}. "
        f"Supported keys: {', '.join(repr(name) for name in supported)}."
    )


BATCH_ENTRY_KEYS = ("tool", "params")


def prepare_raw_command(tool: str, params: dict) -> dict:
    """Keep native paths and mutation guards intact for CLI and direct local HTTP callers."""
    from utils.script_paths import mark_script_directory, mark_script_member

    tool = tool.lower()
    if not isinstance(params, dict):
        return params
    if error := refused_member_input(tool, params):
        raise ValueError(error)
    if tool == "manage_script":
        return mark_script_directory(params)
    if tool not in {"batch_execute", "batch_apply_preview", "batch_validate"}:
        return params
    commands = params.get("commands")
    if not isinstance(commands, list):
        return params

    def prepare(index, member):
        if not isinstance(member, dict):
            return member
        name, values = member.get("tool"), member.get("params")
        reject_member_routing(member)
        reject_member_routing(values)
        if reason := unsupported_key_error(member, BATCH_ENTRY_KEYS):
            raise ValueError(f"Command at index {index} has {reason}")
        if reason := refused_member_input(name, values):
            raise ValueError(reason)
        if direct := direct_only_member(name, values):
            raise ValueError(f"Call {direct} directly.")
        return mark_script_member(member)

    return {**params, "commands": [prepare(index, member) for index, member in enumerate(commands)]}


def check_raw_batch(reply, params):
    """Retain the transport envelope while validating members in an executed raw batch."""
    commands = params.get("commands") if isinstance(params, dict) else None
    if isinstance(commands, list) and all(isinstance(command, dict) for command in commands):
        if (
            isinstance(reply, dict)
            and reply.get("status") == "success"
            and isinstance(reply.get("result"), dict)
        ):
            check_batch_members(reply["result"], commands)
        else:
            check_batch_members(reply, commands)
    return reply


def check_batch_members(reply: Any, commands: list[dict[str, Any]]) -> Any:
    """Bind native job and UI evidence to the original indexed batch member."""
    from models.unity_response import JOB_COMMANDS, checked_job_receipt

    data = reply.get("data") if isinstance(reply, dict) else None
    results = data.get("results") if isinstance(data, dict) else None
    outcomes = data.get("outcomes") if isinstance(data, dict) else None
    if not isinstance(results, list):
        return reply
    legacy_aligned = (
        outcomes is None
        and len(results) <= len(commands)
        and (
            len(results) == len(commands)
            or (
                results
                and isinstance(results[-1], dict)
                and results[-1].get("callSucceeded") is False
                and (
                    "result" in results[-1]
                    or reply.get("error") == "One or more commands failed."
                    or any(isinstance(prior, dict) and "result" in prior for prior in results[:-1])
                )
            )
        )
        and all(
            isinstance(row, dict) and row.get("tool") == member.get("tool")
            for row, member in zip(results, commands)
        )
    )
    for index, item in enumerate(results):
        command = commands[index] if index < len(commands) else {}
        outcome = outcomes[index] if isinstance(outcomes, list) and index < len(outcomes) else None
        # Validation-failure envelopes list only failing members, so a row is
        # used only when its tool and outcome index match this command.
        if isinstance(item, dict) and item.get("tool") == "refresh_unity":
            from services.tools.get_compile_job import parse_compile_job, observed_compile_cycle

            result = item.get("result")
            member_data = result.get("data") if isinstance(result, dict) else None
            if not isinstance(member_data, dict) or not {
                "compilation",
                "compilation_goal_satisfied",
            }.intersection(member_data):
                continue
            aligned = command.get("tool") == item["tool"] and (
                legacy_aligned or isinstance(outcome, dict) and outcome.get("index") == index
            )
            params = command.get("params")
            requested = params.get("compile_id") if aligned and isinstance(params, dict) else None
            member_data["compilation_goal_satisfied"] = False
            member_data["source_revision_confirmed"] = False
            if isinstance(requested, str) and re.fullmatch(r"[a-f0-9]{32}", requested):
                job = parse_compile_job(
                    member_data.get("compilation"),
                    requested,
                    last_successful_compilation=member_data.get("last_successful_compilation"),
                )
                member_data["compilation"] = job
                member_data["compilation_goal_satisfied"] = observed_compile_cycle(job)
            else:
                member_data.pop("compilation", None)
            continue
        if isinstance(item, dict) and str(item.get("tool")).lower() in JOB_COMMANDS:
            if item.get("notExecuted") is True or item.get("callSucceeded") is not True:
                continue
            aligned = command.get("tool") == item["tool"] and (
                legacy_aligned or isinstance(outcome, dict) and outcome.get("index") == index
            )
            checked = (
                checked_job_receipt(item["tool"], command.get("params"), item.get("result"))
                if aligned
                else {"success": False, "error": "Unaligned job receipt"}
            )
            if not isinstance(checked, dict) or checked.get("success") is False:
                item["result"] = checked
                _fail_member(reply, item, outcome if aligned else None)
            continue
        if isinstance(item, dict) and item.get("tool") in ("get_test_job", "cancel_test_job"):
            from services.test_selectors import normalize_requested_job

            if item.get("notExecuted") is True or item.get("callSucceeded") is not True:
                continue
            aligned = command.get("tool") == item["tool"] and (
                legacy_aligned or isinstance(outcome, dict) and outcome.get("index") == index
            )
            checked = normalize_requested_job(
                item.get("result"),
                command.get("params") or {} if aligned else {},
                command=item["tool"],
            )
            if checked.get("success") is not True:
                item["result"] = checked
                _fail_member(reply, item, outcome if aligned else None)
            continue
        if not isinstance(item, dict) or item.get("tool") != "capture_ui_snapshot":
            continue
        params = command.get("params") or {}
        if "result" not in item:
            # A handler exception carries raw native text.
            if "error" in item:
                item["error"] = snapshot_failure(None)[1]
            continue
        # The Editor reads only these exact spellings for this tool.
        component_type = params.get("component_type")
        aligned = command.get("tool") == "capture_ui_snapshot" and (
            legacy_aligned or isinstance(outcome, dict) and outcome.get("index") == index
        )
        if aligned and item.get("notExecuted") is True and item.get("callSucceeded") is False:
            reason = outcome.get("reason") if isinstance(outcome, dict) else None
            if (
                isinstance(outcome, dict)
                and outcome.get("state") == "not_run"
                and reason
                in (
                    "editor_compiling",
                    "editor_importing",
                    "operation_busy",
                    "stale_parent",
                    "recovery_required",
                    "native_job_active",
                )
            ):
                item["result"] = {
                    "success": False,
                    "error": f"Native command was not started: {reason}",
                }
                continue
        budget = params.get("maxNodes", params.get("max_nodes"))
        if budget is None:
            budget = 200
        elif isinstance(budget, str):
            digits = budget.rstrip("\0").strip(" \t\n\v\f\r")
            if re.fullmatch(r"[+-]?[0-9]+", digits):
                significant = digits.lstrip("+-").lstrip("0") or "0"
                budget = (
                    int(significant) if len(significant) <= 4 and not digits.startswith("-") else 0
                )
        if "identityMap" in params or ("identity_map" in params and params["identity_map"] is None):
            aligned_map = False
        else:
            aligned_map = True
        checked = checked_snapshot_reply(
            item["result"]
            if aligned_map and aligned and item.get("notExecuted") is not True
            else None,
            framework=params.get("framework") or "",
            max_nodes=budget,
            identity_map=params.get("identity_map"),
            component_type=component_type if isinstance(component_type, str) else None,
        )
        item["result"] = checked
        if checked.get("success") is True or item.get("callSucceeded") is not True:
            continue
        _fail_member(reply, item, outcome if aligned else None)
    return reply


def _fail_member(reply, item, outcome):
    data = reply["data"]
    # The Editor counted this member as succeeded before the server checks.
    # Later members already ran, even with fail_fast.
    item["callSucceeded"] = False
    if isinstance(outcome, dict):
        outcome["state"] = "failed"
        outcome["reason"] = "result_validation_failed"
    for key, change in (("callSuccessCount", -1), ("callFailureCount", 1)):
        if isinstance(data.get(key), int):
            data[key] += change
    if reply.get("success") is True:
        reply["success"] = False
        reply.pop("message", None)
        reply["error"] = "One or more commands failed."

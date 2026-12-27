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


def native_graphics_parameters(tool: str, params: dict) -> dict:
    """Match the direct graphics adapter, including on peers predating these aliases."""
    action = params.get("action")
    if not isinstance(action, str):
        return params
    action = action.lower()
    tool = tool.lower()
    if action == "bake_start" and tool in {"manage_graphics", "manage_light_baking"}:
        native, aliases = "async", ("async_bake", "asyncBake")
    elif action == "feature_add" and tool in {"manage_graphics", "manage_renderer_features"}:
        native, aliases = "type", ("feature_type", "featureType")
    else:
        return params
    result = dict(params)
    for alias in aliases:
        if error := _alias_conflict(result, native, alias):
            raise ValueError(error)
        if alias in result:
            result[native] = result.pop(alias)
    return result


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
        return native_graphics_parameters(tool, params)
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
        if isinstance(name, str) and isinstance(values, dict):
            prepared = native_graphics_parameters(name, values)
            if prepared is not values:
                return {**member, "params": prepared}
        return mark_script_member(member)

    return {**params, "commands": [prepare(index, member) for index, member in enumerate(commands)]}


def check_raw_batch(
    reply, params, instance=None, *, original_envelope=None, compile_projector=None
):
    """Retain the transport envelope while validating members in an executed raw batch."""
    commands = params.get("commands") if isinstance(params, dict) else None
    if isinstance(commands, list) and all(isinstance(command, dict) for command in commands):
        checked = check_batch_members(
            reply,
            commands,
            instance,
            original_envelope=original_envelope,
            compile_projector=compile_projector,
        )
        if isinstance(reply, dict) and "success" not in reply and checked is reply.get("result"):
            return reply
        return checked
    return reply


def indexed_outcome_matches(outcome, index, tool, *, truncated=False):
    return (
        isinstance(outcome, dict)
        and type(outcome.get("index")) is int
        and outcome["index"] == index
        and outcome.get("tool", tool) == tool
        and outcome.get("toolTruncated", False) is truncated
    )


def _echoed_name(tool):
    # BatchExecute.EchoTool bounds the indexed and omitted names in UTF-16 units.
    prefix = tool[:129].encode("utf-16-le", errors="surrogatepass")
    if len(prefix) <= 256:
        return tool, False
    end = 254 if 0xD8 <= prefix[255] <= 0xDB else 256
    return prefix[:end].decode("utf-16-le", errors="surrogatepass"), True


def _settled_omission(reply, commands, results, outcomes):
    """Only the last attempted call can overflow the native frozen-result budget."""
    if not (
        results
        and isinstance(results[-1], dict)
        and results[-1].get("resultOmitted") is True
        and results[-1].get("reason") == "result_limit"
        and "result" not in results[-1]
        and "error" not in results[-1]
        and reply.get("success") is False
        and reply.get("code", reply.get("error")) == "batch_result_limit"
        and reply.get("error", "batch_result_limit") == "batch_result_limit"
        and isinstance(outcomes, list)
        and len(results) <= len(commands) == len(outcomes)
    ):
        return None
    successes = 0
    last = len(results) - 1
    for index, (command, outcome) in enumerate(zip(commands, outcomes)):
        tool = command.get("tool")
        if not isinstance(tool, str) or not tool:
            return None
        echo, truncated = _echoed_name(tool)
        if (
            not indexed_outcome_matches(outcome, index, echo, truncated=truncated)
            or outcome.get("tool") != echo
        ):
            return None
        if (index >= last) != (outcome.get("reason") == "result_limit"):
            return None
        if index > last:
            if outcome.get("state") != "not_run":
                return None
            continue
        row = results[index]
        if not (
            isinstance(row, dict)
            and row.get("tool") == (echo if index == last else tool)
            and row.get("toolTruncated", False) is (index == last and truncated)
            and row.get("notExecuted", False) is False
            and type(row.get("callSucceeded")) is bool
            and outcome.get("state") == ("succeeded" if row["callSucceeded"] else "failed")
            and (index == last or "resultOmitted" not in row)
        ):
            return None
        successes += int(row["callSucceeded"])
    data = reply["data"]
    status = "completed" if len(results) == len(commands) else "partial"
    if (
        data.get("executionStatus", status) != status
        or data.get("rollbackPerformed", False) is not False
    ):
        return None
    for name, expected in (
        ("callSuccessCount", successes),
        ("callFailureCount", len(results) - successes),
        ("attemptedCount", len(results)),
        ("requestedCount", len(commands)),
        ("notRunCount", len(commands) - len(results)),
    ):
        if name in data and (type(data[name]) is not int or data[name] != expected):
            return None
    return last


def _batch_option(params, name):
    # Raw batches preserve the caller's spelling for preview signatures. Unity's
    # ToCamelCase drops trailing empty segments (mode_ and mode__ both read as mode).
    values = [v for k, v in params.items() if isinstance(k, str) and k.rstrip("_") == name]
    if not values:
        return None, True
    first = values[0]
    return first, first is not None and all(_same_alias_value(first, v) for v in values[1:])


def batch_not_dispatched(reply, original_envelope):
    """A refusal on the original transport survives unwrapping a failed batch."""
    if reply.get("success") is False:
        for envelope in (original_envelope, reply):
            receipt = envelope.get("execution_receipt") if isinstance(envelope, dict) else None
            if isinstance(receipt, dict) and receipt.get("status") == "not_dispatched":
                return receipt
    return None


def _inside_attempted_prefix(data, index, requested_count):
    attempted = data.get("attemptedCount")
    return data.get("executionStatus", "completed") in ("completed", "partial") and (
        "attemptedCount" not in data
        or type(attempted) is int
        and index < attempted <= requested_count
    )


def batch_member_in_scope(data, index, outcome, requested_count):
    """A successful invocation requires agreement with the batch's attempted prefix."""
    return _inside_attempted_prefix(data, index, requested_count) and (
        outcome is None or outcome.get("state") in ("succeeded", "failed")
    )


def requested_test_job_id(command: object) -> str | None:
    """A missing batch response can recover only a submitted, unambiguous test address."""
    from services.execution_receipt_identity import HEX_ID
    from services.test_selectors import is_test_cleanup

    if not isinstance(command, dict) or str(command.get("tool")).lower() != "run_tests":
        return None
    params = command.get("params")
    if not isinstance(params, dict) or is_test_cleanup(params):
        return None
    mode, valid = _batch_option(params, "mode")
    if not valid or not isinstance(mode, dict):
        return None
    requested, session = mode.get("job_id"), mode.get("job_session")
    if not isinstance(session, str) or not session.strip():
        return None
    return requested if isinstance(requested, str) and HEX_ID.fullmatch(requested) else None


def _check_test_start(
    command, item, outcome, aligned, counted_success, instance, *, requires_result, in_scope=False
):
    """Project recovery even for existing failures. Flag rows that need a failure decision."""
    from services.test_selectors import confirmed_test_dispatch, is_test_cleanup, project_test_start

    params = command.get("params") if str(command.get("tool")).lower() == "run_tests" else None
    params = params if isinstance(params, dict) else {}
    attempted = (
        aligned
        and item.get("notExecuted", False) is False
        and (outcome is None or outcome.get("state") in ("succeeded", "failed"))
    )
    if is_test_cleanup(params):
        from services.test_selectors import normalize_job_probe

        if not counted_success:
            return False
        checked = normalize_job_probe(item.get("result"))
        if (
            in_scope
            and attempted
            and item.get("callSucceeded") is True
            and confirmed_test_dispatch(item)
            and (outcome is None or outcome.get("state") == "succeeded")
            and checked.get("success") is True
        ):
            return False
        item["result"] = (
            checked
            if checked.get("success") is False
            else {"success": False, "error": "invalid_job_observation_response"}
        )
        return True
    mode, valid_mode = _batch_option(params, "mode")
    requested = mode.get("job_id") if valid_mode and isinstance(mode, dict) else None
    result = item.get("result")
    if not attempted and not counted_success and not requires_result:
        if isinstance(result, dict) and result.get("success") is True:
            item["result"] = project_test_start(None, requested, instance)
        return False
    if attempted and not counted_success:
        # Handler exceptions can omit the body after admission. Do not infer
        # an attempt from a sparse validation failure or a stopped tail.
        checked = project_test_start(result, requested, instance)
        if checked.get("success") is True:
            checked = project_test_start(None, requested, instance)
        item["result"] = checked
        return False
    if (
        not attempted
        or item.get("callSucceeded") is not True
        or not confirmed_test_dispatch(item)
        or outcome is not None
        and outcome.get("state") != "succeeded"
        or not valid_mode
    ):
        result = None
    checked = project_test_start(result, requested, instance)
    if checked.get("success") is True:
        return False
    item["result"] = checked
    return True


def legacy_batch_aligned(reply, commands, results, data):
    """The observer and response projection must agree about unindexed legacy rows."""
    return (
        # The indexed receipt added these fields together. An incomplete
        # modern receipt must not be interpreted as a legacy response.
        not {"outcomes", "executionStatus", "attemptedCount", "notRunCount"}.intersection(data)
        and reply.get("error") != "One or more commands failed validation."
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


def _member_requires_result(command, index, outcome, data, native_success):
    """A checked operation cannot succeed without its result or a verified omission."""
    from models.unity_response import JOB_COMMANDS

    tool = str(command.get("tool")).lower()
    if tool not in JOB_COMMANDS and tool not in {
        "run_tests",
        "get_test_job",
        "cancel_test_job",
        "refresh_unity",
        "get_compile_job",
        "capture_ui_snapshot",
    }:
        return False
    # Dedicated validation never reaches this check. A not_run flag alone
    # cannot negate an attempted prefix or an otherwise successful execution.
    attempted = data.get("attemptedCount")
    return (
        native_success
        or outcome is not None
        and outcome.get("state") in ("succeeded", "failed")
        or type(attempted) is int
        and index < attempted
    )


def _native_compile_request(params, result):
    """Only a confirmed request may adopt an ID the Editor issued on the caller's behalf."""
    from models.unity_response import result_delivery_uncertain

    if not isinstance(params, dict) or "compile_id" in params:
        return False
    option, valid = _batch_option(params, "compile")
    if not valid or not isinstance(option, str) or option.lower() != "request":
        return False
    nested = result.get("result")
    handler = nested if isinstance(nested, dict) and "data" not in result else result
    data = handler.get("data")
    if not isinstance(data, dict) or result_delivery_uncertain(data) or data.get("no_op"):
        return False
    # RefreshUnity can also adopt a compile cycle observed during its own refresh.
    return data.get("compile_requested") is True or (
        data.get("compilation_trigger") == "refresh" and data.get("compile_started") is True
    )


def check_batch_members(
    reply: Any,
    commands: list[dict[str, Any]],
    instance=None,
    *,
    original_envelope=None,
    compile_projector=None,
) -> Any:
    """Bind native job and UI evidence to the original indexed batch member."""
    from models.unity_response import (
        JOB_COMMANDS,
        batch_claimed_success,
        checked_job_receipt,
        normalize_batch_envelope,
    )

    if not isinstance(reply, dict):
        return reply
    if original_envelope is None:
        original_envelope = reply
    reply = normalize_batch_envelope(reply)
    unconfirmed = reply.get("error") == "batch_result_not_confirmed"
    data = reply.get("data") if isinstance(reply.get("data"), dict) else {}
    # The CLI can unwrap a handler before checking its members. A receipt on
    # the original transport still governs the entire invocation, including
    # any apparently successful row of an otherwise failed batch.
    for envelope in (original_envelope, reply):
        receipt = envelope.get("execution_receipt") if isinstance(envelope, dict) else None
        if (
            isinstance(receipt, dict)
            and receipt.get("status") == "not_dispatched"
            and reply.get("success") is False
        ):
            return {
                **{k: reply[k] for k in ("error", "message", "code") if k in reply},
                "success": False,
                "execution_receipt": receipt,
                "data": {"dispatch": "not_dispatched"},
            }
    results = data.get("results") if isinstance(data.get("results"), list) else []
    outcomes = data.get("outcomes")
    omitted = _settled_omission(reply, commands, results, outcomes)
    # A verified omission uses a bounded name. A locally rejected start
    # identifies its slot by the original command, even if the echo was wrong.
    checked_slots = {omitted} if omitted is not None else set()
    legacy_aligned = legacy_batch_aligned(reply, commands, results, data)
    # Validate execution totals independently of whether a row changes from
    # success to failure. Native validation counts invalid inputs separately.
    attempted = data.get("attemptedCount")
    recount = bool(legacy_aligned and results) or type(attempted) is int and attempted > 0
    native_success = reply.get("success") is True
    if unconfirmed and isinstance(original_envelope, dict):
        # Preserve the claimed attempted scope, never the claimed success. Older
        # Editors can omit all result rows and have no indexed attempt count.
        native_success = batch_claimed_success(original_envelope)
    for index in range(max(len(commands), len(results))):
        if index == omitted:
            # The invocation settled, but there is no receipt or postcondition to project.
            continue
        command = commands[index] if index < len(commands) else {}
        outcome = outcomes[index] if isinstance(outcomes, list) and index < len(outcomes) else None
        # Validation-failure envelopes list only failing members, so a row is
        # used only when its tool and outcome index match this command.
        if not indexed_outcome_matches(outcome, index, command.get("tool")):
            outcome = None
        elif outcome.get("state") in ("succeeded", "failed"):
            recount = True
        item = results[index] if index < len(results) else None
        missing = not isinstance(item, dict)
        # A whole-batch claim cannot extend the Editor's attempted prefix.
        in_scope = (
            data.get("executionStatus") != "not_started"
            and ("attemptedCount" not in data or type(attempted) is int and index < attempted)
            and (outcome is None or outcome.get("state") != "not_run")
        )
        claimed = native_success and in_scope
        requires_result = _member_requires_result(command, index, outcome, data, claimed)
        if missing:
            if not requires_result:
                continue
            # Keep the original slot even when adjacent members have the same name.
            reply["data"] = data
            data["results"] = results
            if index >= len(results):
                results.extend([None] * (index + 1 - len(results)))
            item = results[index] = {"tool": command["tool"]}
        tool = item.get("tool")
        aligned = command.get("tool") == tool and (legacy_aligned or outcome is not None)
        counted_success = (
            missing
            or item.get("callSucceeded") is True
            or claimed
            or outcome is not None
            and outcome.get("state") == "succeeded"
        )
        test_member = (
            str(command.get("tool")).lower() == "run_tests" or str(tool).lower() == "run_tests"
        )
        if unconfirmed and (counted_success or requires_result):
            # A failed transport neither acknowledges an attempt nor proves
            # refusal. Keep the submitted address only, even for omitted rows.
            item.pop("result", None)
            item.pop("resultOmitted", None)
            item["error"] = "batch_result_not_confirmed"
            _fail_member(reply, item, outcome)
            recount = True
            if test_member:
                _check_test_start(
                    command, item, outcome, aligned, True, instance, requires_result=True
                )
            continue
        if (
            missing
            and not test_member
            and str(tool).lower()
            not in ("refresh_unity", "get_compile_job", "get_test_job", "cancel_test_job")
        ):
            item["error"] = "Missing attempted batch result"
            _fail_member(reply, item, outcome)
            recount = True
            continue
        if "resultOmitted" in item:
            # The same evidence decides whether a missing row or a missing
            # body needs recovery. A malformed marker cannot hide a start.
            lost_start = test_member and ("result" in item or legacy_aligned or requires_result)
            item.pop("result", None)
            if counted_success or lost_start:
                item["error"] = "Invalid batch result omission"
                if test_member:
                    # Only the verified limit marker above may suppress recovery.
                    item.pop("resultOmitted")
                    _check_test_start(
                        command, item, outcome, aligned, True, instance, requires_result=True
                    )
                _fail_member(reply, item, outcome)
                recount = True
            continue
        if test_member:
            if _check_test_start(
                command,
                item,
                outcome,
                aligned,
                counted_success,
                instance,
                requires_result=requires_result,
                in_scope=in_scope,
            ):
                _fail_member(reply, item, outcome)
                if outcome is not None and str(command.get("tool")).lower() == "run_tests":
                    checked_slots.add(index)
                recount = True
            continue
        member_tools = {str(tool).lower(), str(command.get("tool")).lower()}
        if "get_compile_job" in member_tools:
            from services.compile_projection import checked_compile_observation

            result = item.get("result")
            if not counted_success and not isinstance(result, dict):
                continue
            # Validate the read envelope without turning the raw ledger into
            # a compile verdict. A failed compiler outcome is still a valid read.
            confirmed = (
                aligned
                and in_scope
                and item.get("notExecuted", False) is False
                and item.get("callSucceeded") is True
                and (outcome is None or outcome.get("state") == "succeeded")
            )
            checked = checked_compile_observation(result, item)
            if checked.get("success") is not False:
                if confirmed:
                    continue
                checked = {"success": False, "error": "invalid_batch_compile_result"}
            item["result"] = checked
            if counted_success:
                _fail_member(reply, item, outcome if in_scope else None)
                recount = True
            continue
        if "refresh_unity" in member_tools:
            from models.unity_response import result_delivery_uncertain
            from services.compile_projection import (
                bind_refresh_dispatch,
                project_compile_response,
                refresh_refusal,
            )
            from services.test_selectors import confirmed_test_dispatch

            result = item.get("result")
            if not isinstance(result, dict):
                if not counted_success:
                    continue
                result = item["result"] = {
                    "success": False,
                    "error": "invalid_batch_compile_result",
                    "data": {"compilation": None},
                }
            params = command.get("params")
            requested = params.get("compile_id") if aligned and isinstance(params, dict) else None
            nested = result.get("result")
            confirmed = (
                aligned
                and in_scope
                and item.get("notExecuted", False) is False
                and item.get("callSucceeded") is True
                and (outcome is None or outcome.get("state") == "succeeded")
                and confirmed_test_dispatch(item)
                and confirmed_test_dispatch(result)
                and (not isinstance(nested, dict) or confirmed_test_dispatch(nested))
            )
            candidate = result
            uncertain = False
            if not confirmed:
                # No poll for a skipped or rejected refresh. Keep genuine
                # diagnostics and remove positive evidence from conflicting rows.
                # Read the same normalized delivery evidence as the final
                # projection before deciding whether to retain the submitted ID.
                handler = nested if isinstance(nested, dict) else result
                refused_row = (
                    item.get("notExecuted", False) is not False
                    or refresh_refusal(
                        {key: value for key, value in item.items() if key != "result"}
                    )
                    is not None
                )
                if refused_row:
                    # Drop conflicting recovery evidence before the indexed
                    # failure is counted and notExecuted can be removed.
                    candidate = {
                        "success": False,
                        "error": "invalid_batch_compile_result",
                        "data": {"compilation": None},
                    }
                elif handler.get("success") is False:
                    candidate = bind_refresh_dispatch(handler, result)
                detail = candidate.get("data")
                job = detail.get("compilation") if isinstance(detail, dict) else None
                uncertain = (
                    aligned
                    and item.get("notExecuted", False) is False
                    and in_scope
                    and not refused_row
                    # A conflicting success outcome becomes failed below. Use
                    # that same decision for the first read and every replay.
                    and (outcome is None or outcome.get("state") in ("failed", "succeeded"))
                    and handler.get("success") is False
                    and isinstance(params, dict)
                    and str(params.get("compile", "request")).lower() != "none"
                    and (
                        result_delivery_uncertain(detail)
                        or isinstance(job, dict)
                        and job.get("reason")
                        in ("compilation_trigger_outcome_unknown", "observation_unavailable")
                    )
                )
                if uncertain:
                    candidate = {**candidate, "data": {**detail, "compilation": None}}
                else:
                    requested = None
                if handler.get("success") is not False:
                    candidate = {
                        "success": False,
                        "error": "invalid_batch_compile_result",
                        "data": {"compilation": None},
                    }
            # An explicit null must suppress fallback for unconfirmed or invalid rows.
            projection_params = {"compile_id": requested}
            if confirmed and _native_compile_request(params, result):
                projection_params = {}
            projected = (compile_projector or project_compile_response)(
                candidate,
                projection_params,
                instance,
                original_envelope,
                reply,
                item,
                outcome,
                uncertain=uncertain,
            )
            # A successful row can still carry a refused or uncertain refresh.
            # Settle the invocation after dispatch validation, independently of
            # whether an acknowledged compilation reached its goal.
            indexed_conflict = (
                item.get("notExecuted") is True
                and outcome is not None
                and outcome.get("state") == "failed"
            )
            if (
                indexed_conflict
                or counted_success
                and (not confirmed or projected.get("success") is False)
            ):
                attempted_member = outcome is not None and outcome.get("state") in (
                    "succeeded",
                    "failed",
                )
                _fail_member(reply, item, outcome if attempted_member else None)
                recount = True
            # Batch consumers can retain references to the original row and data.
            if projected is not result:
                member_data = result.get("data")
                if isinstance(member_data, dict):
                    member_data.clear()
                    member_data.update(projected["data"])
                    projected["data"] = member_data
                result.clear()
                result.update(projected)
            continue
        if str(tool).lower() in JOB_COMMANDS:
            if item.get("notExecuted") is True or item.get("callSucceeded") is not True:
                continue
            checked = (
                checked_job_receipt(item["tool"], command.get("params"), item.get("result"))
                if aligned
                else {"success": False, "error": "Unaligned job receipt"}
            )
            if not isinstance(checked, dict) or checked.get("success") is False:
                item["result"] = checked
                _fail_member(reply, item, outcome if aligned else None)
                recount = True
            continue
        if str(tool).lower() in ("get_test_job", "cancel_test_job"):
            from services.test_selectors import normalize_requested_job, confirmed_test_dispatch

            if not counted_success:
                continue
            checked = normalize_requested_job(
                item.get("result"),
                command.get("params") or {} if aligned else {},
                command=tool.lower(),
            )
            if checked.get("success") is True and (
                not aligned
                or not in_scope
                or not confirmed_test_dispatch(item)
                or item.get("notExecuted", False) is not False
                or item.get("callSucceeded") is not True
                or outcome is not None
                and outcome.get("state") != "succeeded"
            ):
                checked = {"success": False, "error": "invalid_job_observation_response"}
            if checked.get("success") is not True:
                item["result"] = checked
                _fail_member(reply, item, outcome if aligned else None)
                recount = True
            continue
        if tool != "capture_ui_snapshot":
            continue
        params = command.get("params") or {}
        if "result" not in item:
            # A handler exception carries raw native text.
            if "error" in item:
                item["error"] = snapshot_failure(None)[1]
            continue
        # The Editor reads only these exact spellings for this tool.
        component_type = params.get("component_type")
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
        recount = True
    if recount:
        _recount_attempts(data, commands, results, outcomes, checked_slots)
    return reply


def _attempt_totals(commands, results, outcomes, attempted, checked_slots):
    """Count a slot only when its row, indexed outcome and attempted prefix agree."""
    if len(results) > len(commands) or isinstance(outcomes, list) and len(outcomes) > len(commands):
        return None
    if attempted is not None and (
        type(attempted) is not int or not 0 <= attempted <= len(commands)
    ):
        return None
    totals = {True: 0, False: 0}
    stopped = False
    for index, command in enumerate(commands):
        row = results[index] if index < len(results) else None
        tool = command.get("tool")
        if not isinstance(tool, str):
            return None
        state = None
        if isinstance(outcomes, list) and index < len(outcomes):
            outcome = outcomes[index]
            echo, truncated = _echoed_name(tool)
            if not indexed_outcome_matches(outcome, index, echo, truncated=truncated):
                return None
            state = outcome.get("state")
            if state not in ("succeeded", "failed", "not_run"):
                return None
        if isinstance(row, dict) and row.get("notExecuted", False) is False:
            if index not in checked_slots and (
                row.get("tool") != tool or row.get("toolTruncated", False) is not False
            ):
                return None
            success = row.get("callSucceeded")
            if type(success) is not bool or state not in (
                None,
                "succeeded" if success else "failed",
            ):
                return None
        elif not isinstance(row, dict) and state in ("succeeded", "failed"):
            success = state == "succeeded"
        else:
            if state in ("succeeded", "failed") or attempted is not None and index < attempted:
                return None
            stopped = True
            continue
        if stopped or attempted is not None and index >= attempted:
            return None
        totals[success] += 1
    return totals


def _recount_attempts(data, commands, results, outcomes, checked_slots):
    if not {"callSuccessCount", "callFailureCount"}.intersection(data):
        return
    totals = _attempt_totals(commands, results, outcomes, data.get("attemptedCount"), checked_slots)
    for key, success in (("callSuccessCount", True), ("callFailureCount", False)):
        if key not in data:
            continue
        if totals is None:
            data.pop(key)
        else:
            data[key] = totals[success]


def _fail_member(reply, item, outcome):
    item["callSucceeded"] = False
    if isinstance(outcome, dict):
        if outcome.get("state") in ("succeeded", "failed"):
            # A contradictory row flag cannot erase an indexed invocation from the count.
            item.pop("notExecuted", None)
        outcome["state"] = "failed"
        outcome["reason"] = "result_validation_failed"
    if reply.get("success") is True:
        reply["success"] = False
        reply.pop("message", None)
        reply["error"] = "One or more commands failed."

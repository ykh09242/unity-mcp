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


_BATCH_ADDRESS_FIELDS = {
    "possible_reads",
    "editor_target",
    "unityInstance",
    "build_id",
    "buildId",
    "mutation_id",
    "mutationId",
    "query_id",
    "queryId",
    "recording_id",
    "recordingId",
    "audit_id",
    "auditId",
    "suite_id",
    "suiteId",
}


def _without_batch_addresses(reply, *, preserve_lookup=False, commands=None, instance=None):
    """Clear competing summary addresses after the final member verdict, including on replay."""
    from models.unity_response import result_delivery_uncertain
    from services.compile_projection import COMPILE_ADDRESS_FIELDS

    handler = reply if "success" in reply else reply.get("result", reply)
    if not isinstance(handler, dict):
        return reply
    data = handler.get("data")
    if (
        handler.get("success") is False
        or isinstance(data, dict)
        and (data.get("executionStatus") == "partial" or result_delivery_uncertain(data))
    ):
        # The raw adapter can return the original envelope. Keep its identity
        # and the checked member reads, never the unchecked summary directions.
        fields = COMPILE_ADDRESS_FIELDS | _BATCH_ADDRESS_FIELDS
        preserve_reads = (
            preserve_lookup
            and result_delivery_uncertain(data)
            and "results" not in data
            and instance is not None
            and data.get("unity_instance") == instance
            and _same_alias_value(data.get("possible_reads", []), requested_batch_reads(commands))
        )
        for layer in (reply, reply.get("data"), handler, data):
            if not isinstance(layer, dict):
                continue
            for field in fields:
                # The CLI attaches its own lookup after checking the wire reply.
                # Rechecking that presentation must not discard the receipt key.
                if layer is data and (
                    field == "lookup"
                    and preserve_lookup
                    or field in {"possible_reads", "unity_instance"}
                    and preserve_reads
                ):
                    continue
                layer.pop(field, None)
    return reply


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
            # Only a recheck of an already presented CLI document can carry
            # a client-owned lookup. Wire and store readers pass their envelope.
            preserve_lookup=original_envelope is None
            and isinstance(reply, dict)
            and "success" in reply,
        )
        if isinstance(reply, dict) and "success" not in reply and checked is reply.get("result"):
            return _without_batch_addresses(reply)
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
    from services.test_selectors import delivery_unconfirmed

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
            and (index != last or not (delivery_unconfirmed(row) or delivery_unconfirmed(outcome)))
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


def compile_requested(params):
    """RefreshUnity defaults to none. Every spelling must explicitly request compilation."""
    if not isinstance(params, dict):
        return False
    modes = [v for k, v in params.items() if isinstance(k, str) and k.rstrip("_") == "compile"]
    return bool(modes) and all(isinstance(v, str) and v.lower() == "request" for v in modes)


def batch_not_dispatched(reply, original_envelope):
    """A refusal on the original transport overrides even a positive batch body."""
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
    from services.test_selectors import delivery_unconfirmed

    return _inside_attempted_prefix(data, index, requested_count) and (
        outcome is None
        or outcome.get("state") in ("succeeded", "failed")
        and not delivery_unconfirmed(outcome)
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


def requested_batch_reads(commands):
    """Derive possible lost-response reads from the original request, never the reply."""
    from services.execution_receipt_identity import HEX_ID

    reads = []
    for index, command in enumerate(commands if isinstance(commands, list) else []):
        if job_id := requested_test_job_id(command):
            reads.append({"index": index, "tool": "get_test_job", "job_id": job_id})
        elif isinstance(command, dict) and str(command.get("tool")).lower() == "refresh_unity":
            params = command.get("params")
            requested = params.get("compile_id") if compile_requested(params) else None
            if isinstance(requested, str) and HEX_ID.fullmatch(requested):
                reads.append({"index": index, "tool": "get_compile_job", "compile_id": requested})
    return reads


def _check_test_start(
    command,
    item,
    outcome,
    aligned,
    counted_success,
    instance,
    *,
    requires_result,
    allow_recovery,
    in_scope=False,
):
    """Project recovery even for existing failures. Flag rows that need a failure decision."""
    from services.test_selectors import confirmed_test_dispatch, is_test_cleanup, project_test_start

    params = command.get("params") if str(command.get("tool")).lower() == "run_tests" else None
    params = params if isinstance(params, dict) else {}
    attempted = aligned and in_scope and item.get("notExecuted", False) is False
    if is_test_cleanup(params):
        from services.test_selectors import normalize_job_probe, test_observation_member

        if not counted_success:
            return False
        checked = normalize_job_probe(item.get("result"))
        if test_observation_member(item, checked, outcome, in_scope=in_scope, aligned=aligned):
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
    if not allow_recovery or not (attempted or counted_success or requires_result):
        # An address is useful for a lost attempt, never for an excluded slot.
        if (
            counted_success
            or requires_result
            or isinstance(result, dict)
            and result.get("success") is True
        ):
            item["result"] = project_test_start(None, None, instance)
        return counted_success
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


def _member_requires_result(index, outcome, data, native_success):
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


def _generic_member_confirmed(item, tool, params):
    """Match BatchExecute.DetermineCallSucceeded without treating business data as a wrapper."""
    from services.test_selectors import confirmed_test_dispatch, delivery_unconfirmed

    if "result" not in item or not confirmed_test_dispatch(item):
        return False
    result = item["result"]
    if (
        isinstance(result, dict)
        and result.get("status") in ("success", "error")
        and "result" in result
    ):
        if not confirmed_test_dispatch(result):
            return False
        result = result["result"]
    if not isinstance(result, dict):
        # A native handler may return a scalar, an array or an explicit null.
        return True
    if result.get("_mcp_status") == "pending" and result.get("success") is True:
        # PendingResponse acknowledges these invocations. Only the handler can
        # be pending, and its original status must remain visible to the caller.
        action = str(params.get("action", "")).lower() if isinstance(params, dict) else ""
        if (
            tool in ("manage_graphics", "manage_light_baking")
            and action == "bake_start"
            or tool in ("generate_audio", "generate_image", "generate_model")
            and action in ("generate", "status")
            or tool == "import_model"
            and action in ("import", "status")
        ):
            result = {**result, "_mcp_status": "complete"}
    # An anonymous result can be empty or carry its own domain-specific status.
    return (
        result.get("success", True) is True
        and result.get("isError", False) is False
        and not (result.get("status") == "error" and result.get("error"))
        and not delivery_unconfirmed(result)
    )


def _job_failure_diagnostic(failure, params):
    """Keep error text and job diagnostics but no instructions from a failed invocation."""
    from services.compile_projection import COMPILE_ADDRESS_FIELDS

    result = {k: failure[k] for k in ("success", "error", "message", "code") if k in failure}
    detail = failure.get("data")
    if isinstance(detail, dict):
        directions = COMPILE_ADDRESS_FIELDS | _BATCH_ADDRESS_FIELDS
        result["data"] = {k: v for k, v in detail.items() if k not in directions}
        # An identity failure may repeat the submitted ID in a diagnostic.
        # Build and package requests also project their submitted key as job_id.
        if isinstance(params, dict):
            for field, aliases in (
                (
                    "job_id",
                    (
                        "job_id",
                        "jobId",
                        "build_id",
                        "buildId",
                        "query_id",
                        "queryId",
                        "mutation_id",
                        "mutationId",
                    ),
                ),
                ("recording_id", ("recording_id", "recordingId")),
                ("audit_id", ("audit_id",)),
                ("suite_id", ("suite_id",)),
            ):
                value = detail.get(field)
                if (
                    isinstance(value, str)
                    and value
                    and any(params.get(k) == value for k in aliases)
                ):
                    result["data"][field] = value
    return result


def _native_compile_request(params, result):
    """Only a confirmed request may adopt an ID the Editor issued on the caller's behalf."""
    from models.unity_response import result_delivery_uncertain

    if not compile_requested(params) or "compile_id" in params:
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
    preserve_lookup=False,
) -> Any:
    """Bind native job and UI evidence to the original indexed batch member."""
    from models.unity_response import (
        JOB_COMMANDS,
        batch_claimed_success,
        batch_delivery_confirmed,
        checked_job_receipt,
        delivery_failure,
        normalize_batch_envelope,
    )
    from services.script_member_checks import takes_script_receipt
    from services.test_selectors import confirmed_test_dispatch

    if not isinstance(reply, dict):
        return reply
    if original_envelope is None:
        original_envelope = reply
    reply = normalize_batch_envelope(reply)
    if preserve_lookup and "execution_receipt" in original_envelope:
        # A second pass over the rendered CLI document must keep its own receipt
        # when normalization replaces a transport conflict with a failed handler.
        reply["execution_receipt"] = original_envelope["execution_receipt"]
    unconfirmed = reply.get(
        "error"
    ) == "batch_result_not_confirmed" or not batch_delivery_confirmed(original_envelope)
    data = reply.get("data") if isinstance(reply.get("data"), dict) else {}
    if receipt := batch_not_dispatched(reply, original_envelope):
        original = original_envelope.get("result", original_envelope)
        failure = (
            original if isinstance(original, dict) and original.get("success") is False else reply
        )
        return {
            **{k: failure[k] for k in ("error", "message", "code") if k in failure},
            "success": False,
            "execution_receipt": receipt,
            "data": {"dispatch": "not_dispatched"},
        }
    results = data.get("results") if isinstance(data.get("results"), list) else []
    outcomes = data.get("outcomes")
    omitted = None if unconfirmed else _settled_omission(reply, commands, results, outcomes)
    # A verified omission uses a bounded name; ordinary rows require the original name.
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
        requested_tool = command.get("tool")
        echo, truncated = (
            _echoed_name(requested_tool) if isinstance(requested_tool, str) else (None, False)
        )
        if not indexed_outcome_matches(outcome, index, echo, truncated=truncated):
            outcome = None
        elif outcome.get("state") in ("succeeded", "failed"):
            recount = True
        item = results[index] if index < len(results) else None
        missing = not isinstance(item, dict)
        if (
            not native_success
            and not missing
            and item.get("callSucceeded") is True
            and (
                item.get("tool") != requested_tool
                or outcome is not None
                and outcome.get("state") != "succeeded"
            )
        ):
            # A conflicting neighbor in a partial failure cannot certify the split.
            # Drop the totals before the invalid row is replaced on this pass.
            data.pop("callSuccessCount", None)
            data.pop("callFailureCount", None)
        # A whole-batch claim cannot extend the Editor's attempted prefix.
        allow_recovery = _inside_attempted_prefix(data, index, len(commands))
        in_scope = batch_member_in_scope(data, index, outcome, len(commands))
        claimed = native_success and in_scope
        requires_result = index < len(commands) and _member_requires_result(
            index, outcome, data, claimed
        )
        if missing:
            if not requires_result:
                continue
            # Keep the original slot even when adjacent members have the same name.
            reply["data"] = data
            data["results"] = results
            if index >= len(results):
                results.extend([None] * (index + 1 - len(results)))
            item = results[index] = {"tool": requested_tool}
        elif (requires_result or item.get("callSucceeded") is True) and (
            item.get("tool") != requested_tool or item.get("toolTruncated", False) is not False
        ):
            # A malformed or foreign row proves no more than a missing row.
            # Leave sparse validation failures alone. They are not positional.
            item.clear()
            item["tool"] = requested_tool
            missing = True
        aligned = (
            not missing
            and requested_tool == item.get("tool")
            and (legacy_aligned or outcome is not None)
        )
        counted_success = (
            missing
            or item.get("callSucceeded") is True
            or requires_result
            and item.get("callSucceeded") is not False
            or claimed
            or outcome is not None
            and outcome.get("state") == "succeeded"
        )
        # The requested tool owns its slot even when it has no specialized validator.
        # Sparse validation failures can still carry their own diagnostic type.
        tool = str(
            requested_tool if requires_result or counted_success else item.get("tool")
        ).lower()
        test_member = tool == "run_tests"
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
                    command,
                    item,
                    outcome,
                    aligned,
                    True,
                    instance,
                    requires_result=True,
                    allow_recovery=allow_recovery,
                )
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
                        command,
                        item,
                        outcome,
                        aligned,
                        True,
                        instance,
                        requires_result=True,
                        allow_recovery=allow_recovery,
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
                allow_recovery=allow_recovery,
                in_scope=in_scope,
            ):
                _fail_member(reply, item, outcome)
                recount = True
            continue
        confirmed = (
            aligned
            and in_scope
            and item.get("notExecuted", False) is False
            and item.get("callSucceeded") is True
            and (outcome is None or outcome.get("state") == "succeeded")
        )
        if tool == "get_compile_job":
            from services.compile_projection import checked_compile_observation

            result = item.get("result")
            if not counted_success and not isinstance(result, dict):
                continue
            # Validate the read envelope without turning the raw ledger into
            # a compile verdict. A failed compiler outcome is still a valid read.
            checked = checked_compile_observation(result or None, item)
            if checked.get("success") is not False:
                if confirmed:
                    continue
                checked = {"success": False, "error": "invalid_batch_compile_result"}
            item["result"] = checked
            if counted_success:
                _fail_member(reply, item, outcome)
                recount = True
            continue
        if tool == "refresh_unity":
            from models.unity_response import result_delivery_uncertain
            from services.compile_projection import (
                bind_refresh_dispatch,
                project_compile_response,
                refresh_refusal,
            )

            result = item.get("result")
            if not isinstance(result, dict) or not result:
                if not counted_success:
                    continue
                result = item["result"] = {
                    "success": False,
                    "error": "invalid_batch_compile_result",
                    "data": {"compilation": None},
                }
            params = command.get("params")
            requested = params.get("compile_id") if aligned and compile_requested(params) else None
            nested = result.get("result")
            confirmed = (
                confirmed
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
                    and compile_requested(params)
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
        if tool == "manage_script" and takes_script_receipt(
            command.get("tool"), command.get("params") or {}
        ):
            from models.unity_response import script_delivery_unconfirmed
            from services.script_member_checks import script_member_failure

            if not counted_success and ("result" not in item or item.get("notExecuted") is True):
                # Native exceptions and admission refusals supply no write receipt.
                continue
            failure = {"success": False, "error": "unconfirmed_script_result"}
            if (
                aligned
                and in_scope
                and ("attemptedCount" not in data or type(item.get("callSucceeded")) is bool)
                and not any(
                    script_delivery_unconfirmed(frame) for frame in (original_envelope, reply)
                )
            ):
                failure = script_member_failure(
                    command["tool"],
                    command["params"],
                    item.get("result"),
                    row=item,
                    outcome=outcome,
                )
            if failure:
                item["result"] = failure
            if failure or counted_success and item.get("callSucceeded") is False:
                _fail_member(reply, item, outcome)
                recount = True
            continue
        if tool in JOB_COMMANDS:
            from services.compile_projection import COMPILE_ADDRESS_FIELDS

            # Native routing hints belong to the checked body. Neither the
            # row nor an indexed outcome may add its own command or target.
            for frame in (item, outcome):
                if isinstance(frame, dict):
                    for field in COMPILE_ADDRESS_FIELDS | _BATCH_ADDRESS_FIELDS:
                        frame.pop(field, None)
            result = item.get("result")
            if not isinstance(result, dict) or not result:
                if not counted_success:
                    continue
                checked = {"success": False, "error": "Unaligned job receipt"}
            elif failure := delivery_failure(tool, result):
                checked = _job_failure_diagnostic(failure, command.get("params"))
            elif not confirmed or not confirmed_test_dispatch(item):
                checked = {"success": False, "error": "Unaligned job receipt"}
            else:
                checked = checked_job_receipt(item["tool"], command.get("params"), result)
            if not isinstance(checked, dict) or checked.get("success") is False:
                item["result"] = checked
                if counted_success:
                    _fail_member(reply, item, outcome)
                    recount = True
            continue
        if tool in ("get_test_job", "cancel_test_job"):
            from services.test_selectors import normalize_requested_job, test_observation_member

            if not counted_success:
                continue
            checked = normalize_requested_job(
                item.get("result"),
                command.get("params") or {} if aligned else {},
                command=tool,
            )
            if checked.get("success") is True and not test_observation_member(
                item, checked, outcome, in_scope=in_scope, aligned=aligned
            ):
                checked = {"success": False, "error": "invalid_job_observation_response"}
            if checked.get("success") is not True:
                item["result"] = checked
                _fail_member(reply, item, outcome)
                recount = True
            continue
        if tool != "capture_ui_snapshot":
            if counted_success and not (
                confirmed and _generic_member_confirmed(item, tool, command.get("params"))
            ):
                item["result"] = {"success": False, "error": "invalid_batch_member_result"}
                _fail_member(reply, item, outcome)
                recount = True
            continue
        params = command.get("params") or {}
        if "error" in item:
            # A handler exception carries raw native text.
            item["error"] = snapshot_failure(None)[1]
        if "result" not in item and not counted_success:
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
        result = item.get("result")
        diagnostic = aligned and isinstance(result, dict) and result.get("success") is False
        checked = checked_snapshot_reply(
            result if aligned_map and (confirmed or diagnostic) else None,
            framework=params.get("framework") or "",
            max_nodes=budget,
            identity_map=params.get("identity_map"),
            component_type=component_type if isinstance(component_type, str) else None,
        )
        item["result"] = checked
        if checked.get("success") is True or not counted_success:
            continue
        _fail_member(reply, item, outcome)
        recount = True
    if reply.get("success") is True and (
        len(results) != len(commands)
        or any(
            not isinstance(item, dict) or item.get("callSucceeded") is not True for item in results
        )
    ):
        # An excluded slot must not become an attempted failure merely to
        # invalidate the parent's contradictory claim that everything ran.
        _fail_batch(reply)
        recount = recount or not results or bool(data.get("callSuccessCount"))
    if recount:
        _recount_attempts(data, commands, results, outcomes, checked_slots)
    return _without_batch_addresses(
        reply, preserve_lookup=preserve_lookup, commands=commands, instance=instance
    )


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
    totals = None
    if data.get("executionStatus", "completed") in ("completed", "partial") and (
        "attemptedCount" not in data or type(data["attemptedCount"]) is int
    ):
        totals = _attempt_totals(
            commands, results, outcomes, data.get("attemptedCount"), checked_slots
        )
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
    _fail_batch(reply)


def _fail_batch(reply):
    if reply.get("success") is True:
        reply["success"] = False
        reply.pop("message", None)
        reply["error"] = "One or more commands failed."

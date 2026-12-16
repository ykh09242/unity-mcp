"""Validate ordered native batch preview receipts shared by MCP and the CLI."""

import re
from typing import Any

from core.batch_limits import ABSOLUTE_MAX_COMMANDS_PER_BATCH
from services.addressable_snapshot import SNAPSHOT_ACTIONS, SNAPSHOT_BATCH_ERROR
from services.declared_action_contracts import PREFAB_CHECKPOINT_CONTRACTS


# ReadEnvelope in BatchExecute.cs reports these messages without a separate reason code.
_BATCH_INPUT_REJECTION = "One or more commands failed validation."
_BATCH_CAP_REJECTION = re.compile(
    r"A maximum of ([1-9][0-9]{0,3}) commands are allowed per batch "
    rf"\(configurable in MCP Tools window, hard max {ABSOLUTE_MAX_COMMANDS_PER_BATCH}\)\."
)


def _invalid_batch_preview_is_exact(
    error: str, data: dict[str, Any], items: list[dict[str, Any]], commands: list[dict[str, Any]]
) -> bool:
    """Recognize whole-envelope rejection before any child could have started."""
    counts = {"requestedCount": len(items), "attemptedCount": 0, "notRunCount": len(items)}
    if (
        data.get("executionStatus") != "not_started"
        or data.get("rollbackPerformed") is not False
        or data.get("preview") is not None
        or any(
            type(data.get(key)) is not int or data[key] != count for key, count in counts.items()
        )
    ):
        return False
    outcomes = data.get("outcomes")
    if not isinstance(outcomes, list) or len(outcomes) != len(items):
        return False
    for outcome, item in zip(outcomes, items):
        if (
            not isinstance(outcome, dict)
            or type(outcome.get("index")) is not int
            or type(outcome.get("toolTruncated")) is not bool
            or outcome
            != {
                "index": item["index"],
                "tool": item["tool"],
                "toolTruncated": item["toolTruncated"],
                "state": "not_run",
                "reason": "invalid_batch",
            }
            or item["reason"] != "invalid_batch"
        ):
            return False

    # A configured cap refusal has no legacy child diagnostics. ReadEnvelope
    # otherwise reports only rejected input members, in their original order.
    if "results" not in data:
        cap = _BATCH_CAP_REJECTION.fullmatch(error)
        return (
            cap is not None
            and int(cap[1]) < len(commands)
            and not {
                "callSuccessCount",
                "callFailureCount",
                "parallelRequested",
                "parallelApplied",
                "maxParallelism",
            }.intersection(data)
        )
    results = data["results"]
    call_success_count = data.get("callSuccessCount")
    call_failure_count = data.get("callFailureCount")
    if (
        error != _BATCH_INPUT_REJECTION
        or not isinstance(results, list)
        or not 1 <= len(results) <= len(commands)
        or type(call_success_count) is not int
        or call_success_count != 0
        or type(call_failure_count) is not int
        or call_failure_count != len(results)
        or data.get("parallelApplied") is not False
    ):
        return False

    # The server already normalized the member envelopes. Native ReadEnvelope can
    # still reject a caller-scoped action, while a handler exception can also
    # have a tool/error row. Match the native input error and consume each member
    # at most once using the original tool spelling.
    scoped_members = (
        (
            command["tool"],
            SNAPSHOT_BATCH_ERROR
            if action.lower() in SNAPSHOT_ACTIONS
            else "Each prefab workflow step requires its own receipt and project binding.",
        )
        for command in commands
        if command["tool"].lower() == "manage_addressables"
        and isinstance(action := command.get("params", {}).get("action"), str)
        and (action.lower() in PREFAB_CHECKPOINT_CONTRACTS or action.lower() in SNAPSHOT_ACTIONS)
    )
    return all(
        isinstance(row, dict)
        and set(row) == {"tool", "callSucceeded", "error"}
        and row["callSucceeded"] is False
        and (row["tool"], row["error"]) in scoped_members
        for row in results
    )


def preview_reply_is_exact(
    reply: Any, commands: list[dict[str, Any]], scope: str = "action_names"
) -> bool:
    """Check the dedicated peer's ordered receipt against the requested validation scope."""
    if not isinstance(reply, dict) or type(reply.get("success")) is not bool:
        return False
    data = reply.get("data")
    validation = data.get("validation") if isinstance(data, dict) else None
    if not isinstance(validation, dict) or set(validation) != {
        "contractVersion",
        "validateOnly",
        "scope",
        "complete",
        "valid",
        "items",
    }:
        return False
    if (
        type(validation["contractVersion"]) is not int
        or validation["contractVersion"] != 1
        or validation["validateOnly"] is not True
    ):
        return False
    if type(validation["complete"]) is not bool or type(validation["valid"]) is not bool:
        return False
    items = validation["items"]
    if not isinstance(items, list) or len(items) != len(commands):
        return False
    allowed_reasons = {
        "valid": {"ok"},
        "incomplete": {"action_validation_unavailable"},
        "rejected": {
            "invalid_batch",
            "batch_disabled",
            "unknown_command",
            "resource_disabled",
            "tool_disabled",
            "invalid_action",
            "missing_action",
            "unsupported_action",
            "action_moved",
            "invalid_gameobject_input",
        },
    }
    if scope == "targets":
        allowed_reasons["incomplete"] = {
            "unsupported_target_preview",
            "dependent_target",
            "synchronous_hash_budget_exceeded",
            "target_changed_during_preparation",
            "editor_not_stable",
            "editor_compiling",
            "editor_importing",
            "native_job_active",
            "recovery_required",
            "prepare_prefab_plan_first",
            "directory_move_not_modeled",
            "destination_parent_not_present",
            "concrete_instance_id_required",
            "unsupported_parameters",
        }
        allowed_reasons["rejected"] = {"invalid_parameters_or_target", "invalid_batch"}
    for index, (item, command) in enumerate(zip(items, commands)):
        if not isinstance(item, dict) or set(item) != {
            "index",
            "tool",
            "toolTruncated",
            "status",
            "reason",
        }:
            return False
        if (
            type(item["index"]) is not int
            or item["index"] != index
            or type(item["toolTruncated"]) is not bool
        ):
            return False
        raw_name = command["tool"].encode("utf-16-le", errors="surrogatepass")
        expected_name = raw_name[:256].decode("utf-16-le", errors="surrogatepass")
        if (
            type(item["tool"]) is not str
            or item["tool"] != expected_name
            or item["toolTruncated"] != (len(raw_name) > 256)
        ):
            return False
        status, reason = item["status"], item["reason"]
        if (
            type(status) is not str
            or type(reason) is not str
            or reason not in allowed_reasons.get(status, set())
        ):
            return False
    complete = all(item["status"] != "incomplete" for item in items)
    valid = all(item["status"] == "valid" for item in items)
    if any(item["reason"] == "invalid_batch" for item in items):
        # Older peers label a pre-scope rejection as action_names even for targets.
        # They still have to prove the entire ordered batch was never started.
        error = reply.get("error")
        return (
            (
                validation["scope"] == scope
                or scope == "targets"
                and validation["scope"] == "action_names"
            )
            and validation["complete"] is True
            and validation["valid"] is False
            and reply["success"] is False
            and isinstance(error, str)
            and reply.get("code", error) == error
            and _invalid_batch_preview_is_exact(error, data, items, commands)
        )
    if validation["scope"] != scope:
        return False
    if scope == "targets":
        guard = data.get("preview")
        if not valid:
            if guard is not None:
                return False
        elif (
            not isinstance(guard, dict)
            or set(guard) != {"contractVersion", "commandsHash", "revisions", "signature"}
            or type(guard["contractVersion"]) is not int
            or guard["contractVersion"] != 1
            or not isinstance(guard["revisions"], list)
            or len(guard["revisions"]) != len(commands)
            or any(
                not isinstance(value, str) or len(value) != 44
                for value in [guard["commandsHash"], guard["signature"], *guard["revisions"]]
            )
        ):
            return False
    return (
        validation["complete"] == complete
        and validation["valid"] == valid
        and reply["success"] == valid
    )

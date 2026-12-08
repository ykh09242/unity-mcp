"""Server-side reply checks that also hold for members of a native batch."""

from __future__ import annotations

from typing import Any

from models.ui_snapshots import checked_snapshot_reply, snapshot_failure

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


def direct_only_member(tool: object, params: object) -> str | None:
    """Name a batch member that must be called on its own, if any."""
    action = params.get("action") if isinstance(params, dict) else None
    if isinstance(tool, str) and (tool, action) in DIRECT_ONLY_READS:
        return f"{tool} {action}"
    return None


def check_batch_members(reply: Any, commands: list[dict[str, Any]]) -> Any:
    """Apply the standalone capture_ui_snapshot checks to each batched capture."""
    data = reply.get("data") if isinstance(reply, dict) else None
    results = data.get("results") if isinstance(data, dict) else None
    outcomes = data.get("outcomes") if isinstance(data, dict) else None
    if not isinstance(results, list) or not isinstance(outcomes, list):
        return reply
    for index, command in enumerate(commands[: len(results)]):
        item = results[index]
        outcome = outcomes[index] if index < len(outcomes) else None
        # Validation-failure envelopes list only failing members, so a row is
        # used only when its tool and outcome index match this command.
        if (
            command.get("tool") != "capture_ui_snapshot"
            or not isinstance(item, dict)
            or item.get("tool") != "capture_ui_snapshot"
            or not isinstance(outcome, dict)
            or outcome.get("index") != index
            or item.get("notExecuted") is True
        ):
            continue
        params = command.get("params") or {}
        if "result" not in item:
            # A handler exception carries raw native text.
            if "error" in item:
                item["error"] = snapshot_failure(None)[1]
            continue
        # The Editor reads only these exact spellings for this tool.
        component_type = params.get("component_type")
        checked = checked_snapshot_reply(
            item["result"],
            identity_map=params.get("identity_map") is not None,
            component_type=component_type if isinstance(component_type, str) else None,
        )
        item["result"] = checked
        if checked.get("success") is True or item.get("callSucceeded") is not True:
            continue
        # The Editor counted this capture as succeeded before the server checks.
        # Later members already ran, even with fail_fast.
        item["callSucceeded"] = False
        outcome["state"] = "failed"
        outcome["reason"] = "result_validation_failed"
        for key, change in (("callSuccessCount", -1), ("callFailureCount", 1)):
            if isinstance(data.get(key), int):
                data[key] += change
        if reply.get("success") is True:
            reply["success"] = False
            reply.pop("message", None)
            reply["error"] = "One or more commands failed."
    return reply

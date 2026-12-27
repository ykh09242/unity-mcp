"""Read-only recovery for a missing executing batch, independent of member receipts."""

from cli.utils.project_context import exact_hash
from services.batch_member_checks import batch_not_dispatched, requested_batch_reads
from models.unity_response import result_delivery_uncertain, start_was_refused


def incomplete_batch(result, raw, params):
    """Check the original success flags before normalization can erase a malformed value."""
    if batch_not_dispatched(result, raw):
        return None
    if isinstance(result, dict) and start_was_refused(result):
        return None
    if (
        not isinstance(result, dict)
        or type(result.get("success")) is not bool
        or any(
            isinstance(layer, dict) and "success" in layer and type(layer["success"]) is not bool
            for layer in (raw, raw.get("result"))
        )
    ):
        return "malformed"
    data = result.get("data")
    if result_delivery_uncertain(data):
        rows = data.get("results")
        commands = params.get("commands")
        if not isinstance(commands, list) or not isinstance(rows, list) or not rows:
            return "lost"
        # An empty object or a foreign row is not a partial receipt. Do not
        # let one retain an unverified summary target or impossible totals.
        if len(rows) > len(commands) or any(
            not isinstance(row, dict)
            or not isinstance(command, dict)
            or not isinstance(row.get("tool"), str)
            or row["tool"] != command.get("tool")
            for row, command in zip(rows, commands)
        ):
            return "lost"
        for key in ("attemptedCount", "notRunCount", "callSuccessCount", "callFailureCount"):
            if key in data and (type(data[key]) is not int or not 0 <= data[key] <= len(commands)):
                return "lost"
        if data.get("attemptedCount", len(rows)) != len(rows):
            return "lost"
    return None


def missing_batch_reply(params, instance, failure=None):
    """A submitted address is a possible read, never proof that a slot ran."""
    result = failure or {
        "success": False,
        "error": "Batch outcome unknown. Inspect the original Editor before retrying.",
        "data": {"reason": "outcome_unknown"},
    }
    # Retain transport diagnostics, never a second target, a count or an
    # actionable field from an incomplete handler response.
    data = {
        k: v
        for k, v in result["data"].items()
        if k
        in {
            "reason",
            "command",
            "phase",
            "cause",
            "session_id",
            "command_id",
            "execution",
            "retry_safe",
            "native_resume_state",
            "dispatch",
            "outcome",
        }
    }
    if exact_hash(instance):
        data["unity_instance"] = instance
        if reads := requested_batch_reads(params.get("commands")):
            data["possible_reads"] = reads
    envelope = {k: v for k, v in result.items() if k in {"error", "hint", "execution_receipt"}}
    return {**envelope, "success": False, "data": data}

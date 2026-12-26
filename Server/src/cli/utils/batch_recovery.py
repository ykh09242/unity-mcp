"""Read-only recovery for a missing executing batch, independent of member receipts."""

from cli.utils.project_context import exact_hash
from services.batch_member_checks import requested_test_job_id
from services.execution_receipt_identity import HEX_ID
from models.unity_response import result_delivery_uncertain, start_was_refused


def incomplete_batch(result, raw):
    """Check the original success flags before normalization can erase a malformed value."""
    for envelope in (raw, result):
        receipt = envelope.get("execution_receipt") if isinstance(envelope, dict) else None
        if isinstance(receipt, dict) and receipt.get("status") == "not_dispatched":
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
        if not isinstance(rows, list) or not any(isinstance(row, dict) for row in rows):
            return "lost"
    return None


def _compile_id(command):
    if not isinstance(command, dict) or str(command.get("tool")).lower() != "refresh_unity":
        return None
    params = command.get("params")
    if not isinstance(params, dict):
        return None
    modes = [value for key, value in params.items() if key.rstrip("_") == "compile"]
    if not modes or any(not isinstance(v, str) or v.lower() != "request" for v in modes):
        return None
    requested = params.get("compile_id")
    return requested if isinstance(requested, str) and HEX_ID.fullmatch(requested) else None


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
        commands = params.get("commands")
        reads = []
        for index, command in enumerate(commands if isinstance(commands, list) else []):
            if job_id := requested_test_job_id(command):
                reads.append({"index": index, "tool": "get_test_job", "job_id": job_id})
            elif compile_id := _compile_id(command):
                reads.append({"index": index, "tool": "get_compile_job", "compile_id": compile_id})
        if reads:
            data["possible_reads"] = reads
    envelope = {k: v for k, v in result.items() if k in {"error", "hint", "execution_receipt"}}
    return {**envelope, "success": False, "data": data}

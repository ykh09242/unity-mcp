"""Bind a compile observation to its originating Editor before publishing a verdict."""

from models.unity_response import parse_editor_target, result_delivery_uncertain, start_was_refused
from services.execution_receipt_identity import HEX_ID, PROJECT_HASH


def _target_layers(envelope):
    if isinstance(envelope, dict):
        for layer in (envelope, envelope.get("result")):
            if isinstance(layer, dict):
                yield layer
                if isinstance(layer.get("data"), dict):
                    yield layer["data"]


def compile_targets_agree(instance, *envelopes, expected_generation=None):
    """Allow absent legacy targets, but bind supplied ones to the negotiated Editor."""
    names, projects, generations = set(), set(), set()
    if expected_generation is not None:
        generations.add(expected_generation)

    def accept(target):
        if not isinstance(target, str) or not target:
            return False
        name, _, suffix = target.rpartition("@")
        if PROJECT_HASH.fullmatch(suffix.lower()):
            projects.add(suffix.lower())
        elif requested_project:
            return False
        else:
            name = target
        if name:
            names.add(name)
        return len(names) <= 1 and len(projects) <= 1

    requested_project = False
    if instance is not None and not accept(instance):
        return False
    requested_project = bool(projects)
    for envelope in envelopes:
        for value in _target_layers(envelope):
            if "unity_instance" in value and not accept(value["unity_instance"]):
                return False
            if "editor_target" in value:
                target = parse_editor_target(value)
                if target is None or not accept(target[0]):
                    return False
                generations.add(target[1])
    return len(generations) <= 1


def compile_editor_target(envelope):
    """Keep only the checked Editor identity across reads, independent of wrapper shape."""
    for layer in _target_layers(envelope):
        if target := parse_editor_target(layer):
            return {"instance": target[0], "generation": target[1]}
    return None


def bind_compile_envelope(result, raw_result, instance, *, observation=False):
    """Keep an explicit identity failure if transport normalization hid a conflict."""
    if not isinstance(result, dict):
        return result
    if compile_targets_agree(instance, raw_result, result):
        # The next read compares generations across replies. Preserve a target
        # carried only by the discarded wrapper, outside the strict job schema.
        if "editor_target" not in result and not parse_editor_target(result.get("data")):
            if target := compile_editor_target(raw_result):
                return {**result, "editor_target": target}
        return result
    if observation:
        return {"success": False, "error": "compile_editor_identity_unverified"}
    return {**result, "editor_target": None}


def _compile_evidence(data, params, instance, uncertain):
    from services.tools.get_compile_job import (
        compile_follow_up,
        observed_compile_cycle,
        parse_compile_job,
        unknown_compile_job,
    )

    observed = data.get("compilation")
    compile_id = params.get("compile_id")
    if "compile_id" not in params and isinstance(observed, dict):
        # The native handler can issue its own ID when the request omits one.
        compile_id = observed.get("compile_id")
    if not isinstance(compile_id, str) or not HEX_ID.fullmatch(compile_id):
        return {}

    # Older uncertain replies can carry a partial tracking observation without
    # a schema. Preserve the observation for recovery, never as proof of a cycle.
    legacy = uncertain and isinstance(observed, dict) and "schema_version" not in observed
    value = {"schema_version": "unity-mcp/compile_job@1", **observed} if legacy else observed
    job = parse_compile_job(
        value, compile_id, last_successful_compilation=data.get("last_successful_compilation")
    )
    if "compile_id" not in params and "evidence_diagnostics" in job:
        return {}
    if uncertain and (
        not isinstance(observed, dict)
        or observed.get("compile_id") != compile_id
        or "evidence_diagnostics" in job
    ):
        job = unknown_compile_job(compile_id, "observation_unavailable")
        legacy = False
    return {
        "compilation": observed if legacy else job,
        "compilation_goal_satisfied": not legacy and observed_compile_cycle(job),
        "follow_up": compile_follow_up(job, instance),
    }


# Neither a second spelling nor an old follow-up may rebind a request.
COMPILE_ADDRESS_FIELDS = {
    "job_id",
    "jobId",
    "compile_id",
    "compileId",
    "compilation",
    "ownership",
    "next_read",
    "next_call",
    "next_command",
    "next_action",
    "follow_up",
    "unity_instance",
    "lookup",
    "compilation_goal_satisfied",
    "source_revision_confirmed",
}


def refresh_refusal(envelope):
    """Return the refusing frame, before unwrapping can discard it."""
    for layer in _target_layers(envelope):
        if start_was_refused({"data": layer}):
            return layer
    if isinstance(envelope, dict):
        for frame in (envelope, envelope.get("result")):
            if not isinstance(frame, dict) or frame.get("success") is not False:
                continue
            data = frame.get("data")
            # AlreadyTracked is a successful observation with the same two false flags.
            if (
                isinstance(data, dict)
                and data.get("reason")
                in ("native_job_active", "recovery_required", "preexisting_compile")
                and data.get("compile_requested") is False
                and data.get("refresh_triggered") is False
            ):
                return data
    return None


def _uncertain_delivery(layer):
    return layer.get("dispatch") == "unknown" or result_delivery_uncertain(layer)


def compile_observation_confirmed(*envelopes):
    """A completed read needs both protocol frames and uncontradicted delivery.

    A ledger's own status or unknown outcome is business data, not transport status.
    Dispatch markers can appear on either frame or directly in its data.
    """
    from services.test_selectors import completed_envelope

    for envelope in envelopes:
        if not completed_envelope(envelope):
            return False
        handler = envelope.get("result")
        if isinstance(handler, dict) and not completed_envelope(handler):
            return False
        if any(
            start_was_refused({"data": layer}) or _uncertain_delivery(layer)
            for layer in _target_layers(envelope)
        ):
            return False
    return True


def checked_compile_observation(result, raw_result):
    """Retain genuine read errors, never a successful job from a failed read."""
    if isinstance(result, dict) and result.get("success") is False and "result" not in result:
        return result
    if compile_observation_confirmed(raw_result, result):
        return result
    # Raw callers also read legacy progress. Keep that notification only if it
    # has no job or source evidence and the enclosing transport succeeded.
    if isinstance(result, dict) and result.get("_mcp_status") == "pending":
        data = result.get("data")
        progress = {key: value for key, value in result.items() if key != "_mcp_status"}
        outer = (
            {key: value for key, value in raw_result.items() if key != "result"}
            if raw_result is not result
            else {}
        )
        if (
            isinstance(data, dict)
            and data.get("state") in ("requested", "running")
            and data.keys() <= {"state", "progress", "message"}
            and progress.keys() <= {"success", "message", "data"}
            and compile_observation_confirmed(outer, progress)
        ):
            return result
    return {"success": False, "error": "invalid_job_observation_response"}


def bind_refresh_dispatch(result, raw_result):
    """A successful handler cannot override transport refusal or uncertain delivery."""
    from services.test_selectors import completed_envelope

    if not isinstance(result, dict) or not isinstance(raw_result, dict):
        return result
    # Either protocol envelope may carry dispatch metadata directly or under data.
    layers = tuple(_target_layers(raw_result))
    refused = refresh_refusal(raw_result)
    uncertain = any(_uncertain_delivery(layer) for layer in layers)
    nested = raw_result.get("result")
    if (
        result.get("success") is False
        and refused is None
        and result.get("isError", False) is False
        and result.get("status") in (None, "success")
        and result.get("_mcp_status") in (None, "complete")
        and (
            not isinstance(nested, dict)
            or (completed_envelope(raw_result) and nested.get("success") is not True)
        )
    ):
        # A delivered negative handler may carry a retained observation. A failed
        # outer frame cannot establish delivery, even when the handler also failed.
        data = result.get("data")
        if uncertain and not result_delivery_uncertain(data):
            data = dict(data) if isinstance(data, dict) else {}
            return {**result, "data": {**data, "reason": "outcome_unknown"}}
        return result
    if (
        refused is None
        and not uncertain
        and all(
            completed_envelope(frame)
            for frame in (raw_result, nested, result)
            if isinstance(frame, dict)
        )
    ):
        return result

    # Copy only the bounded response. Never reintroduce a discarded handler's job.
    data = result.get("data")
    data = dict(data) if isinstance(data, dict) else {}
    for key in COMPILE_ADDRESS_FIELDS:
        data.pop(key, None)
    if refused is not None:
        data["dispatch"] = "not_dispatched"
        reason = refused.get("reason")
        if isinstance(reason, str) and reason:
            data["reason"] = reason
        error = "refresh_not_dispatched"
    else:
        data["reason"] = "outcome_unknown"
        error = "refresh_outcome_unknown"
    if any("compilation" in layer or "compilation_goal_satisfied" in layer for layer in layers):
        data.update(compilation_goal_satisfied=False, source_revision_confirmed=False)
    existing_error = result.get("error")
    return {
        **{k: v for k, v in result.items() if k not in COMPILE_ADDRESS_FIELDS and k != "result"},
        "success": False,
        "error": existing_error if isinstance(existing_error, str) and existing_error else error,
        "data": data,
    }


def project_compile_response(result, params, instance, *envelopes, uncertain=False):
    """Project only the live acknowledgement. Retained receipt bytes stay untouched."""
    if not isinstance(result, dict):
        return result
    result = bind_refresh_dispatch(result, result)
    if not compile_targets_agree(instance, result, *envelopes):
        # Retain dispatch status but never use another Editor's cycle or readiness target.
        data = result.get("data")
        data = dict(data) if isinstance(data, dict) else {}
        data.pop("editor_target", None)
        result = {
            **{
                key: value
                for key, value in result.items()
                if key not in ("result", "editor_target")
            },
            "data": {**data, "compilation": None},
        }
        uncertain = True
    # Explicit outer success can leave a second handler copy in either result
    # or result.data. Keep one source of evidence and only unrelated acknowledgements.
    nested = result.get("result")
    if isinstance(nested, dict) and (
        isinstance(nested.get("data"), dict) or nested.keys() & COMPILE_ADDRESS_FIELDS
    ):
        result = {key: value for key, value in result.items() if key != "result"}
        inner = nested.get("data")
        acknowledgement = {
            key: value
            for key, value in nested.items()
            if key not in COMPILE_ADDRESS_FIELDS
            and key not in ("data", "result", "success", "error", "status", "execution_receipt")
        }
        if "data" not in result and nested.get("success", True) is True:
            result["data"] = (
                inner
                if isinstance(inner, dict)
                else {key: value for key, value in nested.items() if key in COMPILE_ADDRESS_FIELDS}
            )
        if isinstance(result.get("data"), dict):
            result["data"] = {**acknowledgement, **result["data"]}
    detail = result.get("data")
    data = dict(detail) if isinstance(detail, dict) else {}
    uncertain = uncertain or result_delivery_uncertain(data)
    # Legacy peers may acknowledge only the refresh. Keep that payload intact.
    if not uncertain and not (data.keys() | result.keys()) & COMPILE_ADDRESS_FIELDS:
        return result
    if detail is not None and not isinstance(detail, dict):
        data["detail"] = detail
    projected = {key: value for key, value in data.items() if key not in COMPILE_ADDRESS_FIELDS}
    projected.update(compilation_goal_satisfied=False, source_revision_confirmed=False)
    receipt = result.get("execution_receipt")
    refused = isinstance(receipt, dict) and receipt.get("status") == "not_dispatched"
    if not refused and not start_was_refused(result):
        projected.update(_compile_evidence(data, params, instance, uncertain))
    return {
        **{key: value for key, value in result.items() if key not in COMPILE_ADDRESS_FIELDS},
        "data": projected,
    }

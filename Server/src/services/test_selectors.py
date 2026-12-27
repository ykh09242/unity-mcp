"""Validate Unity test filters before any source refresh or Editor command."""

import json
import re


TERMINAL_TEST_STATUSES = frozenset({"succeeded", "failed", "cancelled", "inconclusive"})
LEGACY_TEST_CONTROL_REFUSAL = "unsupported_native_test_control"


def lost_test_job_read(data):
    """Only used for a get_test_job reply; native interruption payloads omit command."""
    return (
        isinstance(data, dict)
        and data.get("reason") == "outcome_unknown"
        and data.get("command", "get_test_job") == "get_test_job"
        and data.get("cause")
        in (None, "disconnected", "timeout", "send_cancelled", "transport_error")
    )


def checked_test_job_observation(response: dict, requested: str) -> dict:
    """Bind a successful read to its requested job before consuming any evidence."""
    if response.get("success") is not False:
        data = response.get("data")
        if not isinstance(data, dict) or data.get("job_id") != requested:
            return {
                "success": False,
                "code": "job_observation_identity_mismatch",
                "error": "The Editor did not confirm the requested test job identity.",
                "data": {"job_id": requested, "reason": "job_observation_identity_mismatch"},
            }
        if delivery_unconfirmed(response) or not native_control_matches(data):
            return {
                "success": False,
                "error": "invalid_job_observation_response",
                "data": {"job_id": requested},
            }
    return response


def native_control_matches(data):
    """Accept an older job without control, but never borrow another job's release."""
    control = data.get("native_control")
    if control is None:
        return True
    if not isinstance(control, dict) or not control:
        return False
    versioned = "version" in control
    if versioned and (type(control["version"]) is not int or control["version"] != 1):
        return False
    # Older replies can expose just the cleanup flag. A versioned control
    # always carries its own identity, even before native execution begins.
    if versioned or "job_id" in control:
        job_id = data.get("job_id")
        if not isinstance(job_id, str) or not job_id.strip() or control.get("job_id") != job_id:
            return False
    if any(
        key in control and type(control[key]) is not bool
        for key in ("released", "observation_lost", "ambiguous", "native_invoked", "final_witness")
    ):
        return False
    if "released" not in control:
        return not versioned and control.get("termination") in (
            "running",
            "cleanup_pending",
            "unknown",
            "not_started",
        )
    if not control["released"]:
        # Unreleased controls may legitimately describe lost observation. Keep
        # the native recovery instructions available to the caller.
        return True
    if control.get("observation_lost") or control.get("ambiguous"):
        return False
    if control.get("termination") == "not_started":
        return (
            data.get("status") in ("failed", "cancelled")
            and control.get("native_invoked") is False
            and control.get("final_witness") is False
            and not control.get("native_guid")
        )
    if not versioned:
        return (
            control.get("termination", "confirmed") == "confirmed"
            and control.get("final_witness", True)
            and control.get("native_invoked", True)
        )
    return (
        control.get("termination") == "confirmed"
        and control.get("final_witness") is True
        and control.get("native_invoked") is True
        and isinstance(control.get("native_guid"), str)
        and bool(control["native_guid"])
    )


_SELECTOR_KEYS = (
    ("testNames", "test_names"),
    ("groupNames", "group_names"),
    ("categoryNames", "category_names"),
    ("assemblyNames", "assembly_names"),
)
_QUOTED_OR_COMMENT = re.compile(
    r""""(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|//[^\r\n]*|/\*.*?\*/""", re.DOTALL
)


def native_run_mode(
    mode: str, *, scene_save_policy: str | None, case_id: str | None, snapshot: str | None
) -> str | dict:
    # Old Editors reject a structured mode before starting work. Optional
    # top-level fields alone could be ignored and fall back to a legacy save.
    options = {
        key: value
        for key, value in {
            "scene_save_policy": scene_save_policy,
            "case_id": case_id,
            "snapshot": snapshot,
        }.items()
        if value is not None
    }
    return {"name": mode, **options} if options else mode


def bind_test_start(params, session_id):
    """Put the identity in the guarded mode envelope so older Editors refuse it."""
    from models.mutation_id import new_mutation_token

    mode = params.get("mode", "EditMode")
    options = dict(mode) if isinstance(mode, dict) else {"name": mode}
    if "job_id" not in options and "job_session" not in options:
        options.update(job_id=new_mutation_token(), job_session=session_id)
    return {**params, "mode": options}


class TestCapabilityUnavailable(ValueError):
    def refusal(self):
        return {
            "success": False,
            "error": "test_job_capability_unavailable",
            "data": {
                "command": "run_tests",
                "dispatch": "not_dispatched",
                "test_job_created": False,
            },
        }


def completed_envelope(reply):
    """Check a single protocol envelope before using its result as positive evidence."""
    return (
        isinstance(reply, dict)
        and reply.get("success", True) is True
        and reply.get("isError", False) is False
        and reply.get("status") in (None, "success")
        and reply.get("_mcp_status") in (None, "complete")
        and not reply.get("error")
    )


def confirmed_job_observation(reply, checked=None):
    """A wrapper can omit the job ID but cannot contradict the handler's payload."""
    if not confirmed_test_dispatch(reply):
        return False
    nested = reply.get("result")
    handler = nested if isinstance(nested, dict) else reply
    if handler is not reply and not confirmed_test_dispatch(handler):
        return False
    # For a batch row the result may itself be a transport envelope. Its
    # normalized handler has already passed this check independently.
    data = (checked if checked is not None else handler).get("data")
    outer = reply.get("data")
    if isinstance(data, dict) and not native_control_matches(data):
        return False
    if not isinstance(outer, dict) or outer is data:
        return True
    if "job_id" in outer and (
        not isinstance(data, dict) or "job_id" not in data or outer["job_id"] != data["job_id"]
    ):
        return False
    if "native_control" in outer:
        # A wrapper or batch row cannot contradict or replace the handler.
        return (
            isinstance(data, dict)
            and outer["native_control"] == data.get("native_control")
            and native_control_matches(
                {
                    "job_id": data.get("job_id"),
                    "status": data.get("status"),
                    "native_control": outer["native_control"],
                }
            )
        )
    return True


def test_observation_member(item, checked, outcome, *, in_scope, aligned):
    """Only a delivered observation can affect both the public row and desktop focus."""
    return (
        aligned
        and in_scope
        and "resultOmitted" not in item
        and item.get("toolTruncated", False) is False
        and item.get("notExecuted", False) is False
        and item.get("callSucceeded") is True
        and (outcome is None or outcome.get("state") == "succeeded")
        and checked.get("success") is True
        and confirmed_job_observation(item, checked)
    )


def _normalize_completed_probe(reply, error, *, command=None, job=False):
    """Keep a rejected outer or inner envelope from becoming a successful legacy observation."""
    from models.unity_response import normalize_unity_response

    normalized = normalize_unity_response(reply, command=command)
    if isinstance(normalized, dict) and normalized.get("success") is False:
        return normalized
    if job and not (confirmed_job_observation(reply) and confirmed_job_observation(normalized)):
        return {"success": False, "error": error}
    nested = reply.get("result") if isinstance(reply, dict) else None
    if (
        completed_envelope(reply)
        and (not isinstance(nested, dict) or completed_envelope(nested))
        and completed_envelope(normalized)
        and normalized.get("success") is True
    ):
        return normalized
    return {"success": False, "error": error}


def normalize_capability_probe(reply):
    error = "invalid_test_capability_response"
    normalized = _normalize_completed_probe(reply, error, command=("get_compile_job", {}))
    if normalized.get("success") is True:
        for envelope in (reply, reply.get("result")):
            if (
                isinstance(envelope, dict)
                and "source_freshness" in envelope
                and (
                    "source_freshness" not in normalized
                    or envelope["source_freshness"] != normalized["source_freshness"]
                )
            ):
                return {"success": False, "error": error}
    return normalized


def normalize_job_probe(reply):
    return _normalize_completed_probe(reply, "invalid_job_observation_response", job=True)


def normalize_requested_job(reply, params, *, command="get_test_job"):
    requested = params.get("job_id", params.get("jobId"))
    result = _normalize_completed_probe(
        reply, "invalid_job_observation_response", command=(command, params), job=True
    )
    if result.get("success") is True and (not isinstance(requested, str) or not requested.strip()):
        return {"success": False, "error": "invalid_requested_job_id"}
    return checked_test_job_observation(result, requested)


def legacy_test_capability(data, compile_id):
    if not isinstance(data, dict) or data.get("error"):
        return False
    if not data:
        return True
    # A legacy Editor returns the normal terminal ledger for the new, unowned probe ID.
    return (
        data.get("schema_version") == "unity-mcp/compile_job@1"
        and data.get("compile_id") == compile_id
        and data.get("state") == "finished"
        and data.get("outcome") == "unknown"
        and data.get("reason") == "result_unavailable"
    )


async def bind_supported_test_start(params, dispatch):
    """Negotiate ownership without refreshing source or changing a submitted source token."""
    import uuid

    mode = params.get("mode")
    if isinstance(mode, dict) and ("job_id" in mode or "job_session" in mode):
        return params
    compile_id = uuid.uuid4().hex
    try:
        reply = await dispatch(
            "get_compile_job", {"compile_id": compile_id, "observe_source": False}
        )
    except Exception as error:
        # Only an observation was attempted. Cancellation still propagates to the request owner.
        raise TestCapabilityUnavailable() from error
    metadata = normalize_capability_probe(reply)
    if metadata.get("success") is not True:
        raise TestCapabilityUnavailable()
    evidence = metadata.get("source_freshness")
    if evidence is None:
        if "source_freshness" not in metadata and legacy_test_capability(
            metadata.get("data"), compile_id
        ):
            return params
        raise TestCapabilityUnavailable()
    if not isinstance(evidence, dict) or evidence.get("status") not in (
        None,
        "observed_current",
        "stale",
        "unsupported",
    ):
        raise TestCapabilityUnavailable()
    supported = evidence.get("test_job_identity")
    if (
        supported is True
        and isinstance(evidence.get("session_id"), str)
        and evidence["session_id"].strip()
    ):
        return bind_test_start(params, evidence["session_id"])
    if (
        supported is False
        or supported is None
        and evidence.get("status") in ("observed_current", "unsupported")
    ):
        return params
    raise TestCapabilityUnavailable()


def result_delivery_uncertain(detail: object) -> bool:
    """A missing result can follow either an uncertain dispatch or verified completion."""
    return isinstance(detail, dict) and (
        detail.get("reason") == "outcome_unknown"
        or (
            detail.get("reason") == "response_payload_limit"
            and detail.get("execution") in ("completed", "unknown")
            and detail.get("retry_safe") is False
        )
        or (detail.get("dispatch") == "dispatched" and detail.get("outcome") == "unknown")
        or (
            detail.get("execution") == "completed"
            and detail.get("native_resume_state") == "completed"
        )
    )


def has_test_start_refusal(data):
    return isinstance(data, dict) and (
        data.get("test_job_created") is False
        or data.get("started") is False
        or data.get("execution") == "not_started"
        or data.get("dispatch") == "not_dispatched"
        or data.get("reason") == "command_not_dispatched"
    )


def _test_dispatch_blocked(frame):
    """These signals preclude retry and automatic inspection of even a reserved ID."""
    if not isinstance(frame, dict):
        return False
    receipt = frame.get("execution_receipt")
    return (
        frame.get("dispatch") == "unknown"
        or frame.get("execution") == "unknown"
        or frame.get("retry_safe") is False
        or isinstance(receipt, dict)
        and receipt.get("status") == "not_dispatched"
    )


def uncertain_test_dispatch(frame):
    """Uncertain delivery cannot prove either a started job or a clean refusal."""
    return isinstance(frame, dict) and (
        result_delivery_uncertain(frame)
        or frame.get("outcome") == "unknown"
        or _test_dispatch_blocked(frame)
        or frame.get("dispatch") == "dispatched"
        and frame.get("phase") == "result_delivery"
    )


def delivery_unconfirmed(frame):
    """Check delivery separately from a handler's business result, including partial batches."""
    return (
        not isinstance(frame, dict)
        or frame.get("_mcp_status") not in (None, "complete")
        or any(
            has_test_start_refusal(value) or uncertain_test_dispatch(value)
            for value in (frame, frame.get("data"))
        )
    )


def confirmed_test_dispatch(frame):
    """Validate the dispatch layer before consuming job or batch evidence."""
    return completed_envelope(frame) and not delivery_unconfirmed(frame)


def _contradicts_test_refusal(frame, *, allow_busy_job=False):
    return any(
        isinstance(value, dict)
        and (
            value.get("test_job_created", False) is not False
            or value.get("started") is True
            or uncertain_test_dispatch(value)
            # A busy handler may name the occupied job as diagnostic data. A
            # transport or bare legacy refusal cannot establish that distinction.
            or value.get("job_id") is not None
            and not (allow_busy_job and value is not frame)
        )
        for value in (frame, frame.get("data"))
    )


def can_retry_busy_test_start(handler):
    """Only an unaddressed native busy refusal can authorize another harness start."""
    data = handler.get("data")
    return (
        handler.get("success") is False
        and (handler.get("error") or handler.get("code")) == "tests_running"
        and isinstance(data, dict)
        and data.get("test_job_created") is False
        and data.get("dispatch") != "dispatched"
        and not _contradicts_test_refusal(handler)
    )


def normalize_test_start_envelope(reply):
    """Inspect both layers before an adapter discards a transport or handler marker.

    This policy is also loaded by the standalone harness. Only the two protocol
    envelopes own completion flags. Their data may also carry delivery evidence.
    """
    if not isinstance(reply, dict):
        return reply
    nested = reply.get("result")
    wrapped = isinstance(nested, dict)
    handler = nested if wrapped else reply
    frames = (reply, handler) if wrapped else (reply,)
    # A reserved job may be inspected after a lost result. Explicitly unknown
    # dispatch cannot authorize even that automatic poll, regardless of shape.
    if any(
        _test_dispatch_blocked(value) for frame in frames for value in (frame, frame.get("data"))
    ):
        return test_start_recovery(None)
    # A status-only error becomes success=False after the generic adapter has
    # discarded top-level evidence. Check it here while both copies are intact.
    status_only = not wrapped and "success" not in reply
    if status_only and reply.get("status") in (None, "success"):
        return test_start_recovery(None) if delivery_unconfirmed(reply) else reply
    if status_only or handler.get("success") is False:
        # A native refusal can authorize another start. Only a clean transport
        # can deliver that proof. Its status describes dispatch, not the handler.
        if wrapped and (
            "success" in reply
            or reply.get("status") != "success"
            or not confirmed_test_dispatch(reply)
            or _contradicts_test_refusal(reply)
        ):
            return test_start_recovery(None)
        if handler.get("_mcp_status") == "pending":
            return test_start_recovery(None)
        # A bare legacy error can also come from the transport's message fallback.
        error = handler.get("error")
        if not error and handler.get("status") is not None:
            error = handler.get("message")
        if (
            has_test_start_refusal(handler.get("data")) or error == LEGACY_TEST_CONTROL_REFUSAL
        ) and _contradicts_test_refusal(handler, allow_busy_job=error == "tests_running"):
            return test_start_recovery(None)
        return handler
    if not confirmed_job_observation(reply):
        return test_start_recovery(None)
    if "success" in handler:
        return handler
    if reply.get("status") == "success" or reply.get("success") is True:
        return {**handler, "success": True}
    return test_start_recovery(None)


def _same_test_target(instance, reported):
    if instance == reported:
        return True

    # Match full_hash without loading the server in the standalone harness.
    def project_hash(value):
        if isinstance(value, str) and len(value) <= 256:
            match = re.fullmatch(r"(?:[^\x00-\x1f\x7f]*@)?([0-9a-fA-F]{16})", value)
            if match:
                return match[1].lower()
        return None

    expected = project_hash(instance)
    return expected is not None and expected == project_hash(reported)


def project_test_start(reply, job_id, instance=None):
    """Keep a bound request observable through an uncertain or contradictory response."""
    reply = normalize_test_start_envelope(reply)
    if not isinstance(reply, dict) or type(reply.get("success")) is not bool:
        return test_start_recovery(job_id, instance)
    data = reply.get("data")
    data = data if isinstance(data, dict) else {}
    projected = reply.get("error") == "test_start_not_confirmed"
    if projected and not job_id:
        # A REST peer can bind the job after receiving an unbound legacy request.
        observed = data.get("job_id")
        if (
            isinstance(observed, str)
            and observed.strip()
            and data.get("ownership") == "requested"
            and data.get("next_read") == {"tool": "get_test_job", "job_id": observed}
            and _same_test_target(instance, data.get("unity_instance", instance))
        ):
            job_id = observed
    if has_test_start_refusal(reply) or has_test_start_refusal(data):
        # A contradictory success is neither an acknowledgement nor proof of non-dispatch.
        return test_start_recovery(job_id, instance) if projected or reply["success"] else reply
    if (
        reply["success"]
        and (
            not isinstance(data.get("job_id"), str)
            or not data["job_id"].strip()
            or job_id
            and data["job_id"] != job_id
        )
        or not reply["success"]
        and (
            projected
            or job_id
            and str(reply.get("error", "")).startswith("Failed to start test job:")
            or data.get("reason") == "outcome_unknown"
            and data.get("command") == "run_tests"
            or data.get("dispatch") == "dispatched"
            and data.get("phase") == "result_delivery"
        )
    ):
        recovery = test_start_recovery(job_id, instance)
        recovery["data"].update(
            {
                key: data[key]
                for key in (
                    "command_id",
                    "session_id",
                    "reason",
                    "phase",
                    "dispatch",
                    "observed",
                    "outcome",
                    "completion",
                )
                if key in data and not isinstance(data[key], (dict, list))
            }
        )
        return recovery
    return reply


def test_start_recovery(job_id, instance=None):
    data = {"ownership": "unavailable"}
    if job_id:
        data = {
            "job_id": job_id,
            "ownership": "requested",
            "next_read": {"tool": "get_test_job", "job_id": job_id},
        }
    if instance:
        data["unity_instance"] = instance
    return {"success": False, "error": "test_start_not_confirmed", "data": data}


def _classify_legacy_token(match: re.Match[str]) -> str:
    token = match[0]
    if token.startswith("/"):
        return " "
    # Only emptiness matters. Quotes or escapes valid only in single-quoted
    # strings necessarily contribute a non-whitespace character.
    try:
        content = json.loads('"' + token[1:-1] + '"', strict=False)
    except ValueError:
        return '"name"'
    return '"name"' if content.strip() else '""'


def _encoded_array(value: str) -> list | None:
    value = value.strip()
    if not (value.startswith("[") and value.endswith("]")):
        return None
    try:
        return json.loads(value)
    except (ValueError, RecursionError):
        # Json.NET also reads single-quoted strings, comments and trailing commas.
        # Replace whole quoted tokens first so literal comment/array syntax is data.
        classified = _QUOTED_OR_COMMENT.sub(_classify_legacy_token, value)
        classified = re.sub(r",\s*]", "]", classified)
        try:
            return json.loads(classified)
        except (ValueError, RecursionError):
            return None  # A bracketed literal, including a group-name regex.


def _has_names(value: object) -> bool:
    if isinstance(value, str):
        names = _encoded_array(value)
        if names is None:
            return bool(value.strip())
    elif isinstance(value, list):
        names = value
        if len(value) == 1:
            first = value[0]
            if isinstance(first, list):
                names = first
            elif isinstance(first, str):
                decoded = _encoded_array(first)
                if decoded is not None:
                    names = decoded
    else:
        return False
    return all(isinstance(name, str) for name in names) and any(name.strip() for name in names)


def is_test_cleanup(params: dict) -> bool:
    """Unity clears a job only for a true Boolean or its canonical string."""
    value = params.get("clear_stuck")
    return value is True or (isinstance(value, str) and value.strip().lower() == "true")


def validate_test_selectors(params: dict) -> str | None:
    """Match ToolParams' camel-case precedence and one level of legacy array wrapping."""
    if is_test_cleanup(params):
        return None
    if {"case_id", "caseId", "snapshot", "scene_save_policy", "sceneSavePolicy"} & params.keys():
        return (
            "Native test options must be fields of mode with its name, or use the run_tests tool."
        )
    options = params.get("mode")
    if isinstance(options, dict) and ("case_id" in options or "snapshot" in options):
        case_id, snapshot = options.get("case_id"), options.get("snapshot")
        if (
            not isinstance(case_id, str)
            or not case_id.strip()
            or not isinstance(snapshot, str)
            or not re.fullmatch(r"[a-f0-9]{32}", snapshot)
        ):
            return "Supply both case_id and the discovery snapshot from mcpforunity://tests."
        if any(params.get(key) is not None for keys in _SELECTOR_KEYS for key in keys):
            return "case_id cannot be combined with other test selectors."
    for wire_key, public_key in _SELECTOR_KEYS:
        value = params.get(wire_key, params.get(public_key))
        if value is not None and not _has_names(value):
            return f"{public_key} requires a non-blank string or a list of strings containing one."
    return None

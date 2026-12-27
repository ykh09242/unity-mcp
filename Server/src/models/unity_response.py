"""Utilities for normalizing Unity transport responses."""

from __future__ import annotations

import re
from typing import Any, Type

from models.models import MCPResponse
from models.response_limits import bound_response
from services.test_selectors import (
    completed_envelope,
    delivery_unconfirmed,
    result_delivery_uncertain,
)


def parse_editor_target(data: object) -> tuple[str, str] | None:
    target = data.get("editor_target") if isinstance(data, dict) else None
    if not isinstance(target, dict):
        return None
    instance, generation = target.get("instance"), target.get("generation")
    if (
        isinstance(instance, str)
        and re.fullmatch(r"[^\x00-\x1f\x7f-\x9f]{1,256}@[0-9a-f]{16}", instance)
        and isinstance(generation, str)
        and re.fullmatch(r"[0-9a-f]{32}", generation)
    ):
        return instance, generation
    return None


def start_was_refused(response: dict) -> bool:
    """Check for an explicit native start refusal or a transport refusal before dispatch."""
    if response.get("dispatch") == "not_dispatched":
        return True
    data = response.get("data")
    return isinstance(data, dict) and (
        data.get("started") is False
        or data.get("execution") == "not_started"
        or data.get("dispatch") == "not_dispatched"
        or data.get("reason") == "command_not_dispatched"
    )


def extract_unity_result(response: Any, *, command: tuple[str, dict] | None = None) -> Any:
    """Extract bounded native JSON for callers that own response adaptation."""
    response = bound_response(response, command=command)
    if isinstance(response, dict) and response.get("status") == "success" and "result" in response:
        return response["result"]
    return normalize_unity_response(response)


def batch_claimed_success(reply: dict) -> bool:
    """A legacy status can claim execution even when the transport cannot confirm it."""
    from services.test_selectors import has_test_start_refusal

    handler = reply.get("result")
    if not isinstance(handler, dict):
        return reply.get("success") is True
    if "success" in handler:
        return handler["success"] is True
    # Pending/error flags disqualify success but cannot rule out a lost start.
    # A handler refusal supplies no claim that the missing rows ran.
    return (
        reply.get("status") == "success"
        and not handler.get("error")
        and handler.get("status") != "error"
        and not has_test_start_refusal(handler)
        and not has_test_start_refusal(handler.get("data"))
    )


def _refused_receipt(frame):
    receipt = frame.get("execution_receipt") if isinstance(frame, dict) else None
    return (
        receipt if isinstance(receipt, dict) and receipt.get("status") == "not_dispatched" else None
    )


def _confirmed_frame(frame: object) -> bool:
    return completed_envelope(frame) and not delivery_unconfirmed(frame)


def job_delivery_confirmed(reply: object, *, command: str | None = None) -> bool:
    """A successful transport cannot stand in for a missing job handler."""
    if not isinstance(reply, dict) or not reply:
        return False
    if "result" in reply:
        nested = reply["result"]
        if not isinstance(nested, dict) or not nested or not _confirmed_frame(reply):
            return False
        reply = nested
    if reply.get("status") == "success" and "success" not in reply and "data" not in reply:
        return False
    # Build and package handlers acknowledge a running job with PendingResponse.
    # Only the handler may be pending. Keep all refusal and identity checks.
    if command in ("manage_build", "manage_packages") and reply.get("_mcp_status") == "pending":
        reply = {**reply, "_mcp_status": "complete"}
    return _confirmed_frame(reply)


def _catalog_correlation(frame: dict):
    from transport.models import ToolSettingsCorrelation

    correlation = None
    for value in (frame, frame.get("data")):
        if not isinstance(value, dict):
            continue
        if not _confirmed_frame(value):
            raise ValueError("Unconfirmed tool state response")
        if "settings_epoch" in value or "desired_revision" in value:
            candidate = ToolSettingsCorrelation.model_validate(value)
            if correlation is not None and candidate != correlation:
                raise ValueError("Conflicting tool settings correlation")
            correlation = candidate
    return correlation


def checked_tool_settings(reply: object):
    """Validate every copy before unwrapping. Only the catalog owner can supply its order."""
    if not isinstance(reply, dict):
        raise ValueError("Invalid tool state response")
    outer = _catalog_correlation(reply)
    nested = reply.get("result")
    if nested is None and reply.get("success") is True:
        return outer
    if reply.get("status") != "success" or not isinstance(nested, (dict, list)):
        raise ValueError("Unconfirmed tool state response")
    if (
        "tools" in reply
        or isinstance(reply.get("data"), list)
        or (isinstance(reply.get("data"), dict) and "tools" in reply["data"])
    ):
        raise ValueError("Ambiguous Unity catalog response")
    inner = _catalog_correlation(nested) if isinstance(nested, dict) else None
    if outer is not None and outer != inner:
        raise ValueError("Conflicting tool settings correlation")
    return inner


def batch_delivery_confirmed(reply: object) -> bool:
    """A delivered partial batch can contain successful rows even when its handler failed."""
    if not isinstance(reply, dict):
        return False
    nested = reply.get("result")
    handler = nested if isinstance(nested, dict) else reply
    failed = handler.get("success") is False
    if handler is not reply and (not _confirmed_frame(reply) or failed and "success" in reply):
        return False
    if failed:
        return not delivery_unconfirmed(handler) and handler.get("status") in (None, "success")
    return _confirmed_frame(handler)


def normalize_batch_envelope(reply: dict) -> dict:
    """Keep a transport conflict visible until the original commands can be rebound."""
    nested = reply.get("result")
    wrapped = isinstance(nested, dict)
    if not wrapped and reply.get("status") == "error" and reply.get("success", False) is False:
        # Keep the dispatcher's diagnostic on replay. Its transport status
        # disqualifies all rows, even if it carries a plausible partial result.
        return {**reply, "success": False}
    handler = nested if wrapped else reply
    if not batch_delivery_confirmed(reply):
        receipt = _refused_receipt(reply) or _refused_receipt(handler)
        return {
            "success": False,
            "error": "batch_result_not_confirmed",
            "data": handler.get("data"),
            **({"execution_receipt": receipt} if receipt else {}),
        }
    if wrapped and "success" not in handler and batch_claimed_success(reply):
        return {**handler, "success": True}
    return handler


def _script_frames(response: dict):
    yield response
    if isinstance(response.get("result"), dict):
        yield response["result"]


def script_delivery_unconfirmed(response: object) -> bool:
    """Distinguish a refused or lost observation from an older unsupported action."""
    from services.test_selectors import has_test_start_refusal, uncertain_test_dispatch

    if not isinstance(response, dict):
        return True
    for frame in _script_frames(response):
        for value in (frame, frame.get("data")):
            if isinstance(value, dict) and (
                value.get("_mcp_status") not in (None, "complete")
                or value.get("status") == "pending"
                or value.get("started") is False
                or value.get("execution") in ("not_started", "unknown")
                or value.get("reason")
                in (
                    "response_payload_limit",
                    "command_deadline_exceeded",
                    "operation_target_changed",
                    "reloading",
                    "instance_selection_required",
                )
                or has_test_start_refusal(value)
                or uncertain_test_dispatch(value)
                or result_delivery_uncertain(value)
            ):
                return True
    return False


def normalize_script_response(response: dict, params: dict) -> dict:
    """Check both script envelopes while the originally requested action and file are available."""
    from services.test_selectors import completed_envelope
    from utils.script_paths import missing_script_path, observed_script_path

    action = str(params.get("action", "")).lower()
    normalized = _unwrap_response(response)
    failed = normalized.get("success") is False
    uncertain = script_delivery_unconfirmed(response)
    name, directory = params.get("name"), params.get("path") or ""
    missing = missing_script_path(normalized)
    paths = [missing] if missing is not None else []
    confirmed = (
        failed
        or normalized.get("success") is True
        and (
            "success" in response
            or isinstance(response.get("result"), dict)
            and bool(response["result"])
        )
    )
    for frame in _script_frames(response):
        # A handler failure may still confirm a save followed by a failed refresh.
        # It may also prove absence for a subsequent creation or deletion check.
        if not (failed and frame is normalized):
            confirmed = confirmed and completed_envelope(frame)
        for value in (frame, frame.get("data")):
            if not isinstance(value, dict):
                continue
            if "action" in value and str(value["action"]).lower() != action:
                confirmed = False
            if "path" in value:
                paths.append(value["path"])
    # Older Editors omit paths. Two independently plausible file spellings
    # cannot identify one target if the wrapper and the handler disagree.
    if paths and (
        not isinstance(name, str)
        or not isinstance(directory, str)
        or any(path != paths[0] for path in paths)
        or not observed_script_path(name, directory, {"data": {"path": paths[0]}})
    ):
        confirmed = False
    if confirmed:
        if not uncertain:
            return normalized
        if failed and missing is None and script_delivery_unconfirmed(normalized):
            # Keep diagnostics when the reduced failure still carries its refusal.
            # Never turn an uncertain failure into evidence of a completed phase.
            data = normalized.get("data")
            if not isinstance(data, dict) or not (data.get("applied") or data.get("source_saved")):
                return normalized
    return {
        "success": False,
        "error": f"unconfirmed_script_{action}",
        "message": "Could not confirm the script result. Check the file before retrying.",
        "data": {"outcome": "unknown", "retry_safe": False},
    }


def normalize_unity_response(response: Any, *, command: tuple[str, dict] | None = None) -> Any:
    """Normalize Unity's {status,result} payloads into MCPResponse shape."""
    response = bound_response(response, command=command)
    if not isinstance(response, dict):
        return response

    if command and command[0].lower() in JOB_COMMANDS | {"get_tool_states"}:
        failure = delivery_failure(command[0].lower(), response)
        if failure is not None:
            return failure

    if command and command[0].lower() in {"batch_execute", "batch_apply_preview"}:
        if (
            isinstance(response.get("result"), dict)
            or "success" in response
            or response.get("status") == "error"
        ):
            return normalize_batch_envelope(response)

    if command and command[0].lower() == "run_tests":
        from services.test_selectors import is_test_cleanup, normalize_test_start_envelope

        if is_test_cleanup(command[1]):
            from services.test_selectors import normalize_job_probe

            return normalize_job_probe(response)
        # A generic result unwrap would hide conflicts from the job owner.
        response = normalize_test_start_envelope(response)

    if command and command[0].lower() == "manage_script" and isinstance(command[1], dict):
        return normalize_script_response(response, command[1])

    if command and command[0].lower() == "get_compile_job":
        from services.compile_projection import checked_compile_observation

        return checked_compile_observation(_unwrap_response(response), response)
    return _unwrap_response(response)


def _unwrap_response(response: dict) -> dict:
    status = response.get("status")
    result = response.get("result")

    # Already MCPResponse-shaped
    if "success" in response:
        return response
    if isinstance(result, dict) and (
        "success" in result or result.get("_mcp_status") in ("pending", "complete", "error")
    ):
        return result

    if status is None:
        return response

    # Only legacy response-shaped dictionaries use implicit metadata. Business
    # objects keep every field together, including a field named "data".
    payload = (
        result
        if isinstance(result, dict)
        and result.keys() <= MCPResponse.model_fields.keys() | {"status"}
        and any(key in result for key in ("message", "error", "data"))
        else {}
    )
    success = status == "success"
    message = payload.get("message") or response.get("message")
    error = payload.get("error") or response.get("error")

    data = payload.get("data") if payload else result
    # Dispatcher refusals have no nested handler result. Keep their bounded
    # diagnostic payload; it carries no transport receipt or replay authority.
    if status == "error" and "result" not in response:
        data = response.get("data")

    normalized: dict[str, Any] = {
        "success": success,
        "message": message,
        "error": error if not success else None,
        "data": data,
    }

    code = payload.get("code", response.get("code"))
    if code is not None:
        normalized["code"] = code

    if not success and not normalized["error"]:
        normalized["error"] = message or "Unity command failed"

    return normalized


def parse_resource_response(response: Any, typed_cls: Type[MCPResponse]) -> MCPResponse:
    """Parse a Unity response into a typed response class.

    Returns a base ``MCPResponse`` for error responses so that typed subclasses
    with strict ``data`` fields (e.g. ``list[str]``) don't raise Pydantic
    validation errors when ``data`` is ``None``.
    """
    response = bound_response(response)
    if not isinstance(response, dict):
        return response

    # Detect errors from both normalized (success=False) and raw (status="error") shapes.
    if response.get("success") is False or response.get("status") == "error":
        return MCPResponse(
            success=False,
            code=response.get("code"),
            error=response.get("error"),
            message=response.get("message"),
            data=response.get("data"),
            hint=response.get("hint"),
        )

    return typed_cls(**response)


JOB_COMMANDS = frozenset(
    {
        "manage_editor",
        "manage_scenario_recording",
        "manage_build",
        "manage_packages",
        "manage_project_auditor",
        "manage_recording",
        "manage_play_scenario",
        "manage_navigation",
    }
)


def job_request_error(command, action, params):
    if command == "manage_build" and action in {"build", "batch", "build_from_plan"}:
        if "buildId" in params:
            return "Use build_id for a build start."
    if command == "manage_editor" and action in {
        "play",
        "get_play_mode_job",
        "cancel_play_mode_job",
    }:
        if "jobId" in params or "waitUntil" in params:
            return "Use job_id and wait_until for Editor readiness."
        if action != "play" and "job_id" not in params:
            return "job_id is required for readiness jobs."
    elif command not in {"manage_packages", "manage_build"} or action != "status":
        return None
    if "job_id" in params and "jobId" in params and params["job_id"] != params["jobId"]:
        return "Conflicting aliases for job_id."
    for key in ("job_id", "jobId"):
        if key in params and (not isinstance(params[key], str) or not params[key].strip()):
            return "job_id must be a nonblank string when supplied."
    return None


def delivery_failure(command: str, response: dict) -> dict | None:
    """Preserve explicit failures, but never unwrap a positive result on a refused wire."""
    catalog = command == "get_tool_states"
    if catalog:
        try:
            checked_tool_settings(response)
        except ValueError:
            pass
        else:
            return None
    elif job_delivery_confirmed(response, command=command):
        return None
    if response.get("success") is False:
        return response
    if response.get("status") == "error" and "result" not in response and "success" not in response:
        return _unwrap_response(response)
    handler = response.get("result")
    if _confirmed_frame(response) and isinstance(handler, dict) and handler.get("success") is False:
        return handler
    return {
        "success": False,
        "error": "unconfirmed_tool_states" if catalog else "unconfirmed_job_delivery",
    }


def checked_job_receipt(command, params, response):
    """Bind a positive reply to its request before display or any optional status read."""
    if (
        not isinstance(command, str)
        or command.lower() not in JOB_COMMANDS
        or not isinstance(params, dict)
    ):
        return response
    command = command.lower()
    value = response.model_dump() if isinstance(response, MCPResponse) else response
    if isinstance(value, dict):
        if value.get("success") is False or (
            value.get("status") == "error" and not value.get("success") and "result" not in value
        ):
            return response
        failure = delivery_failure(command, value)
        if failure is not None:
            return failure
    action = str(params.get("action", "")).strip().lower()
    field = "job_id"
    if command == "manage_editor":
        if action not in {"get_play_mode_job", "cancel_play_mode_job"} and not (
            action == "play" and params.get("wait_until") is not None
        ):
            return response
        expected = params.get(field, params.get("jobId"))
    elif command == "manage_scenario_recording":
        if action not in {"status", "cancel", "stop", "checkpoint"}:
            return response
        field = "recording_id"
        expected = params.get(field, params.get("recordingId"))
    elif command == "manage_project_auditor":
        field = "audit_id"
        expected = params.get(field)
    elif command == "manage_navigation":
        expected = params.get(field) if action in {"bake_status", "cancel_bake"} else None
    elif command == "manage_play_scenario":
        if action in {"suite_run", "suite_status", "suite_cancel"}:
            # A suite child lookup returns a job report without its parent ID.
            field = (
                "job_id"
                if action == "suite_status" and params.get("job_id") is not None
                else "suite_id"
            )
            expected = params.get(field)
        else:
            expected = params.get(field) if action in {"run", "status", "cancel"} else None
    elif (
        action in {"status", "cancel", "stop"}
        or command == "manage_recording"
        and action == "start"
    ):
        expected = params.get(field, params.get("jobId"))
    elif command == "manage_build" and action in {"build", "batch", "build_from_plan"}:
        expected = params.get("build_id", params.get("buildId"))
    elif command == "manage_packages" and action in {
        "list_packages",
        "search_packages",
        "add_package",
        "remove_package",
        "embed_package",
        "resolve_packages",
    }:
        expected = (
            params.get("query_id", params.get("queryId"))
            if action in {"list_packages", "search_packages"}
            else params.get("mutation_id", params.get("mutationId"))
        )
    else:
        return response
    invalid = job_request_error(command, action, params)
    if expected is None and not invalid:
        return response  # Latest lookup, synchronous command or Editor-assigned start.
    if isinstance(value, dict) and value.get("status") == "success" and "success" not in value:
        value = value.get("result")
    data = value.get("data") if isinstance(value, dict) else None
    if (
        not invalid
        and isinstance(expected, str)
        and expected.strip()
        and isinstance(data, dict)
        and data.get(field) == expected
    ):
        return response
    return {
        "success": False,
        "code": "job_identity_unconfirmed",
        "error": "The Editor did not confirm the requested job identity. Check the submitted ID on the same Editor before retrying. Older Editors may assign their own IDs.",
        "data": {field: expected, "reason": "job_identity_unconfirmed"},
    }

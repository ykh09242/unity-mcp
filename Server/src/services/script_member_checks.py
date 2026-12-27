"""Bind a batch script receipt to the submitted operation before using its saved identity."""

import re
from typing import NamedTuple
from urllib.parse import unquote

from models.unity_response import normalize_script_response, script_delivery_unconfirmed
from services.test_selectors import completed_envelope
from utils.script_paths import observed_script_path


_EDITS = {"edit", "apply_text_edits"}
_WRITES = {"create", "update", "delete"} | _EDITS
_RECEIPTS = _WRITES | {"preview_edit", "preview_text_edits"}


def _script_action(tool, params):
    action = params.get("action") if isinstance(params, dict) else None
    if isinstance(tool, str) and tool.lower() == "manage_script" and isinstance(action, str):
        return action.lower()
    return None


def takes_script_receipt(tool, params):
    return _script_action(tool, params) in _RECEIPTS


def script_write_action(tool, params):
    """Only the two edit handlers read options.preview using ReadScalar<bool?>."""
    action = _script_action(tool, params)
    if action not in _WRITES:
        return None
    if action in _EDITS:
        options = params.get("options")
        preview = options.get("preview") if isinstance(options, dict) else None
        if preview is True or isinstance(preview, str) and preview.strip().lower() == "true":
            return None
    return action


class ScriptMemberDecision(NamedTuple):
    failure: str | None = None
    write: tuple[str, dict] | None = None


_UNCONFIRMED = ScriptMemberDecision("unconfirmed_script_result")
_NO_WRITE = ScriptMemberDecision()


def _receipt_path(params, data):
    name, directory = params.get("name"), params.get("path")
    if (
        not isinstance(name, str)
        or not name
        or directory is not None
        and not isinstance(directory, str)
    ):
        return None
    path = observed_script_path(name, directory or "", {"data": data})
    if path and "uri" in data:
        uri = data["uri"]
        if not isinstance(uri, str):
            return None
        if uri.startswith("mcpforunity://path-v2/"):
            if re.search(r"%(?:2f|5c)", uri, re.IGNORECASE):
                return None
            uri = unquote(uri.removeprefix("mcpforunity://path-v2/"), errors="strict")
        else:
            uri = uri.removeprefix("mcpforunity://path/")
        if uri != path:
            return None
    return path


def script_member_decision(tool, params, result, *, row, outcome):
    """The caller binds the attempted slot. Only a settled save can supply a postcondition."""
    if not takes_script_receipt(tool, params):
        return _NO_WRITE
    if (
        row.get("tool") != tool
        or row.get("notExecuted", False) is not False
        or row.get("toolTruncated", False) is not False
        or "resultOmitted" in row
        or not isinstance(result, dict)
    ):
        return _UNCONFIRMED
    try:
        response = normalize_script_response(result, params)
    except ValueError:
        return _UNCONFIRMED
    success = response.get("success")
    data = response.get("data")
    if (
        type(success) is not bool
        or row.get("callSucceeded", success) is not success
        or outcome is not None
        and outcome.get("state") != ("succeeded" if success else "failed")
    ):
        return _UNCONFIRMED
    if not success:
        # A normalized refusal of a positive payload must also replace that payload on replay.
        handler = result.get("result", result)
        if not isinstance(handler, dict) or handler.get("success") is not False:
            return _UNCONFIRMED
        # Preserve ordinary failure diagnostics. Only an acknowledged save followed
        # by a refresh failure can contribute a source from a failed handler.
        original = handler.get("data")
        if not isinstance(original, dict) or not (
            original.get("source_saved") is True or original.get("applied") is True
        ):
            return _NO_WRITE
        if (
            not isinstance(data, dict)
            or data.get("refresh_status") != "failed"
            or data.get("refresh_attempted", True) is not True
            or handler is not result
            and not completed_envelope(result)
            or script_delivery_unconfirmed(result)
        ):
            return _UNCONFIRMED
    if not isinstance(data, dict) or any(
        script_delivery_unconfirmed(frame) or not completed_envelope(frame)
        for frame in (row, outcome, data)
        if frame is not None
    ):
        return _UNCONFIRMED
    try:
        path = _receipt_path(params, data)
    except ValueError:
        return _UNCONFIRMED
    if not path:
        return _UNCONFIRMED
    return _saved_identity(params, data, path, script_write_action(tool, params))


def _saved_identity(params, data, path, action):
    preview = action is None
    if data.get("preview", False) is not preview or type(data.get("no_op", False)) is not bool:
        return _UNCONFIRMED
    if preview or data.get("no_op") is True:
        if (
            data.get("source_saved", False) is not False
            or data.get("applied", False) is not False
            or type(data.get("editsApplied", 0)) is not int
            or data.get("editsApplied", 0) != 0
            or not preview
            and action not in _EDITS
        ):
            return _UNCONFIRMED
        return _NO_WRITE
    if data.get("source_saved", True) is not True or data.get("applied", True) is not True:
        return _UNCONFIRMED
    if "deleted" in data and data["deleted"] is not (action == "delete"):
        return _UNCONFIRMED
    if action == "delete":
        return ScriptMemberDecision(write=(path, {"absent": True}))
    if action in _EDITS and "editsApplied" in data:
        count = data["editsApplied"]
        if type(count) is not int or count <= 0:
            return _UNCONFIRMED
        edits = params.get("edits")
        if action == "apply_text_edits" and isinstance(edits, list) and count != len(edits):
            return _UNCONFIRMED
    identity = {key: data[key] for key in ("bytes_sha256", "sha256") if key in data}
    if not identity or any(
        not isinstance(value, str) or not re.fullmatch("[a-fA-F0-9]{64}", value)
        for value in identity.values()
    ):
        return _UNCONFIRMED
    return ScriptMemberDecision(write=(path, identity))


def script_member_failure(tool, params, result, *, row, outcome):
    return script_member_decision(tool, params, result, row=row, outcome=outcome).failure

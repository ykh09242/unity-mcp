"""Bind a batch script receipt to the submitted operation before using its saved identity."""

from hashlib import sha256
from pathlib import PurePosixPath, PureWindowsPath
import re
from typing import NamedTuple

from models.script_response import (
    SCRIPT_EDITS,
    SCRIPT_PREVIEWS,
    SCRIPT_WRITES,
    legacy_zero_edits,
    requested_script_preview,
)
from models.unity_response import (
    PREPARED_COMMIT_CONFLICTS,
    normalize_script_response,
    script_delivery_unconfirmed,
)
from services.test_selectors import completed_envelope
from utils.script_paths import script_source_candidates


_READS = {"get_sha", "read", "validate", "validate_edit"}
_RECEIPTS = SCRIPT_WRITES | SCRIPT_PREVIEWS | _READS
CHANGE_SET_WRITES = {"apply_change_set", "recover_change_set"}


def _script_action(tool, params):
    action = params.get("action") if isinstance(params, dict) else None
    if isinstance(tool, str) and tool.lower() == "manage_script" and isinstance(action, str):
        return action.lower()
    return None


def takes_script_receipt(tool, params):
    return _script_action(tool, params) in _RECEIPTS


def script_write_action(tool, params):
    """Change-set writers supply a retained ID instead of an enumerable selector."""
    action = _script_action(tool, params)
    if action in CHANGE_SET_WRITES:
        return action
    if action not in SCRIPT_WRITES or requested_script_preview(action, params):
        return None
    return action


class ScriptMemberDecision(NamedTuple):
    failure: str | None = None
    write: tuple[str, dict] | None = None
    recovery: dict | None = None


_UNCONFIRMED = ScriptMemberDecision("unconfirmed_script_result")
_NO_WRITE = ScriptMemberDecision()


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
    response = normalize_script_response(result, params, batch_frames=(row, outcome))
    success = response.get("success")
    data = response.get("data")
    # The handler was already checked with the command-specific delivery rules.
    # A row or outcome cannot borrow its postcommit exception to retry_safe.
    row_frame = {key: value for key, value in row.items() if key != "result"}
    if (
        type(success) is not bool
        or script_delivery_unconfirmed(row_frame)
        or outcome is not None
        and script_delivery_unconfirmed(outcome)
        or row.get("callSucceeded", success) is not success
        or outcome is not None
        and outcome.get("state") != ("succeeded" if success else "failed")
    ):
        return _UNCONFIRMED
    action = _script_action(tool, params)
    if (
        action == "apply_prepared_script"
        and isinstance(data, dict)
        and data.get("confirmation") in PREPARED_COMMIT_CONFLICTS
    ):
        return _prepared_conflict(params, data)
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
    if action in _READS:
        return _NO_WRITE
    if not isinstance(data, dict):
        return _UNCONFIRMED
    # The shared normalizer has already bound every supplied path/URI. A
    # verification selector needs the explicit native path even on older peers.
    path = data.get("path")
    if not path or not params.get("name"):
        return _UNCONFIRMED
    return _saved_identity(params, data, path, script_write_action(tool, params))


def _saved_identity(params, data, path, action):
    preview = action is None
    if (
        data.get("preview", False) is not preview
        or action in SCRIPT_EDITS
        and legacy_zero_edits(data)
    ):
        return _UNCONFIRMED
    if action == "apply_prepared_script" and (
        data.get("outcome") == "conflict"
        or data.get("confirmation") not in (None, "candidate_bytes_observed")
        or not _confirmed_prepared_commit(params, data)
    ):
        return _UNCONFIRMED
    if preview or data.get("no_op") is True:
        return _NO_WRITE
    if action == "delete":
        return ScriptMemberDecision(write=(path, {"absent": True}))
    identity = {key: data[key] for key in ("bytes_sha256", "sha256") if key in data}
    if not identity or any(
        not isinstance(value, str) or not re.fullmatch("[a-fA-F0-9]{64}", value)
        for value in identity.values()
    ):
        return _UNCONFIRMED
    return ScriptMemberDecision(write=(path, identity))


def _confirmed_prepared_commit(params, data, *, conflict=False):
    """ApplyPreparedScript replaces one exact UTF-8 candidate, including its BOM."""
    original, candidate = params.get("original_bytes_sha256"), params.get("candidate_bytes_sha256")
    contents, bom = params.get("candidate_contents"), params.get("bom")
    if (
        not isinstance(original, str)
        or not re.fullmatch("[a-fA-F0-9]{64}", original)
        or not isinstance(candidate, str)
        or not isinstance(contents, str)
        or type(bom) is not bool
        or data.get("bom") is not bom
    ):
        return False
    try:
        text = contents.encode("utf-8")
    except UnicodeEncodeError:
        return False
    raw = sha256((b"\xef\xbb\xbf" if bom else b"") + text).hexdigest()
    unchanged = raw == original.lower()
    return (
        raw == candidate.lower() == data.get("bytes_sha256")
        and sha256(text).hexdigest() == data.get("sha256")
        and data.get("no_op", False) is unchanged
        and data.get("applied") is (not unchanged)
        and data.get("editsApplied", 1 if conflict else None) == int(not unchanged)
    )


def _prepared_conflict(params, data):
    """Keep only a matching replacement's diagnostic, never its verification credit."""
    path = data.get("path")
    observed_failure = data["confirmation"] == "postcommit_observation_failed"
    if (
        not path
        or not params.get("name")
        or data.get("applied") is not True
        or data.get("refresh_status") != "not_requested"
        or data.get("scheduledRefresh") is not False
        or data.get("outcome") != (None if observed_failure else "conflict")
        or not _confirmed_prepared_commit(params, data, conflict=True)
    ):
        return _UNCONFIRMED
    retained = {
        key: data[key]
        for key in (
            "path",
            "sha256",
            "bytes_sha256",
            "bom",
            "applied",
            "confirmation",
            "outcome",
            "refresh_status",
            "scheduledRefresh",
        )
        if key in data
    }
    retained["retry_safe"] = False
    backup = data.get("recovery_backup")
    if data["confirmation"] != "postcommit_bytes_changed" and _matches_backup(params, path, backup):
        retained["recovery_backup"] = backup
    return ScriptMemberDecision("unconfirmed_script_result", recovery=retained)


def _matches_backup(params, path, backup):
    """Native backups are adjacent to the requested file, with the attempt GUID."""
    if not isinstance(backup, str):
        return False
    source = re.fullmatch(r"([^\x00-\x1f\x7f-\x9f]+)\.[0-9a-f]{32}\.prepared\.bak", backup)
    if not source:
        return False
    raw = source[1].replace("\\", "/")
    kind = PureWindowsPath if PureWindowsPath(raw).drive else PurePosixPath
    target = kind(raw)
    candidates = script_source_candidates(params["name"], params.get("path") or "")
    absolute = (
        PureWindowsPath(candidates[0]).is_absolute() or PurePosixPath(candidates[0]).is_absolute()
    )
    return (
        target.is_absolute()
        and ".." not in target.parts
        and target.as_posix() == raw
        and raw.endswith("/" + path)
        and (not absolute or target in map(kind, candidates))
    )


def script_member_failure(tool, params, result, *, row, outcome):
    decision = script_member_decision(tool, params, result, row=row, outcome=outcome)
    if decision.failure is None:
        return None
    failure = {"success": False, "error": decision.failure}
    if decision.recovery:
        failure["data"] = decision.recovery
    return failure

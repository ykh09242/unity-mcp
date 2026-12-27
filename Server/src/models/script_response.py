"""Bind a script reply to the action and source before discarding its transport frame."""

from pathlib import PurePosixPath, PureWindowsPath
import re
from urllib.parse import unquote

from models.unity_response import _script_frames, script_delivery_unconfirmed
from services.test_selectors import completed_envelope
from utils.script_paths import missing_script_path, observed_script_path


SCRIPT_EDITS = {"edit", "apply_text_edits"}
SCRIPT_WRITES = SCRIPT_EDITS | {"create", "update", "delete", "apply_prepared_script"}
SCRIPT_PREVIEWS = {"preview_edit", "preview_text_edits", "preview_script_buffer"}


def requested_script_preview(action, params):
    """Only the two ordinary edit handlers also recognize options.preview."""
    if action in SCRIPT_PREVIEWS:
        return True
    options = params.get("options")
    if action not in SCRIPT_EDITS or not isinstance(options, dict):
        return False
    preview = options.get("preview")
    return preview is True or isinstance(preview, str) and preview.strip().lower() == "true"


def _uri_path(uri):
    if not isinstance(uri, str):
        return None
    if uri.startswith("mcpforunity://path-v2/"):
        if re.search(r"%(?:2f|5c)|%(?![a-f0-9]{2})", uri, re.IGNORECASE):
            return None
        return unquote(uri.removeprefix("mcpforunity://path-v2/"), errors="strict")
    return uri.removeprefix("mcpforunity://path/")


def _same_source(params, values, missing):
    paths = [missing] if missing is not None else []
    for value in values:
        if "path" in value:
            paths.append(value["path"])
        if "uri" in value:
            paths.append(_uri_path(value["uri"]))
    # A legacy peer can omit the locator. An explicit URI must resolve to the
    # same file even when either of two legacy path spellings would be valid.
    if paths:
        name, directory = params.get("name"), params.get("path") or ""
        if (
            not isinstance(name, str)
            or not isinstance(directory, str)
            or any(path != paths[0] for path in paths)
            or not observed_script_path(name, directory, {"data": {"path": paths[0]}})
        ):
            return False
    for key in ("sha256", "bytes_sha256", "project_root", "absolute_path", "change_set_id"):
        supplied = [value[key] for value in values if key in value]
        if key == "change_set_id" and key in params:
            supplied.append(params[key])
        if any(value != supplied[0] for value in supplied[1:]):
            return False
    absolute = next((v["absolute_path"] for v in values if "absolute_path" in v), None)
    if any("absolute_path" in v for v in values):
        if not paths or not isinstance(absolute, str):
            return False
        kind = PureWindowsPath if PureWindowsPath(absolute).drive else PurePosixPath
        full, relative = kind(absolute), kind(paths[0])
        if (
            not full.is_absolute()
            or ".." in full.parts
            or full.parts[-len(relative.parts) :] != relative.parts
        ):
            return False
        for value in values:
            if "project_root" in value:
                root = value["project_root"]
                if not isinstance(root, str) or kind(root) / relative != full:
                    return False
    return True


def legacy_zero_edits(data):
    """An older peer can report zero edits without certifying a no-op or a save."""
    return (
        type(data.get("editsApplied")) is int
        and data["editsApplied"] == 0
        and data.get("scheduledRefresh", False) is False
        and not any(
            key in data for key in ("no_op", "source_saved", "applied", "preview", "editsPrepared")
        )
    )


def prepared_digests_agree(data, preparation):
    # Ordinary writes emit UTF-8 without BOM. A real no-op preserves any
    # existing BOM, so only its logical digest is bound by this preview.
    original, expected = preparation
    hashes = ("sha256",) if original == expected else ("sha256", "bytes_sha256")
    return all(
        isinstance(data[key], str) and data[key].lower() == expected
        for key in hashes
        if key in data
    )


def checked_prepared_edit(response, preparation):
    """A complete native preview also constrains an ordinary, uninterrupted reply."""
    original, expected = preparation
    if original is None or expected is None or not isinstance(response, dict):
        return response
    data = response.get("data")
    if not isinstance(data, dict) or not (
        response.get("success") is True
        or data.get("source_saved") is True
        or data.get("applied") is True
    ):
        return response
    unchanged = original == expected
    if data.get("no_op", False) is unchanged and prepared_digests_agree(data, preparation):
        return response
    return {
        "success": False,
        "code": "edit_unconfirmed",
        "message": "The edit receipt conflicts with the prepared script. Inspect the source before continuing.",
        "data": {"execution_status": "unknown", "retry_safe": False},
    }


def _same_effect(action, params, values, data):
    preview = requested_script_preview(action, params)
    no_op = data.get("no_op", False)
    if (
        type(no_op) is not bool
        or no_op
        and not (preview or action in SCRIPT_EDITS or action == "apply_prepared_script")
    ):
        return False
    legacy_zero = action in SCRIPT_EDITS and legacy_zero_edits(data)
    saved = action in SCRIPT_WRITES and not preview and not no_op and not legacy_zero
    if saved and action in SCRIPT_EDITS:
        # ManageScript's two ordinary edit writers emit UTF-8 without BOM.
        # Compare both copies before either envelope can discard a digest.
        # Prepared writes and reads can preserve a BOM and have distinct hashes.
        digests = [
            value[key] for value in values for key in ("sha256", "bytes_sha256") if key in value
        ]
        if any(value != digests[0] for value in digests[1:]):
            return False
    for value in values:
        if (
            value.get("preview", preview) is not preview
            or value.get("no_op", no_op) is not no_op
            or value.get("source_saved", saved) is not saved
            or value.get("applied", saved) is not saved
            or legacy_zero
            and ("source_saved" in value or "applied" in value)
            or value.get("deleted", action == "delete") is not (action == "delete")
            or saved
            and value.get("outcome") == "not_applied"
        ):
            return False
        if "editsApplied" not in value or action in {"create", "update", "delete"}:
            continue
        count = value["editsApplied"]
        if type(count) is not int or (count <= 0 if saved else count != 0):
            return False
        if saved and action == "apply_text_edits":
            edits = params.get("edits")
            if isinstance(edits, list) and count != len(edits):
                return False
    return True


def checked_script_response(
    response: dict, params: dict, normalized: dict, *, batch_frames=()
) -> dict:
    action = str(params.get("action", "")).lower()
    failed = normalized.get("success") is False
    uncertain = script_delivery_unconfirmed(
        response, prepared_commit=action == "apply_prepared_script"
    )
    missing = missing_script_path(normalized)
    data = normalized.get("data")
    data = data if isinstance(data, dict) else {}
    saved = data.get("applied") is True or data.get("source_saved") is True
    confirmed = (
        failed
        or normalized.get("success") is True
        and (
            "success" in response
            or isinstance(response.get("result"), dict)
            and bool(response["result"])
        )
    )
    values = []
    for frame in (*_script_frames(response), *batch_frames):
        if frame is None:
            continue
        # An ordinary rejection can carry error diagnostics in data.status.
        # Keep a failed refresh's explicit save and a missing-file proof only
        # when nothing else contradicts the handler's account.
        if not (failed and frame is normalized):
            confirmed = confirmed and completed_envelope(frame)
        detail = frame.get("data")
        if isinstance(detail, dict) and (not failed or saved or missing is not None):
            confirmed = confirmed and completed_envelope(detail)
        values.append(frame)
        if isinstance(detail, dict):
            values.append(detail)
    try:
        confirmed = (
            confirmed
            and all(str(value.get("action", action)).lower() == action for value in values)
            and not any(
                isinstance(receipt := value.get("execution_receipt"), dict)
                and receipt.get("status") in ("not_dispatched", "pending", "unknown")
                for value in values
            )
            and _same_source(params, values, missing)
            and (
                failed
                and not saved
                and missing is None
                or _same_effect(action, params, values, data)
            )
        )
    except ValueError:
        # Malformed escaped URIs and invalid locators cannot authorize a follow-up.
        confirmed = False
    if confirmed:
        if not uncertain:
            return normalized
        if failed and missing is None and not saved and script_delivery_unconfirmed(normalized):
            return normalized
    return {
        "success": False,
        "error": f"unconfirmed_script_{action}",
        "message": "Could not confirm the script result. Check the file before retrying.",
        "data": {"outcome": "unknown", "retry_safe": False},
    }

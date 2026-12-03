"""Admit the script selection and coalesce its confirmed native writes."""

from models.script_quality import MAX_SELECTED_SCRIPTS
from services.verification.edits import complete_edit

_SOURCE_WRITES = {"create", "update", "edit", "apply_text_edits", "delete"}


def _write_action(command):
    action = command["params"].get("action")
    if command["tool"] == "manage_script" and isinstance(action, str):
        action = action.lower()
        if action in _SOURCE_WRITES:
            return action
    return None


def _script_selector(params, index):
    name, path = params.get("name"), params.get("path")
    if not isinstance(name, str) or path is not None and not isinstance(path, str):
        return index
    path = path or ""
    if path.lower().endswith(".cs"):
        # The peer's Path.GetDirectoryName is platform-dependent for backslashes.
        if "\\" in path:
            return (name, path)
        path = path.rpartition("/")[0]
    directory = path.strip().replace("\\", "/").rstrip("/") or "Scripts"
    if directory.lower() == "assets":
        directory = ""
    elif directory.lower().startswith("assets/"):
        directory = directory[7:]
    return (name, directory)


def require_script_verification_capacity(commands):
    selectors = {
        _script_selector(command["params"], index)
        for index, command in enumerate(commands)
        if _write_action(command)
    }
    folded = {
        (key[0].casefold(), key[1].casefold()) if isinstance(key, tuple) else key
        for key in selectors
    }
    if len(folded) != len(selectors):
        raise ValueError(
            "Script targets for one verification cannot differ only in case. "
            "Use the exact asset spelling or verify these targets in separate batches."
        )
    if len(selectors) > MAX_SELECTED_SCRIPTS:
        raise ValueError(
            f"verification='scripts' supports at most {MAX_SELECTED_SCRIPTS} distinct script "
            "targets per batch. Split the commands before submitting them."
        )


async def complete_batch(ctx, instance, response, commands):
    if not isinstance(response, dict) or not isinstance(response.get("data"), dict):
        return response
    data = response["data"]
    if data.get("executionStatus") not in {"completed", "partial"}:
        return response
    results, outcomes = data.get("results"), data.get("outcomes")
    if not isinstance(results, list) or not isinstance(outcomes, list):
        return response
    expected = {}
    selected_indices = []
    excluded = 0
    for index, command in enumerate(commands):
        action = _write_action(command)
        if action is None:
            excluded += 1
            continue
        if index >= len(results) or index >= len(outcomes):
            excluded += 1
            continue
        item, outcome = results[index], outcomes[index]
        if (
            not isinstance(item, dict)
            or not isinstance(outcome, dict)
            or outcome.get("index") != index
            or item.get("tool") != command["tool"]
            or item.get("notExecuted") is True
        ):
            excluded += 1
            continue
        result = item.get("result")
        saved = result.get("data") if isinstance(result, dict) else None
        if (
            not isinstance(saved, dict)
            or saved.get("no_op") is True
            or saved.get("source_saved") is False
            or saved.get("applied") is False
        ):
            excluded += 1
            continue
        confirmed = saved.get("source_saved") is True or saved.get("applied") is True
        if not confirmed and (
            result.get("success") is not True or outcome.get("state") != "succeeded"
        ):
            excluded += 1
            continue
        path = saved.get("path") or saved.get("uri")
        if not isinstance(path, str) or not path.startswith("Assets/") or not path.endswith(".cs"):
            excluded += 1
            continue
        identity = {
            key: saved[key] for key in ("bytes_sha256", "sha256") if isinstance(saved.get(key), str)
        }
        if action == "delete":
            identity = {"absent": True}
        if not identity:
            excluded += 1
            continue
        expected[path] = identity
        selected_indices.append(index)
    data["batch_verification_selection"] = {
        "scope": "confirmed_script_writes",
        "selected_commands": len(selected_indices),
        "selected_command_indices": selected_indices[:64],
        "indices_truncated": len(selected_indices) > 64,
        "excluded_commands": excluded,
    }
    if not expected:
        data["verification"] = {
            "status": "incomplete",
            "scope": "confirmed_script_writes",
            "complete": False,
            "observed_values": [],
            "findings": [],
            "further_fixes_required": None,
            "reason": "no_confirmed_supported_source_writes",
        }
        return response
    paths = [path for path, identity in expected.items() if not identity.get("absent")]
    return await complete_edit(ctx, instance, response, paths, expected_sources=expected)

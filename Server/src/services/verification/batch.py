"""Admit the script selection and coalesce its confirmed native writes."""

import ntpath
import posixpath

from models.script_quality import MAX_SELECTED_SCRIPTS
from models.unity_response import script_delivery_unconfirmed
from services.batch_member_checks import batch_member_in_scope, indexed_outcome_matches
from services.script_member_checks import (
    CHANGE_SET_WRITES,
    script_member_decision,
    script_write_action,
)
from services.verification.edits import complete_edit
from utils.script_paths import legacy_script_filename


def _script_selector(params, index, path_style):
    name, path = params.get("name"), params.get("path")
    if not isinstance(name, str) or path is not None and not isinstance(path, str):
        return index
    path = path or ""
    legacy_file = legacy_script_filename(path_style.basename(path), name)
    directory = path.strip().rstrip("/\\") or "Scripts"
    if path_style is ntpath:
        drive, tail = ntpath.splitdrive(directory)
        if len(drive) == 2 and drive[1] == ":" and not tail.startswith(("/", "\\")):
            raise ValueError(
                "Script verification requires a project-relative or full absolute path."
            )
    if path_style.isabs(directory) or directory.startswith(("/", "\\")):
        # Native absolute selectors pass through Path.GetFullPath before the peer
        # publishes an Assets-relative receipt. Relative paths use strict asset syntax.
        directory = path_style.normpath(directory)
    directory = directory.replace("\\", "/")
    if directory.lower() == "assets":
        directory = ""
    elif directory.lower().startswith("assets/"):
        directory = directory[7:]
    if legacy_file:
        return (name, directory, directory.rpartition("/")[0])
    return (name, directory)


def _check_script_selectors(selectors):
    if len(selectors) > MAX_SELECTED_SCRIPTS:
        raise ValueError(
            f"verification='scripts' supports at most {MAX_SELECTED_SCRIPTS} distinct script "
            "targets per batch. Split the commands before submitting them."
        )
    spellings = {}
    for selector in selectors:
        if not isinstance(selector, tuple):
            continue
        name, *directories = selector
        aliases = list(directories)
        for directory in directories:
            if ntpath.isabs(directory) or posixpath.isabs(directory):
                # The same Editor target may also use an Assets-relative spelling.
                parts = directory.split("/")
                aliases.extend(
                    "/".join(parts[index + 1 :])
                    for index, part in enumerate(parts)
                    if part.lower() == "assets"
                )
        for alias in aliases:
            key = (name.casefold(), alias.casefold())
            if spellings.setdefault(key, (name, alias)) != (name, alias):
                raise ValueError(
                    "Script targets for one verification cannot differ only in case. "
                    "Use the exact asset spelling or verify these targets in separate batches."
                )


def require_script_verification_capacity(commands):
    writes = []
    for index, cmd in enumerate(commands):
        action = script_write_action(cmd["tool"], cmd["params"])
        if action in CHANGE_SET_WRITES:
            # The manifest is only known to the Editor. Recovery may also
            # return a prior applied/compensated state without a new write.
            raise ValueError(
                f"Command at index {index}: verification='scripts' cannot admit {action} "
                "by ID alone. Use script_change_set directly or verification='off'."
            )
        if action:
            writes.append((index, cmd["params"]))
    if len(writes) < 2:
        return
    # Unity's Path.GetDirectoryName follows the peer's OS. Both interpretations
    # must be admissible because this check precedes any Editor contact.
    for path_style in (posixpath, ntpath):
        _check_script_selectors(
            {_script_selector(params, index, path_style) for index, params in writes}
        )


async def complete_batch(ctx, instance, response, commands):
    if not isinstance(response, dict) or not isinstance(response.get("data"), dict):
        return response
    data = response["data"]
    if data.get("executionStatus") not in ("completed", "partial"):
        return response
    results, outcomes = data.get("results"), data.get("outcomes")
    if not isinstance(results, list) or not isinstance(outcomes, list):
        return response
    expected = {}
    selected_indices = []
    unconfirmed = response.get(
        "error"
    ) == "batch_result_not_confirmed" or script_delivery_unconfirmed(response)
    for index, command in enumerate(commands):
        if index >= len(results) or index >= len(outcomes):
            continue
        item, outcome = results[index], outcomes[index]
        if (
            unconfirmed
            or not isinstance(item, dict)
            or "attemptedCount" in data
            and type(item.get("callSucceeded")) is not bool
            or not indexed_outcome_matches(outcome, index, command["tool"])
            or not batch_member_in_scope(data, index, outcome, len(commands))
        ):
            continue
        decision = script_member_decision(
            command["tool"], command["params"], item.get("result"), row=item, outcome=outcome
        )
        if decision.write is not None:
            path, identity = decision.write
            expected[path] = identity
            selected_indices.append(index)
    data["batch_verification_selection"] = {
        "scope": "confirmed_script_writes",
        "selected_commands": len(selected_indices),
        "selected_command_indices": selected_indices[:64],
        "indices_truncated": len(selected_indices) > 64,
        "excluded_commands": len(commands) - len(selected_indices),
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

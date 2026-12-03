"""Validate Unity test filters before any source refresh or Editor command."""

import json
import re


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

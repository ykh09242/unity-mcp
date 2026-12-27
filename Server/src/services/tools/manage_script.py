import base64
from array import array
from bisect import bisect_left, bisect_right
import logging
import posixpath
import re
from typing import Annotated, Any, Literal
from urllib.parse import urlparse, unquote

from fastmcp import FastMCP, Context
from mcp.types import ToolAnnotations
from pydantic import Field
from models.script_response import checked_prepared_edit
from models.unity_response import script_delivery_unconfirmed

from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
from services.tools.refresh_unity import prepare_edit_recovery, send_mutation, verify_edit_by_sha
from services.tools.utils import coerce_bool, coerce_int
from services.verification.edits import complete_edit
from transport.unity_transport import send_with_unity_instance
import transport.legacy.unity_connection
from utils.script_paths import (
    confirmed_script_path,
    missing_script_path,
    observed_script_path,
    script_source_candidates,
    split_script_path,
    validate_script_locator,
    script_directory_parameter,
    script_name_from_filename,
)

logger = logging.getLogger("mcp-for-unity-server")

# Strong references to fire-and-forget tasks to prevent GC before completion
_background_tasks: set = set()


def _missing_script_path(response, name, directory):
    if not isinstance(response, dict) or script_delivery_unconfirmed(response):
        return None
    path = missing_script_path(response)
    if path is None:
        return None
    for value in (response, response.get("data")):
        if isinstance(value, dict) and "path" in value and value["path"] != path:
            return None
    return observed_script_path(name, directory, {"data": {"path": path}})


def _is_expected_script_read(response: dict[str, Any], expected_contents: str | None) -> bool:
    """Confirm explicit creation contents without guessing the Editor's default template."""
    if not expected_contents or response.get("success") is not True:
        return False
    data = response.get("data")
    if not isinstance(data, dict):
        return False
    if data.get("contentsEncoded") is True:
        encoded = data.get("encodedContents")
        if not isinstance(encoded, str):
            return False
        try:
            observed = base64.b64decode(encoded, validate=True).decode("utf-8")
        except (ValueError, UnicodeDecodeError):
            return False
        return observed == expected_contents
    return data.get("contents") == expected_contents


def _script_lines_and_starts(text: str) -> tuple[list[str], list[int]]:
    """Match Unity's CR, LF and CRLF lines with codepoint start offsets."""
    lines: list[str] = []
    starts = [0]
    for newline in re.finditer(r"\r\n|\r|\n", text):
        lines.append(text[starts[-1] : newline.start()])
        starts.append(newline.end())
    lines.append(text[starts[-1] :])
    return lines, starts


def _normalize_script_options(options: dict[str, Any] | None) -> dict[str, Any]:
    """Validate option shapes before routing; preserve legacy selector values."""
    if options is not None and not isinstance(options, dict):
        raise ValueError("Script options must be an object or null")
    parsed = dict(options or {})
    if parsed.get("verification", "auto") not in ("auto", "off"):
        raise ValueError("Script option 'verification' must be 'auto' or 'off'")
    for field in ("refresh", "validate", "applyMode", "apply_mode"):
        value = parsed.get(field)
        if value is not None and not isinstance(value, str):
            raise ValueError(f"Script option '{field}' must be a string or null")
    if "apply_mode" in parsed:
        if "applyMode" in parsed and parsed["applyMode"] != parsed["apply_mode"]:
            raise ValueError("Conflicting applyMode and apply_mode values")
        parsed["applyMode"] = parsed.pop("apply_mode")
    for field in ("preview", "debug_preview", "force_sentinel_reload"):
        if field in parsed:
            parsed[field] = coerce_bool(parsed[field], default=False)
    return parsed


def _validate_script_name(name: str) -> str | None:
    """Mirror the Unity handler's content-independent name requirement."""
    if not name or not re.match(r"^[a-zA-Z_][a-zA-Z0-9_]*$", name):
        return "Script name must use letters, numbers, underscores, and cannot start with a number."
    return None


class _EditCoordinateError(ValueError):
    """A supplied edit coordinate could not be parsed at the JSON boundary."""

    def __init__(self, field: str, message: str):
        self.field = field
        super().__init__(message)


def _edit_integer(value: Any, field: str) -> int:
    """Parse a required coordinate without truncating floats or accepting bools."""
    parsed = coerce_int(value)
    if parsed is None:
        raise _EditCoordinateError(field, f"{field} must be an integer")
    return parsed


_EDIT_WRAPPERS = (
    "replace_method",
    "insert_method",
    "delete_method",
    "replace_class",
    "delete_class",
    "anchor_insert",
    "anchor_replace",
    "anchor_delete",
)


def _normalize_edit_coordinates(edit: dict[str, Any]) -> dict[str, Any]:
    """Parse all supplied coordinate representations before document reads."""
    if not isinstance(edit, dict):
        raise _EditCoordinateError("edit", "Each edit must be an object")
    parsed = dict(edit)
    operations = {
        str(parsed[key]).strip().lower()
        for key in ("op", "type", "operation", "mode")
        if key in parsed
    }
    if len(operations) > 1 or any(key in parsed for key in _EDIT_WRAPPERS):
        raise _EditCoordinateError("edit", "Provide one unambiguous edit operation.")
    payload_keys = (
        "text",
        "newText",
        "insert",
        "content",
        "replacement",
        "new_content",
        "newMethod",
        "new_method",
    )
    if any(parsed[key] is None for key in payload_keys if key in parsed):
        raise _EditCoordinateError("edit", "An explicit text value cannot be null.")
    if (
        "replacementBase64" in parsed
        and parsed["replacementBase64"] is None
        and not any(key in parsed for key in payload_keys)
    ):
        raise _EditCoordinateError("edit", "A null replacementBase64 is not a deletion.")
    explicit = any(key in parsed for key in ("startLine", "startCol", "endLine", "endCol"))
    if explicit and "range" in parsed:
        raise _EditCoordinateError("range", "Provide a single coordinate representation.")
    if explicit or "range" in parsed:
        if operations - {"replace_range", "text_replace"}:
            raise _EditCoordinateError(
                "range", "A text range cannot be combined with another operation."
            )
        # replacement is the legacy fallback. An explicit text value,
        # including an empty deletion, always takes precedence.
        if "text" in parsed or "newText" in parsed:
            parsed.pop("replacement", None)
    payloads = [parsed[key] for key in payload_keys if key in parsed]
    if any(value != payloads[0] for value in payloads):
        raise _EditCoordinateError("edit", "Conflicting text replacement values.")
    for field in ("startLine", "startCol", "endLine", "endCol"):
        if field in parsed:
            parsed[field] = _edit_integer(parsed[field], field)
    if all(field in parsed for field in ("startLine", "startCol", "endLine", "endCol")) and (
        parsed["endLine"],
        parsed["endCol"],
    ) < (parsed["startLine"], parsed["startCol"]):
        raise _EditCoordinateError("range", "End of the text edit precedes its start")
    rng = parsed.get("range")
    if isinstance(rng, dict):
        rng = dict(rng)
        for end in ("start", "end"):
            position = rng.get(end)
            if not isinstance(position, dict):
                raise _EditCoordinateError(
                    end, "LSP position must contain line and character offsets"
                )
            position = dict(position)
            for field in ("line", "character"):
                position[field] = _edit_integer(position.get(field), field)
                if position[field] < 0:
                    raise _EditCoordinateError(field, "LSP offsets must be nonnegative")
            rng[end] = position
        start, end = rng["start"], rng["end"]
        if (end["line"], end["character"]) < (start["line"], start["character"]):
            raise _EditCoordinateError("range", "End of the LSP range precedes its start")
        parsed["range"] = rng
    elif isinstance(rng, (list, tuple)) and len(rng) == 2:
        parsed["range"] = [_edit_integer(value, "range index") for value in rng]
        if any(value < 0 for value in parsed["range"]):
            raise _EditCoordinateError("range", "Text edit indices must be nonnegative")
        if parsed["range"][1] < parsed["range"][0]:
            raise _EditCoordinateError("range", "End of the text edit precedes its start")
    return parsed


def _validate_text_edit_shape(edit: dict[str, Any]) -> dict[str, Any]:
    """Validate content-independent requirements and normalize the text alias."""
    parsed = dict(edit)
    if "newText" not in parsed and "text" in parsed:
        parsed["newText"] = parsed.pop("text")
    if not isinstance(parsed.get("newText"), str):
        raise ValueError("Each text edit requires a string newText or text")
    if not all(field in parsed for field in ("startLine", "startCol", "endLine", "endCol")):
        rng = parsed.get("range")
        if not isinstance(rng, dict) and not (isinstance(rng, (list, tuple)) and len(rng) == 2):
            raise ValueError(
                "Text edits require startLine/startCol/endLine/endCol or a normalizable range"
            )
    return parsed


def _lsp_position_to_line_col(
    lines: list[str], position: dict[str, int], surrogates: dict | None = None
) -> tuple[int, int]:
    """Convert default LSP UTF-16 offsets to Unity's 1-based codepoint columns."""
    if not isinstance(position, dict):
        raise ValueError("LSP position must contain line and character offsets")
    line = _edit_integer(position.get("line"), "line")
    character = _edit_integer(position.get("character"), "character")
    if line < 0 or line >= len(lines) or character < 0:
        raise ValueError("LSP position is outside the document")
    text = lines[line].removesuffix("\r")
    if text.isascii():
        return line + 1, min(character, len(text)) + 1
    # Index only the second UTF-16 units of astral characters. Scope this
    # cache to one immutable buffer, even when the caller edits sequentially.
    offsets = surrogates.get(line) if surrogates is not None else None
    if offsets is None:
        offsets = array(
            "I",
            (
                match.start() + i + 1
                for i, match in enumerate(re.finditer(r"[\U00010000-\U0010ffff]", text))
            ),
        )
        if surrogates is not None:
            surrogates[line] = offsets
    before = bisect_left(offsets, character)
    if before < len(offsets) and offsets[before] == character:
        raise ValueError("LSP position splits a UTF-16 surrogate pair")
    return line + 1, min(character - before, len(text)) + 1


def _split_uri(uri: str, *, mutation: bool = False) -> tuple[str, str]:
    """Preserve file identity until the selected Editor checks its Assets root."""
    validate_script_locator(uri)
    raw_path: str
    if uri.startswith("mcpforunity://path-v2/"):
        raw_path = uri[len("mcpforunity://path-v2/") :]
    elif uri.startswith("mcpforunity://path/"):
        if mutation and "%" in uri:
            raise ValueError(
                "Legacy script URI has ambiguous escaping. Use the raw Assets path or a fresh path-v2 URI."
            )
        raw_path = uri[len("mcpforunity://path/") :]
    elif uri.startswith("file://"):
        parsed = urlparse(uri)
        if parsed.query or parsed.fragment:
            raise ValueError("Script file URIs must not contain a query or fragment.")
        host = parsed.netloc or ""
        if host != host.strip():
            raise ValueError("Invalid script file URI host.")
        p = parsed.path or ""
        # UNC: file://server/share/... -> //server/share/...
        if host and host.lower() != "localhost":
            p = f"//{host}{p}"
        # Preserve leading slashes until the common decoding step.
        raw_path = p
    else:
        raw_path = uri

    explicit_uri = uri.startswith(("mcpforunity://path/", "mcpforunity://path-v2/", "file://"))
    decoded = unquote(raw_path, errors="strict" if explicit_uri else "replace").replace("\\", "/")
    if explicit_uri:
        validate_script_locator(decoded)
        if re.search(r"%(?:2f|5c)", raw_path, re.IGNORECASE):
            raise ValueError(
                "Ambiguous encoded separator. Use the raw Assets path or escape literal percent signs."
            )
        raw_path = decoded
    else:
        # A raw path owns its literal percent signs. Retain traversal/suffix refusals
        # without changing a directory such as Scripts%2fNested into two segments.
        raw_path = raw_path.replace("\\", "/")
        if ".." in decoded.split("/"):
            raise ValueError("Script URIs must not contain '..' segments.")
        if "%" in posixpath.basename(raw_path):
            script_name_from_filename(posixpath.basename(decoded))
    # Strip leading slash only for Windows drive-letter forms like "/C:/..."
    if re.match(r"^/[A-Za-z]:/", raw_path):
        raw_path = raw_path[1:]
    # Normalizing '..' away would silently re-root the request onto another file.
    if ".." in raw_path.split("/"):
        raise ValueError("Script URIs must not contain '..' segments.")
    # Use wire separators independently of the server host's operating system.
    # Never truncate at an Assets segment: it may belong to another project.
    norm = posixpath.normpath(raw_path)
    name = script_name_from_filename(posixpath.basename(norm))
    directory = posixpath.dirname(norm)
    if re.fullmatch(r"[A-Za-z]:", directory) and re.match(r"^[A-Za-z]:/", norm):
        directory += "/"
    if not _is_script_directory(directory):
        raise ValueError("Script URIs must resolve under 'Assets/' or an absolute project path.")
    return name, script_directory_parameter(directory)


def _is_script_directory(directory: str) -> bool:
    """Absolute directories require authoritative containment in the Editor."""
    return bool(directory) and (
        directory.split("/")[0].lower() == "assets"
        or directory.startswith("/")
        or re.match(r"^[A-Za-z]:/", directory) is not None
    )


@mcp_for_unity_tool(
    unity_target="manage_script",
    description=(
        """Apply small text edits to a C# script identified by URI.
    IMPORTANT: This tool replaces EXACT character positions. Always verify content at target lines/columns BEFORE editing!
    RECOMMENDED WORKFLOW:
        1. First call resources/read with start_line/line_count to verify exact content
        2. Count columns carefully (or use find_in_file to locate patterns)
        3. Apply your edit with precise coordinates
        4. Consider script_apply_edits with anchors for safer pattern-based replacements
    Notes:
        - For method/class operations, use script_apply_edits (safer, structured edits)
        - For pattern-based replacements, consider anchor operations in script_apply_edits
        - newText is literal: whitespace and line endings are preserved exactly, with no indentation or newline padding
        - End positions are exclusive; line endings outside the range remain. Include a boundary newline in newText only when the intended result needs an additional one.
        - options.preview=true prepares a complete read-only proposal with target paths and hashes; older Unity packages reject the safe preview action and require an upgrade
        - Lines, columns are 1-indexed
        - Tabs count as 1 column"""
    ),
    annotations=ToolAnnotations(
        title="Apply Text Edits",
        destructiveHint=True,
    ),
)
async def apply_text_edits(
    ctx: Context,
    uri: Annotated[
        str,
        "Use a literal Assets/... path, file:// URI or the returned mcpforunity://path-v2/... or mcpforunity://path/... URI unchanged. For legacy path/ URIs containing %, use the literal Assets path.",
    ],
    edits: Annotated[
        list[dict[str, Any]],
        "List of edits to apply to the script, i.e. a list of {startLine,startCol,endLine,endCol,newText} (1-indexed!)",
    ],
    precondition_sha256: Annotated[
        str,
        "SHA256 from get_sha or a read; required by the Editor. Without it the call writes nothing and returns precondition_required with current_sha256.",
    ]
    | None = None,
    strict: Annotated[bool, "Optional strict flag, used to enforce strict mode"] | None = None,
    options: Annotated[
        dict[str, Any],
        "Editor options. verification='auto' (default) adds bounded post-save analysis and compile observations; 'off' defers them.",
    ]
    | None = None,
) -> dict[str, Any]:
    try:
        opts = _normalize_script_options(options)
    except ValueError as exc:
        return {"success": False, "code": "invalid_options", "message": str(exc)}
    try:
        edits = [_normalize_edit_coordinates(edit) for edit in edits]
    except ValueError as exc:
        return {"success": False, "code": "invalid_range", "message": str(exc)}
    try:
        if not edits:
            raise ValueError("At least one text edit is required")
        edits = [_validate_text_edit_shape(edit) for edit in edits]
    except ValueError as exc:
        return {"success": False, "code": "missing_field", "message": str(exc)}
    logger.info("Processing apply_text_edits")
    try:
        name, directory = _split_uri(uri, mutation=True)
    except ValueError as exc:
        return {"success": False, "code": "invalid_uri", "message": str(exc)}
    name_error = _validate_script_name(name)
    if name_error:
        return {"success": False, "code": "bad_name", "message": name_error}
    unity_instance = None

    # Normalize common aliases/misuses for resilience:
    # - Accept LSP-style range objects: {range:{start:{line,character}, end:{...}}, newText|text}
    # - Accept index ranges as a 2-int array: {range:[startIndex,endIndex], text}
    # If normalization is required, read current contents to map indices -> 1-based line/col.
    def _needs_normalization(arr: list[dict[str, Any]]) -> bool:
        for e in arr or []:
            if (
                ("startLine" not in e)
                or ("startCol" not in e)
                or ("endLine" not in e)
                or ("endCol" not in e)
                or ("newText" not in e and "text" in e)
            ):
                return True
        return False

    normalized_edits: list[dict[str, Any]] = []
    warnings: list[str] = []
    needs_conversion = _needs_normalization(edits)
    if needs_conversion:
        # Read file to support index->line/col conversion when needed
        unity_instance = await get_unity_instance_from_context(ctx)
        read_resp = await send_with_unity_instance(
            transport.legacy.unity_connection.async_send_command_with_retry,
            unity_instance,
            "manage_script",
            {
                "action": "read",
                "name": name,
                "path": directory,
            },
        )
        if not (isinstance(read_resp, dict) and read_resp.get("success")):
            return (
                read_resp
                if isinstance(read_resp, dict)
                else {"success": False, "message": str(read_resp)}
            )
        data = read_resp.get("data", {})
        contents = data.get("contents")
        if not contents and data.get("contentsEncoded") and data.get("encodedContents"):
            try:
                contents = base64.b64decode(data.get("encodedContents", "").encode("utf-8")).decode(
                    "utf-8", "replace"
                )
            except Exception:
                contents = contents or ""
        if not isinstance(contents, str) or data.get("truncated") or data.get("lineWindowApplied"):
            return {
                "success": False,
                "code": "incomplete_read",
                "message": "Position conversion requires a complete script.",
            }
        if precondition_sha256 is not None:
            import hashlib

            read_sha = hashlib.sha256(contents.encode("utf-8")).hexdigest()
            if read_sha != precondition_sha256.lower():
                return {
                    "success": False,
                    "code": "stale_file",
                    "message": "The script changed before position conversion.",
                    "data": {"current_sha256": read_sha},
                }
        source_lines, line_starts = (
            _script_lines_and_starts(contents) if isinstance(contents, str) else ([], [])
        )

        # Helper to map 0-based character index to 1-based line/col
        def line_col_from_index(idx: int) -> tuple[int, int]:
            if not isinstance(contents, str) or idx < 0 or idx > len(contents):
                raise ValueError("Text edit index is outside the document")
            line = bisect_right(line_starts, idx) - 1
            if line < 0:
                raise ValueError("Text edit index is outside the document")
            column = idx - line_starts[line]
            if column > len(source_lines[line]):
                raise ValueError("Text edit index is inside a CRLF newline")
            return line + 1, column + 1

        surrogates = {}
        for e in edits or []:
            e2 = dict(e)
            # Map text->newText if needed
            if "newText" not in e2 and "text" in e2:
                e2["newText"] = e2.pop("text")

            if "startLine" in e2 and "startCol" in e2 and "endLine" in e2 and "endCol" in e2:
                # Guard: explicit fields must be 1-based.
                zero_based = False
                for k in ("startLine", "startCol", "endLine", "endCol"):
                    if e2[k] < 1:
                        zero_based = True
                if zero_based:
                    if strict:
                        return {
                            "success": False,
                            "code": "zero_based_explicit_fields",
                            "message": "Explicit line/col fields are 1-based; received zero-based.",
                            "data": {"normalizedEdits": normalized_edits},
                        }
                    # Normalize by clamping to 1 and warn
                    for k in ("startLine", "startCol", "endLine", "endCol"):
                        if e2[k] < 1:
                            e2[k] = 1
                    warnings.append("zero_based_explicit_fields_normalized")
                normalized_edits.append(e2)
                continue

            rng = e2.get("range")
            if isinstance(rng, dict):
                # LSP defaults to UTF-16 offsets; explicit coordinates use codepoints.
                s = rng.get("start")
                t = rng.get("end")
                try:
                    e2["startLine"], e2["startCol"] = _lsp_position_to_line_col(
                        source_lines, s, surrogates
                    )
                    e2["endLine"], e2["endCol"] = _lsp_position_to_line_col(
                        source_lines, t, surrogates
                    )
                except (ValueError, TypeError, OverflowError) as exc:
                    return {"success": False, "code": "invalid_range", "message": str(exc)}
                e2.pop("range", None)
                normalized_edits.append(e2)
                continue
            if isinstance(rng, (list, tuple)) and len(rng) == 2:
                try:
                    a, b = rng
                    if b < a:
                        raise ValueError("Text edit end precedes its start.")
                    sl, sc = line_col_from_index(a)
                    el, ec = line_col_from_index(b)
                    e2["startLine"] = sl
                    e2["startCol"] = sc
                    e2["endLine"] = el
                    e2["endCol"] = ec
                    e2.pop("range", None)
                    normalized_edits.append(e2)
                    continue
                except (ValueError, TypeError, OverflowError) as exc:
                    return {"success": False, "code": "invalid_range", "message": str(exc)}
            # Could not normalize this edit
            return {
                "success": False,
                "code": "missing_field",
                "message": "apply_text_edits requires startLine/startCol/endLine/endCol/newText or a normalizable 'range'",
                "data": {
                    "expected": ["startLine", "startCol", "endLine", "endCol", "newText"],
                    "got": e,
                },
            }
    else:
        # Even when edits appear already in explicit form, validate 1-based coordinates.
        normalized_edits = []
        for e in edits or []:
            e2 = dict(e)
            has_all = all(k in e2 for k in ("startLine", "startCol", "endLine", "endCol"))
            if has_all:
                zero_based = False
                for k in ("startLine", "startCol", "endLine", "endCol"):
                    if e2[k] < 1:
                        zero_based = True
                if zero_based:
                    if strict:
                        return {
                            "success": False,
                            "code": "zero_based_explicit_fields",
                            "message": "Explicit line/col fields are 1-based; received zero-based.",
                            "data": {"normalizedEdits": [e2]},
                        }
                    for k in ("startLine", "startCol", "endLine", "endCol"):
                        if e2[k] < 1:
                            e2[k] = 1
                    if "zero_based_explicit_fields_normalized" not in warnings:
                        warnings.append("zero_based_explicit_fields_normalized")
            normalized_edits.append(e2)

    # Preflight: detect overlapping ranges among normalized line/col spans
    def _pos_tuple(e: dict[str, Any], key_start: bool) -> tuple[int, int]:
        return (
            e["startLine"] if key_start else e["endLine"],
            e["startCol"] if key_start else e["endCol"],
        )

    def _le(a: tuple[int, int], b: tuple[int, int]) -> bool:
        return a[0] < b[0] or (a[0] == b[0] and a[1] <= b[1])

    # Consider only true replace ranges (non-zero length). Pure insertions (zero-width) don't overlap.
    spans = []
    for e in normalized_edits or []:
        try:
            s = _pos_tuple(e, True)
            t = _pos_tuple(e, False)
            if t < s:
                return {
                    "success": False,
                    "code": "invalid_range",
                    "message": "Text edit end precedes its start.",
                }
            if s != t:
                spans.append((s, t))
        except Exception:
            # If coordinates missing or invalid, let the server validate later
            pass

    if spans:
        spans_sorted = sorted(spans, key=lambda p: (p[0][0], p[0][1]))
        for i in range(1, len(spans_sorted)):
            prev_end = spans_sorted[i - 1][1]
            curr_start = spans_sorted[i][0]
            # Overlap if prev_end > curr_start (strict), i.e., not prev_end <= curr_start
            if not _le(prev_end, curr_start):
                conflicts = [
                    {
                        "startA": {
                            "line": spans_sorted[i - 1][0][0],
                            "col": spans_sorted[i - 1][0][1],
                        },
                        "endA": {
                            "line": spans_sorted[i - 1][1][0],
                            "col": spans_sorted[i - 1][1][1],
                        },
                        "startB": {"line": spans_sorted[i][0][0], "col": spans_sorted[i][0][1]},
                        "endB": {"line": spans_sorted[i][1][0], "col": spans_sorted[i][1][1]},
                    }
                ]
                return {
                    "success": False,
                    "code": "overlap",
                    "data": {"status": "overlap", "conflicts": conflicts},
                }

    # Note: Do not auto-compute precondition if missing; callers should supply it
    # via mcp__unity__get_sha or a prior read. This avoids hidden extra calls and
    # preserves existing call-count expectations in clients/tests.

    # Default options: for multi-span batches, prefer atomic to avoid mid-apply imbalance
    try:
        if len(normalized_edits) > 1 and "applyMode" not in opts:
            opts["applyMode"] = "atomic"
    except Exception:
        pass
    # Support optional debug preview for span-by-span simulation without write
    if opts.get("debug_preview") and not opts.get("preview"):
        try:
            import difflib

            # Apply locally to preview final result
            lines = []
            # Build an indexable original from a read if we normalized from read; otherwise skip
            prev = ""
            # We cannot guarantee file contents here without a read; return normalized spans only
            return {
                "success": True,
                "message": "Preview only (no write)",
                "data": {"normalizedEdits": normalized_edits, "preview": True},
            }
        except Exception as e:
            return {
                "success": False,
                "code": "preview_failed",
                "message": f"debug_preview failed: {e}",
                "data": {"normalizedEdits": normalized_edits},
            }

    params = {
        "action": "apply_text_edits",
        "name": name,
        "path": directory,
        "edits": normalized_edits,
        "precondition_sha256": precondition_sha256,
        "options": opts,
    }
    params = {k: v for k, v in params.items() if v is not None}

    if not needs_conversion:
        unity_instance = await get_unity_instance_from_context(ctx)

    if opts.get("preview"):
        from services.tools.script_apply_edits import _prepared_handoff

        params["action"] = "preview_text_edits"
        response = await send_with_unity_instance(
            transport.legacy.unity_connection.async_send_command_with_retry,
            unity_instance,
            "manage_script",
            params,
        )
        prepared = await _prepared_handoff(
            response, unity_instance, script_source_candidates(name, directory)
        )
        if prepared.get("success"):
            prepared["data"]["normalizedEdits"] = normalized_edits
        return prepared

    async def _preview_for_recovery(preview_params):
        return await send_with_unity_instance(
            transport.legacy.unity_connection.async_send_command_with_retry,
            unity_instance,
            "manage_script",
            preview_params,
        )

    recovery = await prepare_edit_recovery(unity_instance, params, _preview_for_recovery)
    if isinstance(recovery, dict):
        return recovery
    pre_sha, expected_sha = recovery

    async def _verify_edit():
        if await verify_edit_by_sha(
            unity_instance, params["name"], params["path"], pre_sha, expected_sha=expected_sha
        ):
            return {
                "success": True,
                "message": "Edit applied (verified after domain reload).",
                "data": {
                    "normalizedEdits": normalized_edits,
                    "sha256": expected_sha,
                    "path": script_source_candidates(params["name"], params["path"])[0],
                },
            }
        return {
            "success": False,
            "code": "edit_unconfirmed",
            "message": "The edit response was lost; inspect the script before retrying.",
            "data": {"execution_status": "unknown", "retry_safe": False},
        }

    resp = await send_mutation(
        ctx, unity_instance, "manage_script", params, verify_after_disconnect=_verify_edit
    )
    resp = checked_prepared_edit(resp, recovery)
    if isinstance(resp, dict):
        data = resp.setdefault("data", {})
        data.setdefault("normalizedEdits", normalized_edits)
        if warnings:
            data.setdefault("warnings", warnings)
        if resp.get("success") and opts.get("force_sentinel_reload"):
            # Optional: flip sentinel via menu if explicitly requested
            try:
                import asyncio
                from contextvars import Context as TaskContext
                import re
                from services.execution_receipt_context import owned_to_thread

                def _selected_status() -> dict | None:
                    # Alias selections are checked by the selected connection;
                    # never substitute another project's readiness state.
                    target_hash = (unity_instance or "").rsplit("@", 1)[-1]
                    if not re.fullmatch(r"[0-9a-fA-F]{8}(?:[0-9a-fA-F]{8})?", target_hash):
                        return None
                    return transport.legacy.unity_connection.read_status_file(target_hash)

                async def _flip_async():
                    try:
                        await asyncio.sleep(0.1)
                        st = await owned_to_thread(_selected_status)
                        if st and st.get("reloading"):
                            return
                        await transport.legacy.unity_connection.async_send_command_with_retry(
                            "execute_menu_item",
                            {"menuPath": "MCP/Flip Reload Sentinel"},
                            max_retries=0,
                            retry_ms=0,
                            instance_id=unity_instance,
                        )
                    except Exception:
                        pass

                # The selected legacy command outlives this request and needs no
                # request Context, released response owner, or delivery identity.
                from services.execution_receipt_context import execution_owner

                if execution_owner.get() is not None:
                    # Protected full invocations await this requested native work;
                    # it must not escape into the empty-context background path.
                    await _flip_async()
                else:
                    task = asyncio.create_task(_flip_async(), context=TaskContext())
                    _background_tasks.add(task)
                    task.add_done_callback(_background_tasks.discard, context=TaskContext())
            except Exception:
                pass
        return await complete_edit(
            ctx,
            unity_instance,
            resp,
            [confirmed_script_path(params["name"], params["path"], resp)],
            mode=opts.get("verification", "auto"),
        )
    return {"success": False, "message": str(resp)}


@mcp_for_unity_tool(
    unity_target="manage_script",
    description="Create a new C# script at the given project path.",
    annotations=ToolAnnotations(
        title="Create Script",
        destructiveHint=True,
    ),
)
async def create_script(
    ctx: Context,
    path: Annotated[
        str, "Path under Assets/ to create the script at, e.g., 'Assets/Scripts/My.cs'"
    ],
    contents: Annotated[
        str,
        "Contents of the script to create (plain text C# code). The server handles Base64 encoding.",
    ],
    script_type: Annotated[str, "Script type (e.g., 'C#')"] | None = None,
    namespace: Annotated[str, "Namespace for the script"] | None = None,
    verification: Annotated[
        Literal["auto", "off"],
        "Bounded post-save source verification, with continuation for pending analysis.",
    ] = "auto",
) -> dict[str, Any]:
    logger.info("Processing create_script")
    # Apply wire path separators independently of the MCP server's operating system.
    raw_path = (path or "").replace("\\", "/")
    norm_path = posixpath.normpath(raw_path)
    name = posixpath.splitext(posixpath.basename(norm_path))[0]
    try:
        validate_script_locator(raw_path)
        directory = script_directory_parameter(posixpath.dirname(norm_path))
    except ValueError as exc:
        return {"success": False, "code": "bad_path", "message": str(exc)}
    if not directory or directory.split("/")[0].lower() != "assets":
        return {
            "success": False,
            "code": "path_outside_assets",
            "message": f"path must be under 'Assets/'; got '{path}'.",
        }
    if ".." in raw_path.split("/") or norm_path.startswith("/"):
        return {
            "success": False,
            "code": "bad_path",
            "message": "path must not contain traversal or be absolute.",
        }
    if not name:
        return {
            "success": False,
            "code": "bad_path",
            "message": "path must include a script file name.",
        }
    if not norm_path.lower().endswith(".cs"):
        return {
            "success": False,
            "code": "bad_extension",
            "message": "script file must end with .cs.",
        }
    name_error = _validate_script_name(name)
    if name_error:
        return {"success": False, "code": "bad_name", "message": name_error}
    params: dict[str, Any] = {
        "action": "create",
        "name": name,
        "path": directory,
        "namespace": namespace,
        "scriptType": script_type,
    }
    if contents:
        params["encodedContents"] = base64.b64encode(contents.encode("utf-8")).decode("utf-8")
        params["contentsEncoded"] = True
    params = {k: v for k, v in params.items() if v is not None}
    unity_instance = await get_unity_instance_from_context(ctx)

    async def _verify_create():
        verify = await send_with_unity_instance(
            transport.legacy.unity_connection.async_send_command_with_retry,
            unity_instance,
            "manage_script",
            {"action": "read", "name": name, "path": directory},
        )
        if (
            isinstance(verify, dict)
            and _is_expected_script_read(verify, contents)
            and observed_script_path(name, directory, verify)
        ):
            return {
                "success": True,
                "message": "Script created (verified after domain reload).",
                "data": verify.get("data"),
            }
        return None

    resp = await send_mutation(
        ctx, unity_instance, "manage_script", params, verify_after_disconnect=_verify_create
    )
    return (
        await complete_edit(
            ctx,
            unity_instance,
            resp,
            [confirmed_script_path(name, directory, resp)],
            mode=verification,
        )
        if isinstance(resp, dict)
        else {"success": False, "message": str(resp)}
    )


@mcp_for_unity_tool(
    unity_target="manage_script",
    description="Delete a C# script by URI or Assets-relative path.",
    annotations=ToolAnnotations(
        title="Delete Script",
        destructiveHint=True,
    ),
)
async def delete_script(
    ctx: Context,
    uri: Annotated[
        str,
        "Use a literal Assets/... path, file:// URI or the returned mcpforunity://path-v2/... or mcpforunity://path/... URI unchanged. For legacy path/ URIs containing %, use the literal Assets path.",
    ],
    verification: Annotated[
        Literal["auto", "off"], "Bounded post-delete compile/source observations."
    ] = "auto",
) -> dict[str, Any]:
    """Delete a C# script by URI."""
    logger.info("Processing delete_script")
    try:
        name, directory = _split_uri(uri, mutation=True)
    except ValueError as exc:
        return {"success": False, "code": "invalid_uri", "message": str(exc)}
    name_error = _validate_script_name(name)
    if name_error:
        return {"success": False, "code": "bad_name", "message": name_error}
    params = {"action": "delete", "name": name, "path": directory}
    unity_instance = await get_unity_instance_from_context(ctx)

    async def _verify_delete():
        verify = await send_with_unity_instance(
            transport.legacy.unity_connection.async_send_command_with_retry,
            unity_instance,
            "manage_script",
            {"action": "read", "name": name, "path": directory},
        )
        missing = _missing_script_path(verify, name, directory)
        if missing:
            return {
                "success": True,
                "message": "Script deleted (verified after domain reload).",
                "data": {"path": missing},
            }
        return None

    resp = await send_mutation(
        ctx, unity_instance, "manage_script", params, verify_after_disconnect=_verify_delete
    )
    return (
        await complete_edit(
            ctx,
            unity_instance,
            resp,
            [confirmed_script_path(name, directory, resp)],
            mode=verification,
            deleted=True,
        )
        if isinstance(resp, dict)
        else {"success": False, "message": str(resp)}
    )


@mcp_for_unity_tool(
    unity_target="manage_script",
    description="Validate a C# script and report diagnostics, the effective validation engine, and context limitations. This does not trigger Unity project compilation.",
    annotations=ToolAnnotations(
        title="Validate Script",
        readOnlyHint=True,
        destructiveHint=False,
        idempotentHint=True,
        openWorldHint=False,
    ),
)
async def validate_script(
    ctx: Context,
    uri: Annotated[
        str,
        "Use a literal Assets/... path, file:// URI or the returned mcpforunity://path-v2/... or mcpforunity://path/... URI unchanged. For legacy path/ URIs containing %, use the literal Assets path.",
    ],
    level: Annotated[
        Literal["basic", "standard"],
        "basic checks structure; standard adds available compiler syntax and heuristic Unity rules. See returned validation capabilities.",
    ] = "basic",
    include_diagnostics: Annotated[bool, "Include full diagnostics and summary"] = False,
) -> dict[str, Any]:
    logger.info("Processing validate_script")
    try:
        name, directory = _split_uri(uri)
    except ValueError as exc:
        return {"success": False, "code": "invalid_uri", "message": str(exc)}
    if level not in ("basic", "standard"):
        return {
            "success": False,
            "code": "bad_level",
            "message": "level must be 'basic' or 'standard'.",
        }
    name_error = _validate_script_name(name)
    if name_error:
        return {"success": False, "code": "bad_name", "message": name_error}
    unity_instance = await get_unity_instance_from_context(ctx)
    params = {
        "action": "validate",
        "name": name,
        "path": directory,
        "level": level,
    }
    resp = await send_with_unity_instance(
        transport.legacy.unity_connection.async_send_command_with_retry,
        unity_instance,
        "manage_script",
        params,
    )
    if isinstance(resp, dict) and resp.get("success"):
        data = resp.get("data", {})
        diags = data.get("diagnostics", []) or []
        validation = data.get("validation") or {
            "requestedLevel": level,
            "effectiveLevel": "unknown",
            "engine": "unknown",
            "limitations": ["The connected Editor did not report validation capabilities."],
        }
        warnings = sum(1 for d in diags if str(d.get("severity", "")).lower() == "warning")
        errors = sum(1 for d in diags if str(d.get("severity", "")).lower() in ("error", "fatal"))
        if include_diagnostics:
            return {
                "success": True,
                "data": {
                    "diagnostics": diags,
                    "summary": {"warnings": warnings, "errors": errors},
                    "validation": validation,
                },
            }
        return {
            "success": True,
            "data": {
                "warnings": warnings,
                "errors": errors,
                "validation": validation,
                "diagnostic_sample": [
                    {
                        key: value[:1024] if isinstance(value, str) else value
                        for key, value in diagnostic.items()
                        if key
                        in {"id", "code", "severity", "message", "path", "line", "column", "col"}
                        and isinstance(value, (str, int, float, bool, type(None)))
                    }
                    for diagnostic in diags[:10]
                ],
            },
        }
    return resp if isinstance(resp, dict) else {"success": False, "message": str(resp)}


@mcp_for_unity_tool(
    description=(
        "Compatibility router for legacy script operations. Prefer apply_text_edits (ranges) or "
        "script_apply_edits (structured) for edits. Read-only action: read. Use start_line and "
        "line_count to read a window when the full result exceeds the native response limit. "
        "Read digests always cover the whole source. Modifying actions: create, delete."
    ),
    annotations=ToolAnnotations(
        title="Manage Script",
        destructiveHint=True,
    ),
)
async def manage_script(
    ctx: Context,
    action: Annotated[
        Literal["create", "read", "delete"], "Perform CRUD operations on C# scripts."
    ],
    name: Annotated[str, "Script name (no .cs extension)", "Name of the script to create"],
    path: Annotated[
        str,
        "Asset path (default: 'Assets/')",
        "Path under Assets/ to create the script at, e.g., 'Assets/Scripts/My.cs'",
    ],
    contents: Annotated[str, "Contents of the script to create", "C# code for 'create' action"]
    | None = None,
    script_type: Annotated[str, "Script type (e.g., 'C#')", "Type hint (e.g., 'MonoBehaviour')"]
    | None = None,
    namespace: Annotated[str, "Namespace for the script"] | None = None,
    verification: Annotated[
        Literal["auto", "off"], "Bounded post-write source verification for create/delete."
    ] = "auto",
    start_line: Annotated[
        int | None,
        Field(strict=True, ge=1, le=2_147_483_647, description="First source line (read only)."),
    ] = None,
    line_count: Annotated[
        int | None,
        Field(
            strict=True, ge=1, le=2_147_483_647, description="Maximum lines to return (read only)."
        ),
    ] = None,
) -> dict[str, Any]:
    logger.info("Processing manage_script")
    try:
        name_error = _validate_script_name(name)
        if name_error:
            return {"success": False, "code": "bad_name", "message": name_error}
        if action != "read" and (start_line is not None or line_count is not None):
            return {"success": False, "message": "start_line and line_count require action=read."}
        if len(script_source_candidates(name, path)) == 1:
            path = script_directory_parameter(path)
        # Prepare parameters for Unity
        params = {
            "action": action,
            "name": name,
            "path": path,
            "namespace": namespace,
            "scriptType": script_type,
            "start_line": start_line,
            "line_count": line_count,
        }

        # Base64 encode the contents if they exist to avoid JSON escaping issues
        if contents:
            if action == "create":
                params["encodedContents"] = base64.b64encode(contents.encode("utf-8")).decode(
                    "utf-8"
                )
                params["contentsEncoded"] = True
            else:
                params["contents"] = contents

        params = {k: v for k, v in params.items() if v is not None}
        unity_instance = await get_unity_instance_from_context(ctx)

        if action == "read":
            response = await send_with_unity_instance(
                transport.legacy.unity_connection.async_send_command_with_retry,
                unity_instance,
                "manage_script",
                params,
                retry_on_reload=True,
            )
        else:
            if len(script_source_candidates(name, path)) > 1:
                observed = await send_with_unity_instance(
                    transport.legacy.unity_connection.async_send_command_with_retry,
                    unity_instance,
                    "manage_script",
                    {"action": "get_sha", "name": name, "path": path},
                )
                bound = (
                    observed_script_path(name, path, observed)
                    if isinstance(observed, dict) and observed.get("success") is True
                    else _missing_script_path(observed, name, path)
                )
                if not bound:
                    return {
                        "success": False,
                        "code": "unconfirmed_script_path",
                        "message": "The Editor did not identify the requested script.",
                    }
                params["name"], params["path"] = split_script_path(bound)

            async def _verify_mutation():
                verify = await send_with_unity_instance(
                    transport.legacy.unity_connection.async_send_command_with_retry,
                    unity_instance,
                    "manage_script",
                    {"action": "read", "name": params["name"], "path": params["path"]},
                )
                if (
                    action == "create"
                    and isinstance(verify, dict)
                    and _is_expected_script_read(verify, contents)
                    and observed_script_path(params["name"], params["path"], verify)
                ):
                    return {
                        "success": True,
                        "message": "Script created (verified after domain reload).",
                        "data": verify.get("data"),
                    }
                if action == "delete":
                    missing = _missing_script_path(verify, params["name"], params["path"])
                    if missing:
                        return {
                            "success": True,
                            "message": "Script deleted (verified after domain reload).",
                            "data": {"path": missing},
                        }
                return None

            response = await send_mutation(
                ctx,
                unity_instance,
                "manage_script",
                params,
                verify_after_disconnect=_verify_mutation,
            )
            response = await complete_edit(
                ctx,
                unity_instance,
                response,
                [confirmed_script_path(params["name"], params["path"], response)],
                mode=verification,
                deleted=action == "delete",
            )

        if isinstance(response, dict):
            if response.get("success"):
                if (
                    action == "read"
                    and isinstance(response.get("data"), dict)
                    and "path" in response["data"]
                    and not observed_script_path(name, path, response)
                ):
                    return {
                        "success": False,
                        "code": "unconfirmed_script_path",
                        "message": "The Editor returned a different script.",
                    }
                if response.get("data", {}).get("contentsEncoded"):
                    decoded_contents = base64.b64decode(response["data"]["encodedContents"]).decode(
                        "utf-8"
                    )
                    response["data"]["contents"] = decoded_contents
                    del response["data"]["encodedContents"]
                    del response["data"]["contentsEncoded"]

                return {
                    "success": True,
                    "message": response.get("message", "Operation successful."),
                    "data": response.get("data"),
                }
            return response

        return {"success": False, "message": str(response)}

    except Exception as e:
        return {
            "success": False,
            "message": f"Python error managing script: {str(e)}",
        }


@mcp_for_unity_tool(
    unity_target=None,
    group=None,
    description=(
        """Get manage_script capabilities (supported ops, limits, and guards).
    Returns:
        - ops: list of supported structured ops
        - text_ops: list of supported text ops
        - max_edit_payload_bytes: server edit payload cap
        - guards: header/using guard enabled flag"""
    ),
    annotations=ToolAnnotations(
        title="Manage Script Capabilities",
        readOnlyHint=True,
        destructiveHint=False,
        idempotentHint=True,
        openWorldHint=False,
    ),
)
async def manage_script_capabilities(ctx: Context) -> dict[str, Any]:
    logger.info("Processing manage_script_capabilities")
    try:
        # Keep in sync with server/Editor ManageScript implementation
        ops = [
            "replace_class",
            "delete_class",
            "replace_method",
            "delete_method",
            "insert_method",
            "anchor_insert",
            "anchor_delete",
            "anchor_replace",
        ]
        text_ops = ["replace_range", "regex_replace", "prepend", "append"]
        # Match the Editor's ManageScript.MaxEditPayloadBytes text-edit budget.
        max_edit_payload_bytes = 2048 * 1024
        guards = {"using_guard": True}
        extras = {"get_sha": True}
        return {
            "success": True,
            "data": {
                "ops": ops,
                "text_ops": text_ops,
                "max_edit_payload_bytes": max_edit_payload_bytes,
                "guards": guards,
                "extras": extras,
                "post_edit_verification": {
                    "availability": "static_contract",
                    "default": "auto",
                    "opt_out": "off",
                    "analyzer_configuration": "unobserved",
                    "observe_with": {"tool": "manage_script_quality", "action": "capabilities"},
                },
            },
        }
    except Exception as e:
        return {"success": False, "error": f"capabilities error: {e}"}


@mcp_for_unity_tool(
    unity_target="manage_script",
    description="Get SHA256 and basic metadata for a Unity C# script without returning file contents. Requires a script path under Assets/ or a script URI.",
    annotations=ToolAnnotations(
        title="Get SHA",
        readOnlyHint=True,
        destructiveHint=False,
        idempotentHint=True,
        openWorldHint=False,
    ),
)
async def get_sha(
    ctx: Context,
    uri: Annotated[
        str,
        "Use a literal Assets/... path, file:// URI or the returned mcpforunity://path-v2/... or mcpforunity://path/... URI unchanged. For legacy path/ URIs containing %, use the literal Assets path.",
    ],
) -> dict[str, Any]:
    logger.info("Processing get_sha")
    try:
        name, directory = _split_uri(uri)
        name_error = _validate_script_name(name)
        if name_error:
            return {"success": False, "code": "bad_name", "message": name_error}
        unity_instance = await get_unity_instance_from_context(ctx)
        params = {"action": "get_sha", "name": name, "path": directory}
        resp = await send_with_unity_instance(
            transport.legacy.unity_connection.async_send_command_with_retry,
            unity_instance,
            "manage_script",
            params,
        )
        if isinstance(resp, dict) and resp.get("success"):
            data = resp.get("data", {})
            minimal = {
                "sha256": data.get("sha256"),
                "bytes_sha256": data.get("bytes_sha256"),
                "lengthBytes": data.get("lengthBytes"),
            }
            return {"success": True, "data": minimal}
        return resp if isinstance(resp, dict) else {"success": False, "message": str(resp)}
    except Exception as e:
        return {"success": False, "message": f"get_sha error: {e}"}

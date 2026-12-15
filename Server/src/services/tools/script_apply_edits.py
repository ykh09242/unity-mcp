import asyncio
import base64
import hashlib
import json
import logging
import math
import re
from bisect import bisect_right
from dataclasses import dataclass
from functools import partial
from pathlib import PurePosixPath, PureWindowsPath
from threading import Event
from typing import Annotated, Any, Callable, TypeVar, Union

from core.config import config
from fastmcp import Context
from mcp.types import ToolAnnotations
from services.registry import mcp_for_unity_tool
from services.reference_graph.mutation_tracking import tracked_mutation
from services.script_edit_normalization import (
    _err,
    _normalize_edit_scalars,
    normalize_script_edits,
    validate_script_edits,
)
from services.tools import bounded_regex, get_unity_instance_from_context
from services.tools.manage_script import (
    _edit_integer,
    _lsp_position_to_line_col,
    _normalize_script_options,
    _script_lines_and_starts,
    _split_uri,
    _validate_script_name,
)
from services.tools.refresh_unity import prepare_edit_recovery, send_mutation, verify_edit_by_sha
from services.animator_actions import unique_input_fields
from services.verification.edits import complete_edit
from transport.legacy.unity_connection import async_send_command_with_retry
from transport.plugin_hub import capture_http_request_budget
from transport.unity_transport import send_with_unity_instance
from utils.script_paths import (
    legacy_script_filename,
    confirmed_script_path,
    observed_script_path,
    script_source_candidates,
    split_script_path,
)

logger = logging.getLogger("mcp-for-unity-server")


_REGEX_WORKERS = bounded_regex._REGEX_WORKERS
_RegexResult = TypeVar("_RegexResult")


async def _run_regex_work(
    budget: bounded_regex.WorkBudget, work: Callable[[], _RegexResult]
) -> _RegexResult:
    return await bounded_regex.run_work(budget, work, workers=_REGEX_WORKERS)


def _iter_csharp_tokens(text: str):
    """Iterate over C# source text yielding (position, char, is_code, interp_depth).

    A single-pass lexer that handles all C# string/comment variants:
    - Regular strings ("..." with \\ escaping)
    - Verbatim strings (@"..." with "" escaping)
    - Interpolated strings ($"..." with {/} depth tracking, {{/}} escapes)
    - Verbatim interpolated ($@"..." / @$"...")
    - Raw string literals (C# 11: triple+ quotes)
    - Char literals ('...')
    - Single-line comments (//...)
    - Multi-line comments (/*...*/)

    Yields (position, char, is_code, interp_depth) for every character.
    is_code is False inside strings/comments, True for real code.
    interp_depth tracks nesting inside interpolation holes (0 = string content).
    """
    i = 0
    end = len(text)
    dollar_run_end = 0
    while i < end:
        c = text[i]
        nxt = text[i + 1] if i + 1 < end else "\0"

        # Single-line comment
        if c == "/" and nxt == "/":
            yield (i, c, False, 0)
            i += 1
            while i < end and text[i] != "\n":
                yield (i, text[i], False, 0)
                i += 1
            if i < end:
                yield (i, text[i], True, 0)  # newline itself is code
                i += 1
            continue

        # Multi-line comment
        if c == "/" and nxt == "*":
            yield (i, c, False, 0)
            i += 1
            yield (i, text[i], False, 0)
            i += 1
            while i + 1 < end:
                yield (i, text[i], False, 0)
                if text[i] == "*" and text[i + 1] == "/":
                    i += 1
                    yield (i, text[i], False, 0)
                    i += 1
                    break
                i += 1
            else:
                if i < end:
                    yield (i, text[i], False, 0)
                    i += 1
            continue

        # Interpolated raw string: $"""...""" or $$"""...""" etc. (C# 11)
        # Must check BEFORE regular $" and BEFORE plain """
        if c == "$" and i >= dollar_run_end:
            dollar_count = 1
            while i + dollar_count < end and text[i + dollar_count] == "$":
                dollar_count += 1
            after_dollars = i + dollar_count
            # A non-raw dollar run still reaches the ordinary lexer below;
            # avoid probing the same remaining run again at every character.
            dollar_run_end = after_dollars
            if (
                after_dollars + 2 < end
                and text[after_dollars] == '"'
                and text[after_dollars + 1] == '"'
                and text[after_dollars + 2] == '"'
            ):
                q = 3
                while after_dollars + q < end and text[after_dollars + q] == '"':
                    q += 1
                # Yield all prefix chars ($s and quotes) as non-code
                for _ in range(dollar_count + q):
                    yield (i, text[i], False, 0)
                    i += 1
                # Scan body with interpolation tracking
                interp_depth = 0
                while i < end:
                    ch = text[i]
                    if interp_depth > 0:
                        # Inside interpolation hole — code
                        if ch == "{":
                            interp_depth += 1
                            yield (i, ch, True, interp_depth)
                            i += 1
                        elif ch == "}":
                            yield (i, ch, True, interp_depth)
                            interp_depth -= 1
                            i += 1
                        elif ch == '"':
                            yield (i, ch, False, interp_depth)
                            i += 1
                            while i < end:
                                yield (i, text[i], False, interp_depth)
                                if text[i] == "\\":
                                    i += 1
                                    if i < end:
                                        yield (i, text[i], False, interp_depth)
                                        i += 1
                                    continue
                                if text[i] == '"':
                                    i += 1
                                    break
                                i += 1
                        elif ch == "/" and i + 1 < end and text[i + 1] == "/":
                            yield (i, ch, False, interp_depth)
                            i += 1
                            while i < end and text[i] != "\n":
                                yield (i, text[i], False, interp_depth)
                                i += 1
                        elif ch == "/" and i + 1 < end and text[i + 1] == "*":
                            yield (i, ch, False, interp_depth)
                            i += 1
                            yield (i, text[i], False, interp_depth)
                            i += 1
                            while i + 1 < end and not (text[i] == "*" and text[i + 1] == "/"):
                                yield (i, text[i], False, interp_depth)
                                i += 1
                            if i + 1 < end:
                                yield (i, text[i], False, interp_depth)
                                i += 1
                                yield (i, text[i], False, interp_depth)
                                i += 1
                        else:
                            yield (i, ch, True, interp_depth)
                            i += 1
                        continue
                    # String content (interp_depth == 0)
                    # Check for closing quote sequence
                    if ch == '"':
                        qc = 1
                        while i + qc < end and text[i + qc] == '"':
                            qc += 1
                        if qc >= q:
                            for _ in range(q):
                                yield (i, text[i], False, 0)
                                i += 1
                            break
                        for _ in range(qc):
                            yield (i, text[i], False, 0)
                            i += 1
                        continue
                    # Check for interpolation hole: dollar_count consecutive {'s
                    if ch == "{":
                        bc = 1
                        while i + bc < end and text[i + bc] == "{":
                            bc += 1
                        if bc >= dollar_count:
                            for _ in range(dollar_count):
                                yield (i, text[i], True, 1)
                                i += 1
                            interp_depth = 1
                        else:
                            for _ in range(bc):
                                yield (i, text[i], False, 0)
                                i += 1
                        continue
                    # Closing braces — literal at depth 0
                    if ch == "}":
                        bc = 1
                        while i + bc < end and text[i + bc] == "}":
                            bc += 1
                        for _ in range(bc):
                            yield (i, text[i], False, 0)
                            i += 1
                        continue
                    yield (i, ch, False, 0)
                    i += 1
                continue

        # Raw string literal: """ ... """ (non-interpolated)
        if c == '"' and nxt == '"' and i + 2 < end and text[i + 2] == '"':
            q = 3
            while i + q < end and text[i + q] == '"':
                q += 1
            for _ in range(q):
                yield (i, text[i], False, 0)
                i += 1
            close_count = 0
            while i < end:
                yield (i, text[i], False, 0)
                if text[i] == '"':
                    close_count += 1
                    if close_count >= q:
                        i += 1
                        break
                else:
                    close_count = 0
                i += 1
            continue

        # Interpolated string: $"..." or $@"..." or @$"..."
        if (
            (c == "$" and nxt == '"')
            or (c == "$" and nxt == "@" and i + 2 < end and text[i + 2] == '"')
            or (c == "@" and nxt == "$" and i + 2 < end and text[i + 2] == '"')
        ):
            is_verbatim = (nxt == "@") or (c == "@")
            prefix_len = 2 if (c == "$" and nxt == '"') else 3
            for _ in range(prefix_len):
                yield (i, text[i], False, 0)
                i += 1
            interp_depth = 0
            while i < end:
                ch = text[i]
                if interp_depth > 0:
                    # Inside interpolation hole — this is code
                    if ch == "{":
                        interp_depth += 1
                        yield (i, ch, True, interp_depth)
                        i += 1
                    elif ch == "}":
                        yield (i, ch, True, interp_depth)
                        interp_depth -= 1
                        i += 1
                    elif ch == '"':
                        # Nested string inside interpolation hole
                        yield (i, ch, False, interp_depth)
                        i += 1
                        while i < end:
                            yield (i, text[i], False, interp_depth)
                            if text[i] == "\\":
                                i += 1
                                if i < end:
                                    yield (i, text[i], False, interp_depth)
                                    i += 1
                                continue
                            if text[i] == '"':
                                i += 1
                                break
                            i += 1
                    elif ch == "/" and i + 1 < end and text[i + 1] == "/":
                        yield (i, ch, False, interp_depth)
                        i += 1
                        while i < end and text[i] != "\n":
                            yield (i, text[i], False, interp_depth)
                            i += 1
                    elif ch == "/" and i + 1 < end and text[i + 1] == "*":
                        yield (i, ch, False, interp_depth)
                        i += 1
                        yield (i, text[i], False, interp_depth)
                        i += 1
                        while i + 1 < end and not (text[i] == "*" and text[i + 1] == "/"):
                            yield (i, text[i], False, interp_depth)
                            i += 1
                        if i + 1 < end:
                            yield (i, text[i], False, interp_depth)
                            i += 1
                            yield (i, text[i], False, interp_depth)
                            i += 1
                    else:
                        yield (i, ch, True, interp_depth)
                        i += 1
                    continue
                # interp_depth == 0: inside string content
                if ch == "{":
                    if i + 1 < end and text[i + 1] == "{":
                        yield (i, ch, False, 0)
                        i += 1
                        yield (i, text[i], False, 0)
                        i += 1
                        continue
                    interp_depth = 1
                    yield (i, ch, True, interp_depth)
                    i += 1
                    continue
                if ch == "}":
                    if i + 1 < end and text[i + 1] == "}":
                        yield (i, ch, False, 0)
                        i += 1
                        yield (i, text[i], False, 0)
                        i += 1
                        continue
                    yield (i, ch, False, 0)
                    i += 1
                    continue
                if ch == '"':
                    if is_verbatim and i + 1 < end and text[i + 1] == '"':
                        yield (i, ch, False, 0)
                        i += 1
                        yield (i, text[i], False, 0)
                        i += 1
                        continue
                    yield (i, ch, False, 0)
                    i += 1
                    break
                if not is_verbatim and ch == "\\":
                    yield (i, ch, False, 0)
                    i += 1
                    if i < end:
                        yield (i, text[i], False, 0)
                        i += 1
                    continue
                yield (i, ch, False, 0)
                i += 1
            continue

        # Verbatim string: @"..."
        if c == "@" and nxt == '"':
            yield (i, c, False, 0)
            i += 1
            yield (i, text[i], False, 0)
            i += 1
            while i < end:
                yield (i, text[i], False, 0)
                if text[i] == '"':
                    if i + 1 < end and text[i + 1] == '"':
                        i += 1
                        yield (i, text[i], False, 0)
                        i += 1
                        continue
                    i += 1
                    break
                i += 1
            continue

        # Regular string: "..."
        if c == '"':
            yield (i, c, False, 0)
            i += 1
            while i < end:
                yield (i, text[i], False, 0)
                if text[i] == "\\":
                    i += 1
                    if i < end:
                        yield (i, text[i], False, 0)
                        i += 1
                    continue
                if text[i] == '"':
                    i += 1
                    break
                i += 1
            continue

        # Char literal: '...'
        if c == "'":
            yield (i, c, False, 0)
            i += 1
            while i < end:
                yield (i, text[i], False, 0)
                if text[i] == "\\":
                    i += 1
                    if i < end:
                        yield (i, text[i], False, 0)
                        i += 1
                    continue
                if text[i] == "'":
                    i += 1
                    break
                i += 1
            continue

        # Real code character
        yield (i, c, True, 0)
        i += 1


class _TextEditError(ValueError):
    def __init__(self, code: str, message: str, *, edit_index: int | None = None):
        super().__init__(message)
        self.code = code
        self.edit_index = edit_index


def _regex_replacements(
    contents: str,
    pattern: str,
    replacement: str,
    count: int | None,
    flags: int,
    *,
    mixed: bool,
    budget: bounded_regex.WorkBudget,
) -> list[tuple[int, int, str]]:
    """Select source matches and expand each payload within the request budget."""
    if count in (None, 1):
        match = (
            bounded_regex.search(pattern, contents, flags, budget=budget)
            if mixed
            else _find_best_anchor_match(pattern, contents, flags, True, budget=budget)
        )
        matches = [] if match is None else [match]
    elif 1 < count <= bounded_regex.MAX_MATCHES:
        matches = bounded_regex.find_matches(
            pattern, contents, flags, limit=count, truncate=True, budget=budget
        )[:count]
    else:
        matches = bounded_regex.find_matches(pattern, contents, flags, budget=budget)

    def expand_replacement(match: bounded_regex.regex.Match) -> str:
        budget.consume(len(replacement) + 1)
        output_length = len(replacement)
        if output_length > bounded_regex.MAX_TEXT_CHARS:
            raise ValueError("Regex replacement exceeds the output size limit")

        def expand(group: re.Match[str]) -> str:
            nonlocal output_length
            value = match.group(int(group.group(1))) or ""
            output_length += len(value) - len(group.group())
            budget.consume(len(value))
            if output_length > bounded_regex.MAX_TEXT_CHARS:
                raise ValueError("Regex replacement exceeds the output size limit")
            return value

        return re.sub(r"\$(\d+)", expand, replacement)

    replacements: list[tuple[int, int, str]] = []
    for match in matches:
        start, end = match.span()
        payload = expand_replacement(match)
        if replacements and replacements[-1][0] == start:
            # Reverse matches encounter the consuming match before the empty one.
            _, prior_end, prior_payload = replacements.pop()
            end = max(end, prior_end)
            payload = (
                payload + prior_payload
                if match.re.flags & bounded_regex.regex.REVERSE
                else prior_payload + payload
            )
        replacements.append((start, end, payload))
    # Selection and expansion follow engine order. Literal ranges use source order.
    replacements.sort(key=lambda item: item[0])
    budget.check()
    return replacements


async def _text_edit_spans(
    contents: str,
    edits: list[dict[str, Any]],
    *,
    mixed: bool = False,
    line_metadata: tuple[list[str], list[int]] | None = None,
    budget: bounded_regex.WorkBudget | None = None,
) -> list[dict[str, Any]]:
    """Build literal edits using optional metadata from the same original buffer."""
    budget = budget or bounded_regex.WorkBudget()
    budget.consume(len(contents))
    lines, offsets = (
        line_metadata if line_metadata is not None else _script_lines_and_starts(contents)
    )

    def line_col(index: int) -> tuple[int, int]:
        line = bisect_right(offsets, index) - 1
        col = index - offsets[line]
        if col > len(lines[line]):
            raise _TextEditError("invalid_range", "Text edit boundary is inside a CRLF newline")
        return line + 1, col + 1

    spans = []
    for edit_index, raw_edit in enumerate(edits):
        edit = _normalize_edit_scalars(raw_edit)
        budget.check()
        op = edit.get("op", "")
        payload = next(
            (
                edit[field]
                for field in ("text", "insert", "content", "replacement")
                if edit.get(field) is not None
            ),
            None if op in ("replace_range", "regex_replace") else "",
        )
        if payload is None:
            raise _TextEditError("missing_field", "Replacement text must be explicit")
        if op == "replace_range":
            fields = ("startLine", "startCol", "endLine", "endCol")
            if not all(field in edit for field in fields):
                raise _TextEditError(
                    "missing_field", "replace_range requires startLine/startCol/endLine/endCol"
                )
            span = {field: _edit_integer(edit[field], field) for field in fields}
            if (span["endLine"], span["endCol"]) < (span["startLine"], span["startCol"]):
                raise _TextEditError("invalid_range", "replace_range end precedes start")
        elif op in ("prepend", "append"):
            line, col = line_col(0 if op == "prepend" else len(contents))
            span = {"startLine": line, "startCol": col, "endLine": line, "endCol": col}
        elif op == "regex_replace":
            pattern = edit["pattern"]
            flags = re.MULTILINE | (re.IGNORECASE if edit.get("ignore_case") else 0)
            try:
                replacements = await _run_regex_work(
                    budget,
                    partial(
                        _regex_replacements,
                        contents,
                        pattern,
                        payload,
                        edit.get("count"),
                        flags,
                        mixed=mixed,
                        budget=budget,
                    ),
                )
            except (
                IndexError,
                ValueError,
                TypeError,
                TimeoutError,
                bounded_regex.regex.error,
            ) as exc:
                raise _TextEditError("bad_regex", f"Invalid regex pattern: {exc}") from exc
            if not replacements:
                raise _TextEditError(
                    "no_spans",
                    "regex_replace did not match the script buffer",
                    edit_index=edit_index,
                )
            for start, end, replacement in replacements:
                budget.consume(len(replacement))
                start_line, start_col = line_col(start)
                end_line, end_col = line_col(end)
                spans.append(
                    {
                        "startLine": start_line,
                        "startCol": start_col,
                        "endLine": end_line,
                        "endCol": end_col,
                        "newText": replacement,
                    }
                )
            continue
        else:
            raise _TextEditError("unsupported_op", f"Unsupported text edit op: {op}")
        budget.consume(len(payload))
        spans.append({**span, "newText": payload})
    budget.check()
    return spans


def _edit_lines(text: str) -> list[str]:
    """Split like edit coordinates: only CR, LF and CRLF end a line."""
    return re.findall(r"[^\r\n]*(?:\r\n|\r|\n)|[^\r\n]+$", text)


def _preview_text_spans(
    contents: str,
    spans: list[dict[str, Any]],
    line_metadata: tuple[list[str], list[int]] | None = None,
) -> str:
    """Replay atomic codepoint spans without rewriting any requested payload."""
    lines, offsets = (
        line_metadata if line_metadata is not None else _script_lines_and_starts(contents)
    )

    def index(line: int, col: int) -> int:
        if line < 1 or line > len(lines) or col < 1 or col > len(lines[line - 1]) + 1:
            raise ValueError("replace_range out of bounds")
        return offsets[line - 1] + col - 1

    replacements = []
    for request_index, span in enumerate(spans):
        start = index(span["startLine"], span["startCol"])
        end = index(span["endLine"], span["endCol"])
        if end < start:
            raise ValueError("replace_range end precedes start")
        replacements.append((start, end, span["newText"], request_index))
    # Mirror Unity: at one position, the replacement applies first and inserts
    # follow in reverse request order, so the result reads in request order.
    ordered = sorted(
        replacements, key=lambda item: (item[0], item[1] > item[0], item[3]), reverse=True
    )
    for previous, current in zip(ordered, ordered[1:]):
        if current[1] > previous[0]:
            raise ValueError("Text edit spans overlap")
    pieces = []
    cursor = 0
    for start, end, payload, _ in reversed(ordered):
        pieces.extend((contents[cursor:start], payload))
        cursor = end
    pieces.append(contents[cursor:])
    return "".join(pieces)


def _find_best_anchor_match(
    pattern: str,
    text: str,
    flags: int,
    prefer_last: bool = True,
    *,
    budget: bounded_regex.WorkBudget | None = None,
):
    """
    Find the best anchor match using improved heuristics.

    For patterns like \\s*}\\s*$ that are meant to find class-ending braces,
    this function uses heuristics to choose the most semantically appropriate match:

    1. If prefer_last=True, prefer the last match (common for class-end insertions)
    2. Use indentation levels to distinguish class vs method braces
    3. Consider context to avoid matches inside strings/comments

    Args:
        pattern: Regex pattern to search for
        text: Text to search in
        flags: Regex flags
        prefer_last: If True, prefer the last match over the first

    Returns:
        Match object of the best match, or None if no match found
    """

    # Find all matches
    budget = budget or bounded_regex.WorkBudget()
    matches = bounded_regex.find_matches(pattern, text, flags, budget=budget)
    if not matches:
        return None

    # If only one match, return it
    if len(matches) == 1:
        return matches[0]

    # Restrict depth scoring to explicit line-end brace anchors. Quantifiers,
    # Unicode properties and comments can also contain a '}'.
    is_closing_brace_pattern = re.fullmatch(
        r"\^?(?:\\[snt][+*?]?|[ \t]|\[\^\}\]\*)*(?:\\?\}|\[\}\])(?:\\s[+*?]?|[ \t]|\[\^\\n\]\*)*(?:\$|(?<=\\s\*))",
        pattern,
    )

    if is_closing_brace_pattern and prefer_last:
        # Use heuristics to find the best closing brace match
        return _find_best_closing_brace_match(matches, text, budget=budget)

    # Default behavior: use last match if prefer_last, otherwise first match
    return matches[-1] if prefer_last else matches[0]


def _brace_depth_at_positions(
    text: str, positions: set[int], budget: bounded_regex.WorkBudget | None = None
) -> dict[int, int]:
    """Compute the brace depth just before each requested position.

    For every ``}`` in real code at a position in *positions*, stores the
    depth **before** that ``}`` is applied (i.e. the depth it decrements from).

    Returns a dict mapping position -> depth-before.
    """
    depths: dict[int, int] = {}
    budget = budget or bounded_regex.WorkBudget()
    budget.consume(len(text))
    depth = 0
    for pos, c, is_code, _ in _iter_csharp_tokens(text):
        if pos % 1024 == 0:
            budget.check()
        if not is_code:
            continue
        if c == "{":
            depth += 1
        elif c == "}":
            if pos in positions:
                depths[pos] = depth
            depth = max(0, depth - 1)
    budget.check()
    return depths


def _find_best_closing_brace_match(
    matches, text: str, *, budget: bounded_regex.WorkBudget | None = None
):
    """
    Find the best closing brace match using brace-depth analysis.

    Scans the text once to compute the actual brace nesting depth at each
    candidate ``}`` position (skipping strings/comments).  Prefers the
    shallowest (outermost) brace — typically the class-closing brace.
    Among equal-depth candidates, prefers the last one (closest to EOF).

    Args:
        matches: List of regex match objects
        text: The full text being searched

    Returns:
        The best match object
    """
    if not matches:
        return None

    budget = budget or bounded_regex.WorkBudget()
    # Find the position of the '}' character within each match, filtering out
    # braces inside strings/comments
    brace_positions: dict[int, object] = {}  # brace_pos → match
    for m in matches:
        budget.consume(m.end() - m.start() + 1)
        offset = text.find("}", m.start(), m.end())
        if offset >= 0:
            brace_positions[offset] = m

    if not brace_positions:
        # A quantifier such as {2} need not match a literal brace.
        return matches[-1]

    # This one lexer pass both filters non-code candidates and records depth.
    depths = _brace_depth_at_positions(text, set(brace_positions), budget)

    # Score: prefer shallowest depth (outermost brace), then latest position
    best_match = None
    best_key = (float("inf"), -1)  # (depth, -position) — lower is better
    for pos, m in brace_positions.items():
        budget.consume(1)
        if pos not in depths:
            continue
        d = depths[pos]
        key = (d, -pos)  # lower depth wins, then later position wins
        if key < best_key:
            best_key = key
            best_match = m

    budget.check()
    return best_match


def _normalize_script_locator(name: str, path: str) -> tuple[str, str]:
    """Best-effort normalization of script "name" and "path".

    Accepts any of:
    - name = "SmartReach", path = "Assets/Scripts/Interaction"
    - name = "SmartReach.cs", path = "Assets/Scripts/Interaction"
    - name = "Assets/Scripts/Interaction/SmartReach.cs", path = ""
    - path = "Assets/Scripts/Interaction/SmartReach.cs" (name empty)
    - name or path using mcpforunity://path-v2/..., mcpforunity://path/... or file://...
    - directories ending in .cs, including the same basename as their child

    Returns (name_without_extension, directory_for_editor_containment).
    """
    n = (name or "").replace("\\", "/")
    p = (path or "").replace("\\", "/")
    if "/" in n:
        return _split_uri(n, mutation=True)
    if not n and p.lower().endswith(".cs"):
        return _split_uri(p, mutation=True)
    directory = p or "Assets"
    parsed_name, parsed_directory = _split_uri(
        directory + ("" if directory.endswith("/") else "/") + n, mutation=True
    )
    if (
        not p.endswith("/")
        and parsed_directory.endswith("/")
        and legacy_script_filename(parsed_directory.rstrip("/").rpartition("/")[2], parsed_name)
    ):
        return parsed_name, parsed_directory.rstrip("/")
    return parsed_name, parsed_directory


def _with_norm(
    resp: dict[str, Any] | Any, edits: list[dict[str, Any]], routing: str | None = None
) -> dict[str, Any] | Any:
    if not isinstance(resp, dict):
        return resp
    data = resp.setdefault("data", {})
    if not isinstance(data, dict):
        # Native errors may carry scalar details; preserve their original envelope.
        return resp
    data.setdefault("normalizedEdits", edits)
    if routing:
        data["routing"] = routing
    return resp


_DIFF_CHARS = 512 * 1024
_DIFF_OMITTED = "... (diff omitted: comparison budget) ..."


def _preview_diff(original: str, candidate: str) -> tuple[str, bool]:
    import difflib
    from itertools import islice

    if original == candidate:
        return "", False
    # Limit matching work before constructing line arrays, independently of output size.
    if (
        len(original) + len(candidate) > _DIFF_CHARS
        or sum(t.count("\n") + t.count("\r") for t in (original, candidate)) > 8192
    ):
        return _DIFF_OMITTED, True
    before, after = _edit_lines(original), _edit_lines(candidate)
    if len(before) * len(after) > 1_000_000:
        return _DIFF_OMITTED, True
    diff = list(
        islice(difflib.unified_diff(before, after, fromfile="before", tofile="after", n=3), 2001)
    )
    truncated = len(diff) > 2000
    return "".join(diff[:2000]) + ("... (diff truncated) ..." if truncated else ""), truncated


async def _prepared_handoff(
    response: Any,
    unity_instance: str | None,
    expected_path: str | tuple[str, ...],
    *,
    ordered: bool = False,
    final: bool = True,
    include_diff: bool = True,
) -> dict[str, Any]:
    """Verify a complete Unity snapshot; local native eligibility remains unproven."""
    if isinstance(response, dict) and not response.get("success"):
        return response
    try:
        data = dict(response["data"])
        if (
            data.get("preview") is not True
            or data.get("complete") is not True
            or data.get("truncated") is not False
            or data.get("editsApplied") != 0
            or data.get("scheduledRefresh") is not False
        ):
            raise ValueError("Response is not a complete read-only preparation")
        original, candidate = data["original_contents"], data["new_contents"]
        if not isinstance(original, str) or not isinstance(candidate, str):
            raise ValueError("Complete original and proposed contents are required")
        if "\x00" in original or "\x00" in candidate:
            raise ValueError("Script preparation must contain NUL-free text")
        if candidate.startswith("\ufeff") and not (ordered and data.get("bom") is True):
            return _err(
                "ambiguous_script_signature", "A leading U+FEFF would disappear on readback."
            )
        original_bytes = original.encode("utf-8")
        original_sha = hashlib.sha256(original_bytes).hexdigest()
        candidate_bytes = candidate.encode("utf-8")
        candidate_sha = hashlib.sha256(candidate_bytes).hexdigest()
        if len(original_bytes) + len(candidate_bytes) > 8 * 1024 * 1024:
            raise ValueError(
                "Complete original/candidate exceeds the 8 MiB preparation payload limit"
            )
        if (
            data.get("original_sha256") != original_sha
            or data.get("sha256") != original_sha
            or data.get("candidate_sha256") != candidate_sha
            or data.get("encoding") != "utf-8"
        ):
            raise ValueError("Candidate contents, hashes or encoding are inconsistent")
        if ordered:
            bom = data.get("original_bom")
            if type(bom) is not bool or data.get("bom") is not bom:
                raise ValueError("Original and candidate BOM proof must agree")
            preamble = b"\xef\xbb\xbf" if bom else b""
            if (
                data.get("original_bytes_sha256")
                != hashlib.sha256(preamble + original_bytes).hexdigest()
                or data.get("candidate_bytes_sha256")
                != hashlib.sha256(preamble + candidate_bytes).hexdigest()
                or data.get("validation_status") != ("passed" if final else "pending")
            ):
                raise ValueError("Raw-byte digests or final validation proof are inconsistent")
        elif data.get("candidate_bytes_sha256") != candidate_sha or data.get("bom") is not False:
            raise ValueError("Legacy preparation requires UTF-8 without a candidate BOM")
        path_type = (
            PureWindowsPath if PureWindowsPath(data["absolute_path"]).drive else PurePosixPath
        )
        absolute = path_type(data["absolute_path"])
        root = path_type(data["project_root"])
        relative = path_type(data["path"])
        if (
            not absolute.is_absolute()
            or not root.is_absolute()
            or relative.is_absolute()
            or ".." in relative.parts
            or ".." in root.parts
            or ".." in absolute.parts
            or not relative.parts
            or path_type(relative.parts[0]) != path_type("Assets")
            or absolute != root / relative
            or not any(
                path_type(candidate) in (relative, absolute)
                for candidate in (
                    (expected_path,) if isinstance(expected_path, str) else expected_path
                )
            )
        ):
            raise ValueError("Unity target identity does not match the requested Assets path")
        no_op = original == candidate
        if data.get("no_op") is not no_op:
            raise ValueError("No-op flag does not match the complete candidate")
        prepared_count = data.get("editsPrepared")
        if (
            type(prepared_count) is not int
            or prepared_count < 0
            or (prepared_count == 0) is not no_op
        ):
            raise ValueError("Prepared edit count does not match the no-op status")
        if include_diff and final:
            if no_op:
                diff = ("", False)
            elif len(original) + len(candidate) > _DIFF_CHARS:
                diff = (_DIFF_OMITTED, True)
            else:
                from services.tools.response_work import response_work

                diff = await response_work(lambda: _preview_diff(original, candidate), large=True)
            data["diff"], data["diff_truncated"] = diff
        else:
            data.pop("diff", None)
            data.pop("diff_truncated", None)
        data["unity_instance"] = unity_instance
        status = (
            "not_needed"
            if no_op
            else "unavailable_remote"
            if config.http_remote_hosted
            else "verification_required"
        )
        data["native_apply"] = {
            "status": status,
            "requirements": [
                "same local Unity host and permitted workspace",
                "original logical SHA matches immediately before writing",
                "native tool preserves exact candidate bytes",
                "candidate raw byte SHA matches before Unity validation/refresh",
            ],
            "fallback": "Use the original edit request without options.preview for a direct Unity edit when native application cannot preserve exact bytes or local provenance is unproven.",
        }
        if ordered:
            data["native_apply"]["requirements"][1] = (
                "original raw-byte SHA and BOM match immediately before writing"
            )
            data["native_apply"]["fallback"] = (
                "For direct ordered apply, retain mixed_order='request' and supply precondition_bytes_sha256 and candidate_bytes_sha256 from this complete preparation."
            )
        return {
            **response,
            "message": "Prepared only; no changes applied or refresh scheduled.",
            "data": data,
        }
    except (KeyError, TypeError, ValueError, UnicodeError) as exc:
        return _err(
            "invalid_preview", f"No usable native proposal: {exc}; no changes were applied."
        )


@dataclass(frozen=True, slots=True)
class _OrderedScriptRequest:
    """One normalized request shares a fixed lifetime across preparation and commit."""

    name: str
    path: str
    edits: list[dict[str, Any]]
    options: dict[str, Any]
    expires_at: float


async def _ordered_script_edits(
    ctx: Context, request: _OrderedScriptRequest, selected_targets=None
) -> dict[str, Any]:
    """Prepare one current buffer at a time, then dispatch at most one final commit."""
    loop = asyncio.get_running_loop()
    instance = None
    dispatched = False
    definitive_response: dict[str, Any] | None = None
    expected_sha = request.options.get("candidate_bytes_sha256")
    candidates = script_source_candidates(request.name, request.path)
    target = candidates[0]
    cancelled = Event()
    active_remaining = bounded_regex.TOTAL_TIMEOUT_SECONDS
    characters_remaining = bounded_regex.MAX_WORK_CHARS
    text_ops = {"prepend", "append", "replace_range", "regex_replace"}
    unmatched_edits: list[int] = []

    def unknown(message: str) -> dict[str, Any]:
        return _err(
            "outcome_unknown",
            message,
            extra={
                "outcome": "unknown",
                "reason": "outcome_unknown",
                "confirmation": "pending_verification",
                "expected_bytes_sha256": expected_sha,
                "path": target,
                "unity_instance": instance,
            },
        )

    async def send(params: dict[str, Any], *, commit: bool = False):
        nonlocal dispatched
        if loop.time() >= request.expires_at:
            raise TimeoutError("Ordered deadline expired before native dispatch")
        if commit:
            dispatched = True
        return await send_with_unity_instance(
            async_send_command_with_retry,
            instance,
            "manage_script",
            params,
            **({"retry_on_reload": False} if commit else {}),
        )

    try:
        async with asyncio.timeout_at(request.expires_at):
            if loop.time() >= request.expires_at:
                raise TimeoutError("Ordered deadline expired before instance selection")
            instance = await get_unity_instance_from_context(ctx)
            response = await send(
                {
                    "action": "preview_script_buffer",
                    "name": request.name,
                    "path": request.path,
                    "options": request.options,
                }
            )
            prepared = await _prepared_handoff(
                response, instance, candidates, ordered=True, final=False
            )
            if not prepared.get("success"):
                return prepared
            original = prepared["data"]
            target = original["path"]
            bound_name, bound_directory = split_script_path(target)
            if selected_targets is not None:
                selected_targets.append((instance, bound_name, bound_directory))
            if original["new_contents"] != original["original_contents"]:
                return _err("invalid_preview", "The original buffer snapshot was not unchanged")
            if (
                not request.options.get("preview")
                and request.options["precondition_bytes_sha256"]
                != original["original_bytes_sha256"]
            ):
                return _err("stale_file", "Original raw bytes do not match the caller precondition")
            current = original["original_contents"]
            identity_fields = (
                "path",
                "absolute_path",
                "project_root",
                "original_contents",
                "original_sha256",
                "original_bytes_sha256",
                "original_bom",
                "bom",
            )
            for index, raw_edit in enumerate(request.edits):
                final = index == len(request.edits) - 1
                edit = dict(raw_edit)
                literal_candidate = None
                if edit["op"] in text_ops:
                    phase_started = loop.time()
                    budget = bounded_regex.WorkBudget()
                    budget.cancelled = cancelled
                    budget.remaining = characters_remaining
                    budget.deadline = bounded_regex.monotonic() + max(
                        0.0,
                        min(
                            active_remaining,
                            request.expires_at - phase_started,
                        ),
                    )
                    try:
                        metadata = _script_lines_and_starts(current)
                        if isinstance(edit.get("range"), dict):
                            rng = edit.pop("range")
                            surrogates = {}
                            edit["startLine"], edit["startCol"] = _lsp_position_to_line_col(
                                metadata[0], rng["start"], surrogates
                            )
                            edit["endLine"], edit["endCol"] = _lsp_position_to_line_col(
                                metadata[0], rng["end"], surrogates
                            )
                        try:
                            spans = await _text_edit_spans(
                                current, [edit], mixed=True, line_metadata=metadata, budget=budget
                            )
                        except _TextEditError as exc:
                            if exc.code != "no_spans":
                                raise
                            if not edit.get("allow_noop", True):
                                return _err(exc.code, str(exc), extra={"edit_index": index})
                            unmatched_edits.append(index)
                            spans = []
                        literal_candidate = _preview_text_spans(current, spans, metadata)
                        edit = spans[0] if spans else None
                        if len(spans) > 1:
                            # The native ordered stage accepts one literal range. Retain all
                            # bytes between the first and last regex match in that range.
                            first, last = spans[0], spans[-1]
                            offsets = metadata[1]
                            start = offsets[first["startLine"] - 1] + first["startCol"] - 1
                            end = offsets[last["endLine"] - 1] + last["endCol"] - 1
                            candidate_end = len(literal_candidate) - (len(current) - end)
                            edit = {
                                **first,
                                "endLine": last["endLine"],
                                "endCol": last["endCol"],
                                "newText": literal_candidate[start:candidate_end],
                            }
                        budget.check()
                    finally:
                        active_remaining -= loop.time() - phase_started
                        characters_remaining = budget.remaining
                    if active_remaining <= 0:
                        return _err(
                            "processing_budget_exceeded",
                            "Cumulative text processing allowance expired",
                        )
                if edit is None and not final:
                    continue
                current_bytes = current.encode("utf-8")
                preamble = b"\xef\xbb\xbf" if original["bom"] else b""
                params = {
                    "action": "preview_script_buffer",
                    "name": bound_name,
                    "path": bound_directory,
                    "source_contents": current,
                    "source_sha256": hashlib.sha256(current_bytes).hexdigest(),
                    "source_bytes_sha256": hashlib.sha256(preamble + current_bytes).hexdigest(),
                    "original_sha256": original["original_sha256"],
                    "original_bytes_sha256": original["original_bytes_sha256"],
                    "original_bom": original["original_bom"],
                    "bom": original["bom"],
                    "validate_final": final,
                    "options": request.options,
                }
                if edit is not None:
                    params["edit"] = edit
                response = await send(params)
                prepared = await _prepared_handoff(
                    response, instance, target, ordered=True, final=final
                )
                if not prepared.get("success"):
                    return prepared
                data = prepared["data"]
                if any(data[field] != original[field] for field in identity_fields):
                    return _err(
                        "invalid_preview", "Original target identity changed during preparation"
                    )
                candidate = data["new_contents"]
                if literal_candidate is not None and candidate != literal_candidate:
                    return _err(
                        "invalid_preview", "Native literal result differs from the requested spans"
                    )
                if (
                    sum(
                        len(value.encode("utf-8"))
                        for value in (original["original_contents"], current, candidate)
                    )
                    > 8 * 1024 * 1024
                ):
                    return _err(
                        "payload_too_large", "Original/current/next exceeds the 8 MiB stage limit"
                    )
                current = candidate
            data = prepared["data"]
            data.update(
                ordering="request", coordinate_space="current", steps_processed=len(request.edits)
            )
            if unmatched_edits:
                data["unmatched_edits"] = unmatched_edits
            if loop.time() >= request.expires_at:
                raise TimeoutError("Ordered deadline expired before preparation completed")
            if request.options.get("preview"):
                return _with_norm(prepared, request.edits, routing="mixed/request/preview")
            if data["candidate_bytes_sha256"] != expected_sha:
                return _err(
                    "candidate_mismatch",
                    "Prepared raw bytes differ from the caller candidate digest",
                )
            if data["no_op"]:
                data.update(
                    applied=False,
                    bytes_sha256=data["candidate_bytes_sha256"],
                    refresh_status="not_needed",
                )
                prepared["message"] = "Ordered no-op; no file replacement or refresh was requested."
                return _with_norm(prepared, request.edits, routing="mixed/request/noop")
            commit_params = {
                "action": "apply_prepared_script",
                "name": bound_name,
                "path": bound_directory,
                "original_bytes_sha256": original["original_bytes_sha256"],
                "candidate_contents": current,
                "candidate_bytes_sha256": expected_sha,
                "bom": original["bom"],
                "options": request.options,
            }

            async def commit() -> dict[str, Any]:
                nonlocal definitive_response
                try:
                    response = await send(commit_params, commit=True)
                except TimeoutError:
                    raise
                except (ConnectionError, OSError) as exc:
                    return unknown(str(exc))
                # Record known commits before another await, including a failed refresh.
                result_data = response.get("data") if isinstance(response, dict) else None
                if isinstance(result_data, dict) and unmatched_edits:
                    result_data["unmatched_edits"] = unmatched_edits
                if isinstance(result_data, dict) and result_data.get("applied") is True:
                    observed_path = result_data.setdefault("path", target)
                    result_data.update(unity_instance=instance, ordering="request")
                    if (
                        observed_path != target
                        or result_data.get("bytes_sha256") != expected_sha
                        or result_data.get("sha256") != data["candidate_sha256"]
                        or result_data.get("bom") is not original["bom"]
                    ):
                        result_data.update(
                            outcome="conflict", confirmation="committed_result_mismatch"
                        )
                    definitive_response = response
                    return response
                if isinstance(result_data, dict) and result_data.get("applied") is False:
                    definitive_response = response
                    return response
                return unknown(
                    "No definitive native commit result was received; do not replay this request"
                )

            return await tracked_mutation(
                ctx, instance, "manage_script", commit_params, commit, paths=[target]
            )
    except TimeoutError:
        if definitive_response is not None:
            return definitive_response
        if dispatched:
            return unknown("The ordered deadline expired after commit dispatch; do not replay")
        return _err(
            "deadline_exceeded", "The fixed ordered deadline expired before commit dispatch"
        )
    except _TextEditError as exc:
        return _err(exc.code, str(exc))
    except (ValueError, TypeError, KeyError, OverflowError, UnicodeError) as exc:
        return unknown(str(exc)) if dispatched else _err("invalid_range", str(exc))
    except (ConnectionError, OSError) as exc:
        return unknown(str(exc)) if dispatched else _err("preparation_failed", str(exc))


@mcp_for_unity_tool(
    name="script_apply_edits",
    unity_target="manage_script",
    description=(
        "Edit C# source using operations scoped to the intended members or text.\n    Choose "
        "operations from the inspected source:\n    - Method/class edits adapt to local indentation "
        "and line endings without changing string values.\n    - Range, anchor, regex, prepend and "
        "append payloads are literal; whitespace outside the edited span is retained. Supply only "
        "the whitespace/newlines needed at its boundaries.\n    - "
        "options.preview=true prepares complete proposed contents, target paths and hashes without "
        "applying changes.\n    - options.mixed_order='request' prepares mixed edits in request "
        "order against the current buffer.\n    - Ordered apply requires precondition_bytes_sha256 "
        "and candidate_bytes_sha256 from its preview; it commits once.\n    - Omitted or text_first "
        "mixed_order preserves text-first execution and unsupported mixed preview.\n    - "
        "regex_replace selects one match by default (best/last for text-only, first for mixed). "
        "Use count > 1 for the first N matches or count=0 for all. A miss aborts text-first "
        "execution. Ordered results list skipped misses by zero-based index in unmatched_edits; "
        "set allow_noop=false on an ordered regex edit to refuse a miss.\n    - For "
        "Codex-native file visibility, verify local target/workspace and original SHA, use an "
        "exposed native file tool only if it preserves exact candidate bytes, then verify "
        "candidate_bytes_sha256 before Unity validate/refresh.\n    - Native patch capabilities "
        "vary: CRLF, BOM and missing final newline may require a byte-preserving tool or direct "
        "Unity edit fallback. Never normalize string bytes or fabricate file events.\n    - Use "
        "member operations for whole-method changes; use text/anchor operations for precise literal"
        " edits.\n    - Verify anchor uniqueness and enclosing scope. Do not assume a file's final "
        "brace belongs to the intended class.\n    - Validate structural changes; syntax checks do "
        "not establish runtime behavior.\n    - Pass options.validate='standard' for structural "
        "checks; 'basic' for interior-only edits\n    Canonical fields (use these exact keys):\n    -"
        " op: replace_method | insert_method | delete_method | anchor_insert | anchor_delete | "
        "anchor_replace\n    - className: string (defaults to 'name' if omitted on method/class ops)"
        "\n    - methodName: string (required for replace_method, delete_method)\n    - replacement: "
        "string (required for replace_method, insert_method)\n    - position: start | end | after | "
        "before (insert_method only)\n    - afterMethodName / beforeMethodName: string (required "
        "when position='after'/'before')\n    - anchor: regex string (for anchor_* ops)\n    - text: "
        "string (for anchor_insert/anchor_replace); anchor_insert requires a non-empty payload "
        "and accepts replacementBase64. Use anchor_delete to delete the matched text."
    ),
    annotations=ToolAnnotations(
        title="Script Apply Edits",
        destructiveHint=True,
    ),
)
async def script_apply_edits(
    ctx: Context,
    name: Annotated[str, "Name of the script to edit"],
    path: Annotated[str, "Path to the script to edit under Assets/ directory"],
    edits: Annotated[
        Union[list[dict[str, Any]], str],
        "List of edits to apply to the script (JSON list or stringified JSON)",
    ],
    options: Annotated[
        dict[str, Any],
        "Editor options. verification='auto' (default) adds bounded post-save checks; 'off' defers them.",
    ]
    | None = None,
    script_type: Annotated[str, "Type of the script to edit"] = "MonoBehaviour",
    namespace: Annotated[str, "Namespace of the script to edit"] | None = None,
) -> dict[str, Any]:
    selected_targets = []
    response = await _apply_script_edits(
        ctx, name, path, edits, options, script_type, namespace, selected_targets
    )
    if not selected_targets:
        return response
    parsed = _normalize_script_options(options)
    if parsed.get("preview"):
        return response
    instance, target_name, target_path = selected_targets[0]
    return await complete_edit(
        ctx,
        instance,
        response,
        [confirmed_script_path(target_name, target_path, response)],
        mode=parsed.get("verification", "auto"),
    )


async def _apply_script_edits(
    ctx, name, path, edits, options, script_type, namespace, selected_targets
):
    try:
        options = _normalize_script_options(options)
    except ValueError as exc:
        return _err("invalid_options", str(exc))
    ordered = False
    expires_at = None
    if "mixed_order" in options:
        value = options["mixed_order"]
        if not isinstance(value, str) or value not in ("text_first", "request"):
            return _err("invalid_options", "mixed_order must be 'text_first' or 'request'")
        ordered = value == "request"
    if ordered:
        loop = asyncio.get_running_loop()
        ceiling = float(config.command_total_timeout)
        if not math.isfinite(ceiling) or ceiling <= 0:
            return _err("invalid_options", "The command timeout must be positive and finite")
        expires_at = loop.time() + ceiling
        http_budget = capture_http_request_budget()
        if http_budget is not None:
            expires_at = min(expires_at, http_budget.expires_at)
        for alias in ("applyMode", "apply_mode"):
            if alias in options and options[alias] != "sequential":
                return _err(
                    "invalid_options",
                    "Ordered interpretation requires applyMode='sequential' when supplied",
                )
        if not options.get("preview"):
            for field in ("precondition_bytes_sha256", "candidate_bytes_sha256"):
                value = options.get(field)
                if not isinstance(value, str) or re.fullmatch(r"[0-9a-fA-F]{64}", value) is None:
                    return _err("invalid_options", f"Ordered apply requires strict {field}")
                options[field] = value.lower()
    logger.info("Processing script_apply_edits")

    # Parse edits if they came as a stringified JSON
    if isinstance(edits, str):
        try:
            edits = json.loads(edits, object_pairs_hook=unique_input_fields)
        except (ValueError, RecursionError):
            return _err("invalid_edit", "Edits require valid JSON with unique fields.")
    if not isinstance(edits, list):
        return {
            "success": False,
            "message": f"Edits must be a list or JSON string of a list, got {type(edits)}",
        }
    if not edits:
        return _err("missing_field", "At least one edit is required")
    if not all(isinstance(edit, dict) for edit in edits):
        return _err("missing_field", "Each edit must be an object")
    if len(edits) > 256:
        return {"success": False, "message": "At most 256 edits are permitted per request"}
    if ordered and any(
        isinstance(edit.get("replacement"), str) and len(edit["replacement"]) > 2048 * 1024
        for edit in edits
    ):
        return _err("payload_too_large", "Ordered replacement exceeds 2 MiB")

    # Normalize locator first so downstream calls target the correct script file.
    try:
        name, path = _normalize_script_locator(name, path)
    except ValueError as exc:
        return _err("invalid_uri", str(exc))
    name_error = _validate_script_name(name)
    if name_error:
        return _err("bad_name", name_error)
    edits = normalize_script_edits(edits, name, namespace)
    if isinstance(edits, dict):
        return edits
    normalized_for_echo = edits
    preflight_error = validate_script_edits(edits, name, ordered)
    if preflight_error is not None:
        return preflight_error

    # Decide routing: structured vs text vs mixed
    STRUCT = {
        "replace_class",
        "delete_class",
        "replace_method",
        "delete_method",
        "insert_method",
        "anchor_delete",
        "anchor_replace",
        "anchor_insert",
    }
    TEXT = {"prepend", "append", "replace_range", "regex_replace"}
    ops_set = {(e.get("op") or "").lower() for e in edits or []}
    unsupported = ops_set - STRUCT - TEXT
    if unsupported:
        return _err(
            "unsupported_op",
            f"Unsupported edit op: {', '.join(sorted(unsupported))}",
            normalized=normalized_for_echo,
        )
    all_struct = ops_set.issubset(STRUCT)
    all_text = ops_set.issubset(TEXT)
    mixed = not (all_struct or all_text)
    preview = options.get("preview", False)
    if ordered:
        if not mixed:
            return _err(
                "invalid_options", "mixed_order='request' requires a mixed text/structured list"
            )
        try:
            payload_bytes = 0
            for edit in edits:
                op = edit["op"]
                if op in ("anchor_insert", "anchor_replace"):
                    # Match the native null/empty distinction exactly. insert/content
                    # are not native anchor payload selectors and cannot mask replacement.
                    value = edit.get("text")
                    if value is None:
                        value = edit.get("replacement")
                    if op == "anchor_insert":
                        value = value or ""
                elif op in STRUCT:
                    value = (
                        ""
                        if op in ("delete_class", "delete_method", "anchor_delete")
                        else edit.get("replacement") or ""
                    )
                else:
                    value = next(
                        (
                            edit[field]
                            for field in ("text", "insert", "content", "replacement")
                            if edit.get(field) is not None
                        ),
                        None if op in ("replace_range", "regex_replace") else "",
                    )
                if not isinstance(value, str):
                    raise TypeError("Replacement payload must be a string")
                if len(value) > 2048 * 1024:
                    return _err("payload_too_large", "Ordered replacement exceeds 2 MiB")
                payload_bytes += len(value.encode("utf-8", errors="strict"))
            if payload_bytes > 2048 * 1024:
                return _err(
                    "payload_too_large", "Ordered aggregate replacement payload exceeds 2 MiB"
                )
        except (ValueError, TypeError, UnicodeError) as exc:
            return _err("invalid_edit", str(exc))
        return await _ordered_script_edits(
            ctx, _OrderedScriptRequest(name, path, edits, options, expires_at), selected_targets
        )
    if preview and mixed:
        return _err(
            "unsupported_preview",
            "Mixed text/structured preview is unsupported; no changes were made.",
        )

    unity_instance = await get_unity_instance_from_context(ctx)

    async def _preview_for_recovery(preview_params):
        return await send_with_unity_instance(
            async_send_command_with_retry, unity_instance, "manage_script", preview_params
        )

    if mixed:
        # Validate shape and .NET regex syntax before the text phase writes.
        # Matching must wait until that phase has created any dependent anchors.
        preflight = await send_with_unity_instance(
            async_send_command_with_retry,
            unity_instance,
            "manage_script",
            {
                "action": "validate_edit",
                "name": name,
                "path": path,
                "edits": [edit for edit in edits if edit.get("op") in STRUCT],
            },
        )
        if not isinstance(preflight, dict) or not preflight.get("success"):
            return _with_norm(
                preflight
                if isinstance(preflight, dict)
                else _err("invalid_edit", "Structured edit preflight did not succeed."),
                normalized_for_echo,
                routing="mixed/text-first",
            )

    # If everything is structured (method/class/anchor ops), forward directly to Unity's structured editor.
    if all_struct:
        if preview:
            response = await send_with_unity_instance(
                async_send_command_with_retry,
                unity_instance,
                "manage_script",
                {
                    "action": "preview_edit",
                    "name": name,
                    "path": path,
                    "namespace": namespace,
                    "scriptType": script_type,
                    "edits": edits,
                    "options": dict(options or {}),
                },
            )
            prepared = await _prepared_handoff(
                response, unity_instance, script_source_candidates(name, path)
            )
            return (
                _with_norm(prepared, normalized_for_echo, routing="structured/preview")
                if prepared.get("success")
                else prepared
            )
        opts2 = dict(options or {})
        # For structured edits, prefer immediate refresh to avoid missed reloads when Editor is unfocused
        opts2.setdefault("refresh", "immediate")
        params_struct: dict[str, Any] = {
            "action": "edit",
            "name": name,
            "path": path,
            "namespace": namespace,
            "scriptType": script_type,
            "edits": edits,
            "options": opts2,
        }
        recovery = await prepare_edit_recovery(unity_instance, params_struct, _preview_for_recovery)
        if isinstance(recovery, dict):
            return recovery
        pre_sha, expected_sha = recovery
        if len(script_source_candidates(params_struct["name"], params_struct["path"])) > 1:
            return _err(
                "unconfirmed_script_path",
                "The Editor did not identify a single script for this edit.",
            )
        if pre_sha is not None:
            params_struct["precondition_sha256"] = pre_sha
        selected_targets.append((unity_instance, params_struct["name"], params_struct["path"]))

        async def _verify():
            if await verify_edit_by_sha(
                unity_instance,
                params_struct["name"],
                params_struct["path"],
                pre_sha,
                expected_sha=expected_sha,
            ):
                return {
                    "success": True,
                    "message": "Edit applied (verified after domain reload).",
                    "data": {
                        "sha256": expected_sha,
                        "path": script_source_candidates(
                            params_struct["name"], params_struct["path"]
                        )[0],
                    },
                }
            return {
                "success": False,
                "code": "edit_unconfirmed",
                "message": "The edit response was lost; inspect the script before retrying.",
                "data": {"execution_status": "unknown", "retry_safe": False},
            }

        resp_struct = await send_mutation(
            ctx, unity_instance, "manage_script", params_struct, verify_after_disconnect=_verify
        )
        return _with_norm(
            resp_struct
            if isinstance(resp_struct, dict)
            else {"success": False, "message": str(resp_struct)},
            normalized_for_echo,
            routing="structured",
        )

    # 1) read from Unity
    read_resp = await send_with_unity_instance(
        async_send_command_with_retry,
        unity_instance,
        "manage_script",
        {
            "action": "read",
            "name": name,
            "path": path,
            "namespace": namespace,
            "scriptType": script_type,
        },
    )
    if not isinstance(read_resp, dict) or not read_resp.get("success"):
        return (
            read_resp
            if isinstance(read_resp, dict)
            else {"success": False, "message": str(read_resp)}
        )

    data = read_resp.get("data") or read_resp.get("result", {}).get("data") or {}
    observed = observed_script_path(name, path, {"data": data})
    if observed:
        name, path = split_script_path(observed)
    elif data.get("path") is not None or len(script_source_candidates(name, path)) > 1:
        return _err(
            "invalid_script_target", "The source read did not identify the requested script."
        )
    selected_targets.append((unity_instance, name, path))
    contents = data.get("contents")
    if contents is None and data.get("contentsEncoded") and data.get("encodedContents"):
        contents = base64.b64decode(data["encodedContents"]).decode("utf-8")
    if contents is None:
        return {"success": False, "message": "No contents returned from Unity read."}

    lsp_edits = [e for e in edits if isinstance(e.get("range"), dict)]
    line_metadata = None
    if lsp_edits:
        line_metadata = _script_lines_and_starts(contents)
        source_lines, _ = line_metadata
        surrogates = {}
        try:
            for edit in lsp_edits:
                rng = edit.pop("range")
                edit["startLine"], edit["startCol"] = _lsp_position_to_line_col(
                    source_lines, rng.get("start"), surrogates
                )
                edit["endLine"], edit["endCol"] = _lsp_position_to_line_col(
                    source_lines, rng.get("end"), surrogates
                )
        except (ValueError, TypeError, OverflowError) as exc:
            return _err("invalid_range", str(exc))

    # Compute text spans once: preview and both write routes preserve the same payloads.
    routing = "mixed/text-first" if mixed else "text"
    phase_results = []

    def phase_result(phase, result):
        """Retain each native receipt before a later phase can hide its publication."""
        result = dict(result) if isinstance(result, dict) else _err("invalid_response", str(result))
        native_data = result.get("data")
        result["data"] = dict(native_data) if isinstance(native_data, dict) else {}
        if not mixed:
            return _with_norm(result, normalized_for_echo, routing=routing)
        phase_results.append({"phase": phase, "response": {**result, "data": dict(result["data"])}})
        committed = [
            entry
            for entry in phase_results
            if entry["response"]["data"].get("source_saved") is True
            or entry["response"]["data"].get("applied") is True
            or (
                entry["response"].get("success") is True
                and not entry["response"]["data"].get("no_op")
                and entry["response"]["data"].get("source_saved") is not False
                and entry["response"]["data"].get("applied") is not False
            )
        ]
        data = result["data"]
        data["phase_results"] = list(phase_results)
        if committed:
            data.update(
                source_saved=True,
                path=confirmed_script_path(name, path, committed[-1]["response"]),
                committed_phases=[entry["phase"] for entry in committed],
            )
            if data["path"] is None:
                result.update(
                    success=False,
                    code="unconfirmed_script_path",
                    message="Inspect the committed phase before continuing. The Editor returned a different script.",
                )
                data.update(
                    outcome="partial",
                    failed_phase=phase,
                    retry_safe=False,
                    recovery_action="inspect_saved_source",
                )
                return _with_norm(result, normalized_for_echo, routing=routing)
            latest = committed[-1]["response"]["data"]
            for key in ("sha256", "bytes_sha256"):
                if key in latest:
                    data[f"committed_{key}"] = latest[key]
            if not result.get("success"):
                saved_this_phase = committed[-1]["phase"] == phase
                data.update(
                    outcome="partial",
                    failed_phase=phase,
                    retry_safe=False,
                    recovery_action=(
                        "refresh_then_resume_remaining"
                        if saved_this_phase and phase == "text"
                        else "refresh_only"
                        if saved_this_phase
                        else "inspect_then_resume_remaining"
                    ),
                    retry_guidance="Inspect the retained phase receipts and current source. Do not replay committed edits; retry refresh or only the remaining edits.",
                )
        return _with_norm(result, normalized_for_echo, routing=routing)

    text_indexes = [index for index, edit in enumerate(edits) if edit.get("op", "") in TEXT]
    text_edits = [edits[index] for index in text_indexes]
    struct_edits = [edit for edit in edits if edit.get("op", "") in STRUCT]
    budget = bounded_regex.WorkBudget()
    try:
        at_edits = await _text_edit_spans(
            contents, text_edits, mixed=mixed, line_metadata=line_metadata, budget=budget
        )
        extra_spans = len(at_edits) - len(text_edits)
        if extra_spans:
            # Bound the additional source-buffer copies from multi-match regex operations.
            max_buffer_chars = len(contents) + sum(len(span["newText"]) for span in at_edits)
            budget.consume(max_buffer_chars * extra_spans)
    except _TextEditError as exc:
        details = (
            {"edit_index": text_indexes[exc.edit_index]} if exc.edit_index is not None else None
        )
        return _with_norm(
            _err(exc.code, str(exc), extra=details), normalized_for_echo, routing=routing
        )
    except Exception as exc:
        return _with_norm(
            _err("conversion_failed", f"Text edit conversion failed: {exc}"),
            normalized_for_echo,
            routing=routing,
        )

    if preview:
        response = await send_with_unity_instance(
            async_send_command_with_retry,
            unity_instance,
            "manage_script",
            {
                "action": "preview_text_edits",
                "name": name,
                "path": path,
                "edits": at_edits,
                "precondition_sha256": hashlib.sha256(contents.encode("utf-8")).hexdigest(),
                "options": {
                    **dict(options or {}),
                    "preview": True,
                    "applyMode": "atomic"
                    if len(at_edits) > 1
                    else (options or {}).get("applyMode", "sequential"),
                },
            },
        )
        prepared = await _prepared_handoff(
            response, unity_instance, script_source_candidates(name, path)
        )
        return (
            _with_norm(prepared, normalized_for_echo, routing="text/preview")
            if prepared.get("success")
            else prepared
        )

    sha = hashlib.sha256(contents.encode("utf-8")).hexdigest()
    if at_edits:
        params_text: dict[str, Any] = {
            "action": "apply_text_edits",
            "name": name,
            "path": path,
            "namespace": namespace,
            "scriptType": script_type,
            "edits": at_edits,
            "precondition_sha256": sha,
            "options": {
                "refresh": (options or {}).get("refresh", "debounced"),
                "validate": (options or {}).get("validate", "standard"),
                "applyMode": "atomic"
                if len(at_edits) > 1
                else (options or {}).get("applyMode", "sequential"),
            },
        }
        recovery = await prepare_edit_recovery(unity_instance, params_text, _preview_for_recovery)
        if isinstance(recovery, dict):
            return recovery
        text_pre_sha, text_expected_sha = recovery

        async def _verify_text():
            if await verify_edit_by_sha(
                unity_instance,
                params_text["name"],
                params_text["path"],
                text_pre_sha,
                expected_sha=text_expected_sha,
            ):
                return {
                    "success": True,
                    "message": "Text edits applied (verified after domain reload).",
                    "data": {
                        "sha256": text_expected_sha,
                        "path": script_source_candidates(params_text["name"], params_text["path"])[
                            0
                        ],
                    },
                }
            return {
                "success": False,
                "code": "edit_unconfirmed",
                "message": "The edit response was lost; inspect the script before retrying.",
                "data": {"execution_status": "unknown", "retry_safe": False},
            }

        response = await send_mutation(
            ctx, unity_instance, "manage_script", params_text, verify_after_disconnect=_verify_text
        )
        response = phase_result("text", response)
        if not (isinstance(response, dict) and response.get("success")):
            return response
        if not mixed:
            return _with_norm(response, normalized_for_echo, routing=routing)
        # The structural phase must not verify against changes from the text phase.
        text_data = response.get("data")
        sha = text_data.get("sha256") if isinstance(text_data, dict) else None
        if not isinstance(sha, str) or not re.fullmatch(r"[0-9a-fA-F]{64}", sha):
            sha = None
            try:
                sha_response = await send_with_unity_instance(
                    async_send_command_with_retry,
                    unity_instance,
                    "manage_script",
                    {"action": "get_sha", "name": name, "path": path},
                )
                sha_data = (
                    sha_response.get("data")
                    if isinstance(sha_response, dict) and sha_response.get("success")
                    else None
                )
                candidate_sha = sha_data.get("sha256") if isinstance(sha_data, dict) else None
                if isinstance(candidate_sha, str) and re.fullmatch(
                    r"[0-9a-fA-F]{64}", candidate_sha
                ):
                    sha = candidate_sha
            except Exception:
                pass
        if sha is not None:
            sha = sha.lower()

    if struct_edits:
        opts2 = dict(options or {})
        opts2.setdefault("refresh", "debounced")
        params_struct: dict[str, Any] = {
            "action": "edit",
            "name": name,
            "path": path,
            "namespace": namespace,
            "scriptType": script_type,
            "edits": struct_edits,
            "options": opts2,
        }
        if sha is not None:
            params_struct["precondition_sha256"] = sha
        recovery = await prepare_edit_recovery(unity_instance, params_struct, _preview_for_recovery)
        if isinstance(recovery, dict):
            result = phase_result("structured", recovery)
            # Preview failed before the next write was dispatched. Verification
            # can compare the known prefix without guessing about lost replies.
            data = result["data"]
            for field in ("sha256", "bytes_sha256"):
                if f"committed_{field}" in data:
                    data[field] = data[f"committed_{field}"]
            return result
        struct_pre_sha, struct_expected_sha = recovery
        if struct_pre_sha is not None:
            params_struct["precondition_sha256"] = struct_pre_sha

        async def _verify_struct():
            if await verify_edit_by_sha(
                unity_instance,
                params_struct["name"],
                params_struct["path"],
                struct_pre_sha,
                expected_sha=struct_expected_sha,
            ):
                return {
                    "success": True,
                    "message": "Edit applied (verified after domain reload).",
                    "data": {
                        "sha256": struct_expected_sha,
                        "path": script_source_candidates(
                            params_struct["name"], params_struct["path"]
                        )[0],
                    },
                }
            return {
                "success": False,
                "code": "edit_unconfirmed",
                "message": "The edit response was lost; inspect the script before retrying.",
                "data": {"execution_status": "unknown", "retry_safe": False},
            }

        try:
            response = await send_mutation(
                ctx,
                unity_instance,
                "manage_script",
                params_struct,
                verify_after_disconnect=_verify_struct,
            )
        except Exception as exc:
            # Tool boundary: a later transport/verification failure must not erase a known commit.
            logger.exception("Structured phase failed after mixed text publication")
            response = _err("edit_unconfirmed", str(exc), extra={"execution_status": "unknown"})
        return phase_result("structured", response)

    return _with_norm(
        {"success": True, "message": "Applied text edits (no structured ops)"},
        normalized_for_echo,
        routing=routing,
    )

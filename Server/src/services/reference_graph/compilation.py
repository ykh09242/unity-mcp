"""Build-context filtering using compiler-provided defines, without executing code."""

from __future__ import annotations

import re
from collections.abc import Callable, Iterator

from services.reference_graph.csharp_lexing import (
    CSHARP_NEWLINE,
    CSHARP_NEWLINE_CHARS,
    DELIMITER_RUN,
    STRING_PREFIX,
    scan_string,
)

_WORD = re.compile(r"[^\W\d]\w*", re.UNICODE)
_CONDITION = re.compile(r"\s*(&&|\|\||==|!=|[!()]|[^\W\d]\w*)", re.UNICODE)
_PRECEDENCE = {"||": 1, "&&": 2, "==": 3, "!=": 3, "!": 4}


class ConditionalScanError(ValueError):
    """Conditional directives cannot be safely analyzed."""


def condition(text: str, defines: set[str], *, check: Callable[[], None] = lambda: None) -> bool:
    """Evaluate C# conditional symbols with an iterative boolean parser."""
    values, operators = [], []
    offset, operand = 0, True

    def apply():
        check()
        operator = operators.pop()
        if operator == "!":
            values.append(not values.pop())
        else:
            right, left = values.pop(), values.pop()
            values.append(
                left and right
                if operator == "&&"
                else left or right
                if operator == "||"
                else left == right
                if operator == "=="
                else left != right
            )

    text = text.split("//", 1)[0].strip()
    try:
        while offset < len(text):
            check()
            match = _CONDITION.match(text, offset)
            if match is None:
                raise ConditionalScanError("Unsupported conditional expression")
            token, offset = match[1], match.end()
            if operand:
                if token in {"!", "("}:
                    operators.append(token)
                    continue
                if _WORD.fullmatch(token) is None:
                    raise ConditionalScanError("A conditional symbol is required")
                values.append(token == "true" or token != "false" and token in defines)
                operand = False
            elif token == ")":
                while operators and operators[-1] != "(":
                    apply()
                if not operators:
                    raise ConditionalScanError("Unmatched conditional parenthesis")
                operators.pop()
            elif token in _PRECEDENCE and token != "!":
                while (
                    operators
                    and operators[-1] != "("
                    and _PRECEDENCE[operators[-1]] >= _PRECEDENCE[token]
                ):
                    apply()
                operators.append(token)
                operand = True
            else:
                raise ConditionalScanError("A conditional operator is required")
        if operand:
            raise ConditionalScanError("Incomplete conditional expression")
        while operators:
            if operators[-1] == "(":
                raise ConditionalScanError("Unmatched conditional parenthesis")
            apply()
        if len(values) != 1:
            raise ConditionalScanError("Invalid conditional expression")
        return values[0]
    except IndexError as error:
        raise ConditionalScanError("Invalid conditional expression") from error


def _scan_active_line(source: str, offset: int, end: int, check: Callable[[], None]) -> int:
    while offset < end:
        check()
        if source.startswith("//", offset):
            return end
        elif source.startswith("/*", offset):
            close = source.find("*/", offset + 2)
            offset = len(source) if close < 0 else close + 2
        elif source[offset] in "$@\"'" and (prefix := STRING_PREFIX.match(source, offset)):
            offset = scan_string(source, prefix, check).after
        elif source[offset] == "$":
            offset = DELIMITER_RUN.match(source, offset).end()
        else:
            offset += 1
    return offset


def _source_lines(source: str) -> Iterator[str]:
    start = 0
    for newline in CSHARP_NEWLINE.finditer(source):
        yield source[start : newline.end()]
        start = newline.end()
    if start < len(source):
        yield source[start:]


def _blank_line(line: str, check: Callable[[], None]) -> str:
    chunks = []
    for offset in range(0, len(line), 4096):
        check()
        chunks.append(
            "".join(
                char if char in CSHARP_NEWLINE_CHARS else " "
                for char in line[offset : offset + 4096]
            )
        )
    return "".join(chunks)


def source_for_build(
    source: str, context: dict | None, *, check: Callable[[], None] = lambda: None
) -> tuple[str, dict, tuple[dict, ...]]:
    """Preserve source lines and disclose fallback/inactive coverage explicitly."""
    check()
    if context is not None and not isinstance(context, dict):
        raise ValueError("Invalid native compilation context")
    context = context or {}
    build = {
        key: value
        for key, value in context.items()
        if key
        in {
            "state",
            "assembly",
            "references",
            "revision",
            "binding_revision",
            "target",
            "assemblies_type",
            "error",
        }
    }
    if any(
        not isinstance(value, str) and value is not None
        for key, value in build.items()
        if key != "references"
    ):
        raise ValueError("Invalid native compilation context metadata")
    if "references" in build and (
        not isinstance(build["references"], list)
        or any(not isinstance(value, str) for value in build["references"])
    ):
        raise ValueError("Invalid native assembly references")
    if build.get("binding_revision"):
        # Global membership revisions fence transport pages, not this assembly's
        # semantics. Unchanged assemblies share metadata across membership edits.
        build["revision"] = build["binding_revision"]
    if context.get("state") == "not_in_compilation":
        return "", build, ({"reason": "inactive_build_context", "line": 0},)
    known = context.get("state") == "available"
    supplied = context.get("defines", [])
    if known and (
        not isinstance(context.get("assembly"), str)
        or not context["assembly"]
        or not isinstance(supplied, list)
        or any(not isinstance(value, str) or not _WORD.fullmatch(value) for value in supplied)
        or not isinstance(context.get("references", []), list)
        or any(not isinstance(value, str) for value in context.get("references", []))
    ):
        raise ValueError("Invalid native compilation context")
    if "#" not in source:
        return (
            source,
            build,
            ({"reason": "build_context_unavailable", "line": 0},)
            if context.get("state") == "unavailable"
            else (),
        )
    defines, stack, output = set(supplied) if known else set(), [], []
    active, conditional = True, False
    offset, line_end = 0, 0
    for number, line in enumerate(_source_lines(source), 1):
        check()
        line_start = line_end
        line_end += len(line)
        # A literal or block comment in active code can span later lines.
        # Inactive text cannot open either before the next directive.
        directive = re.match(r"\s*#\s*(\w+)\b(.*)", line) if offset <= line_start else None
        if directive:
            kind, text = directive[1], directive[2].strip()
            conditional |= kind in {"if", "elif", "else", "endif"}
            if not known:
                output.append(line)
                continue
            if kind == "if":
                selected = condition(text, defines, check=check)
                stack.append([active, selected, False])
                active = active and selected
            elif kind in {"elif", "else"}:
                if not stack or stack[-1][2]:
                    raise ConditionalScanError(f"Invalid conditional branch at line {number}")
                parent, taken, _ = stack[-1]
                selected = condition(text, defines, check=check) if kind == "elif" else True
                active = parent and not taken and selected
                stack[-1][1] |= selected
                stack[-1][2] = kind == "else"
            elif kind == "endif":
                if not stack:
                    raise ConditionalScanError(f"Unmatched endif at line {number}")
                active = stack.pop()[0]
            elif kind in {"define", "undef"} and active:
                symbol = text.split("//", 1)[0].strip()
                if not _WORD.fullmatch(symbol) or symbol in {"true", "false"}:
                    raise ConditionalScanError(f"Invalid conditional symbol at line {number}")
                if kind == "define":
                    defines.add(symbol)
                else:
                    defines.discard(symbol)
            output.append(_blank_line(line, check))
        elif active:
            output.append(line)
            offset = _scan_active_line(source, max(offset, line_start), line_end, check)
        else:
            output.append(_blank_line(line, check))
    if known and stack:
        raise ConditionalScanError("Unclosed conditional compilation block")
    issues = (
        ({"reason": "build_context_unavailable", "line": 0},)
        if not known and (conditional or context.get("state") == "unavailable")
        else ()
    )
    return "".join(output), build, issues

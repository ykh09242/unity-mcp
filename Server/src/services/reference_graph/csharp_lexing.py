"""C# literal boundaries shared by tokenization and conditional compilation."""

from __future__ import annotations

from collections.abc import Callable
from dataclasses import dataclass
import re
from typing import NamedTuple

CSHARP_NEWLINE_CHARS = "\r\n\u0085\u2028\u2029"
CSHARP_NEWLINE = re.compile(rf"\r\n|[{CSHARP_NEWLINE_CHARS}]")
STRING_PREFIX = re.compile(r'(?:\$+@?|@\$?)?("{3,}|"|\')')
DELIMITER_RUN = re.compile(r'\{+|\}+|"+|\$+')


@dataclass(slots=True)
class _StringFrame:
    marker: str
    verbatim: bool
    dollars: int
    depth: int | None = None  # None in literal text, zero at the top of a hole.
    format_text: bool = False

    @classmethod
    def open(cls, prefix: re.Match) -> tuple[_StringFrame, int]:
        verbatim = "@" in prefix[0]
        marker = '"' if verbatim else prefix[1]
        return cls(marker, verbatim, prefix[0].count("$")), prefix.start(1) + len(marker)


class StringSpan(NamedTuple):
    outer: _StringFrame
    content: int
    end: int | None
    after: int
    hole: int | None


def scan_string(
    source: str,
    prefix: re.Match,
    check: Callable[[], None],
    *,
    interpolation_code: bytearray | None = None,
) -> StringSpan:
    """Locate the end of an entire literal, including all nested interpolation frames."""
    outer, content = _StringFrame.open(prefix)
    stack, offset, end, hole = [outer], content, None, None
    while stack and offset < len(source):
        check()
        frame, char = stack[-1], source[offset]
        if frame.depth is None:
            if (
                interpolation_code is not None
                and not frame.verbatim
                and len(frame.marker) == 1
                and char in CSHARP_NEWLINE_CHARS
            ):
                # Incomplete ordinary literals in disabled source or a draft end here.
                stack.pop()
                continue
            if char == frame.marker[0]:
                if frame.verbatim and source.startswith('""', offset):
                    offset += 2
                    continue
                if len(frame.marker) > 1:
                    run = DELIMITER_RUN.match(source, offset).end()
                    if run - offset < len(frame.marker):
                        offset = run
                        continue
                end = offset
                offset += len(frame.marker)
                stack.pop()
                continue
            if char == "{" and frame.dollars:
                run = DELIMITER_RUN.match(source, offset).end()
                count = run - offset
                opens_hole = count % 2 == 1 if len(frame.marker) == 1 else count >= frame.dollars
                if opens_hole:
                    if hole is None:
                        hole = offset
                    frame.depth = 0
                offset = run
                continue
            if char == "\\" and len(frame.marker) == 1 and not frame.verbatim:
                if (
                    interpolation_code is None
                    or offset + 1 >= len(source)
                    or source[offset + 1] not in CSHARP_NEWLINE_CHARS
                ):
                    offset += 1
        elif char == "}" and frame.depth == 0:
            run = DELIMITER_RUN.match(source, offset).end()
            if run - offset >= frame.dollars:
                offset += frame.dollars
                frame.depth, frame.format_text = None, False
            else:
                offset = run
            continue
        elif not frame.format_text:
            if source.startswith("//", offset):
                newline = CSHARP_NEWLINE.search(source, offset + 2)
                offset = newline.end() if newline else len(source)
                continue
            if source.startswith("/*", offset):
                stop = source.find("*/", offset + 2)
                offset = len(source) if stop < 0 else stop + 2
                continue
            nested = STRING_PREFIX.match(source, offset) if char in "$@\"'" else None
            if nested:
                literal, offset = _StringFrame.open(nested)
                stack.append(literal)
                continue
            if char == "$":
                offset = DELIMITER_RUN.match(source, offset).end()
                continue
            if interpolation_code is not None:
                interpolation_code[offset] = min(255, len(stack))
            if char in "([{":
                frame.depth += 1
            elif char in ")]}" and frame.depth:
                frame.depth -= 1
            elif source.startswith("::", offset):
                offset += 2
                continue
            elif char == ":" and frame.depth == 0:
                frame.format_text = True
        offset += 1
    return StringSpan(outer, content, None if stack else end, min(offset, len(source)), hole)

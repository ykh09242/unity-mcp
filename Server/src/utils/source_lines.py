"""Locate search offsets without normalizing Unity's source-line boundaries."""

from collections.abc import Iterable
from dataclasses import dataclass
import re


@dataclass(frozen=True, slots=True)
class SourceLine:
    number: int
    start: int
    end: int


def source_line_locations(contents: str, offsets: Iterable[int]) -> dict[int, SourceLine]:
    """Scan boundaries once for selected offsets, including reverse regex results."""
    selected = sorted(set(offsets))
    if not selected:
        return {}

    # Match the edit coordinates and ManageScript's read window: CR, LF and CRLF
    # (one boundary) end a line. Offsets still address the original source.
    delimiter = re.compile(r"[\r\n]")
    number = 1
    start = 0
    line = None
    locations = {}
    for offset in selected:
        # Both characters of CRLF still address the preceding line.
        stop = offset - 1 if offset and contents.startswith("\r\n", offset - 1) else offset
        if line is None or stop > line.end:
            if line is not None:
                # We already found this boundary when locating the previous hit.
                start = line.end + (2 if contents.startswith("\r\n", line.end) else 1)
                number += 1

            # Count only skipped lines. A single-delimiter gap needs just one
            # native count, and only mixed gaps require CRLF correction.
            cr = contents.rfind("\r", start, stop)
            lf = contents.rfind("\n", start, stop)
            if cr >= 0:
                number += contents.count("\r", start, cr + 1)
            if lf >= 0:
                number += contents.count("\n", start, lf + 1)
            if cr >= 0 and lf >= 0:
                number -= contents.count("\r\n", start, min(cr + 2, lf + 1))
            start = max(start, cr + 1, lf + 1)
            boundary = delimiter.search(contents, stop)
            line = SourceLine(number, start, boundary.start() if boundary else len(contents))
        locations[offset] = line
    return locations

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
    previous = 0
    number = 1
    start = 0
    line = None
    locations = {}
    for offset in selected:
        # Both bytes of CRLF still address the preceding line. Count only
        # complete boundaries between successive offsets using native scans.
        stop = offset - 1 if offset and contents.startswith("\r\n", offset - 1) else offset
        if line is None or stop > line.end:
            number += (
                contents.count("\r", previous, stop)
                + contents.count("\n", previous, stop)
                - contents.count("\r\n", previous, stop)
            )
            start = max(
                start,
                contents.rfind("\r", previous, stop) + 1,
                contents.rfind("\n", previous, stop) + 1,
            )
            boundary = delimiter.search(contents, stop)
            line = SourceLine(number, start, boundary.start() if boundary else len(contents))
        previous = stop
        locations[offset] = line
    return locations

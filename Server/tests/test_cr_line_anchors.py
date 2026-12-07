import re

import pytest

from services.tools import bounded_regex
from services.tools.script_apply_edits import _apply_edits_locally


@pytest.mark.parametrize(
    ("pattern", "expected"),
    [
        (r"^x$", r"(?:^|(?<=\r)(?!\n))x(?:$|(?=\r(?!\n)))"),
        (r"\^\$", r"\^\$"),
        (r"[^$]", r"[^$]"),
        (r"[]^$]", r"[]^$]"),
        (r"[^]$]+$", r"[^]$]+(?:$|(?=\r(?!\n)))"),
    ],
)
def test_anchor_rewrite_skips_escapes_and_classes(pattern, expected):
    assert bounded_regex.cr_line_anchors(pattern) == expected


def test_multiline_anchors_meet_every_line_ending():
    text = "a\rb\r\nc\nd"
    starts = [m.start() for m in bounded_regex.find_matches(r"^", text, re.MULTILINE)]
    ends = [m.start() for m in bounded_regex.find_matches(r"$", text, re.MULTILINE)]
    assert starts == [0, 2, 5, 7]
    assert ends == [1, 4, 6, 8]


def test_anchors_without_multiline_are_unchanged():
    assert [m.group() for m in bounded_regex.find_matches(r"^\w", "a\rb", 0)] == ["a"]


@pytest.mark.asyncio
async def test_lone_cr_file_accepts_line_anchored_replacement():
    text = "int a;\rint b;\r"
    edited = await _apply_edits_locally(
        text, [{"op": "regex_replace", "pattern": r"^int b;$", "replacement": "int c;"}]
    )
    assert edited == "int a;\rint c;\r"

import re

import pytest

from services.tools import bounded_regex
from services.tools.script_apply_edits import _preview_text_spans, _text_edit_spans


@pytest.mark.parametrize("space", [" ", "\u00a0", "\u2003"])
@pytest.mark.parametrize("newline", ["\r", "\n", "\r\n"])
def test_verbose_scoped_multiline_disable_preserves_engine_matches(space, newline):
    import regex

    pattern = r"(?x)(?" + space + r"-m:^int\ X;$)"
    text = newline.join(["top", "int X;", "bottom"])
    rewritten = bounded_regex.cr_line_anchors(pattern)
    assert rewritten == pattern
    try:
        original = regex.search(pattern, text, regex.MULTILINE)
    except regex.error:
        # Newer engines reject non-ASCII flag spacing. Rewriting must not admit it.
        with pytest.raises(regex.error):
            regex.search(rewritten, text, regex.MULTILINE)
    else:
        assert original is None and regex.search(rewritten, text, regex.MULTILINE) is None


async def _edit(text, edits):
    # The production path: spans from the original buffer, replayed for the preview.
    return _preview_text_spans(text, await _text_edit_spans(text, edits))


@pytest.mark.parametrize(
    ("pattern", "expected"),
    [
        (r"^x$", r"(?:^|(?<=\r)(?!\n))x(?:(?=\r)|(?!(?<=\r)\n)$)"),
        (r"\^\$", r"\^\$"),
        (r"[^$]", r"[^$]"),
        (r"[]^$]", r"[]^$]"),
        (r"[^]$]+$", r"[^]$]+(?:(?=\r)|(?!(?<=\r)\n)$)"),
        (r"(?#^ and $)x", r"(?#^ and $)x"),
    ],
)
def test_anchor_rewrite_skips_escapes_and_classes(pattern, expected):
    assert bounded_regex.cr_line_anchors(pattern) == expected


def test_multiline_anchors_meet_every_line_ending():
    text = "a\rb\r\nc\nd"
    starts = [m.start() for m in bounded_regex.find_matches(r"^", text, re.MULTILINE)]
    ends = [m.start() for m in bounded_regex.find_matches(r"$", text, re.MULTILINE)]
    assert starts == [0, 2, 5, 7]
    assert ends == [1, 3, 6, 8]


def test_anchors_without_multiline_are_unchanged():
    assert [m.group() for m in bounded_regex.find_matches(r"^\w", "a\rb", 0)] == ["a"]


@pytest.mark.asyncio
async def test_lone_cr_file_accepts_line_anchored_replacement():
    text = "int a;\rint b;\r"
    edited = await _edit(
        text, [{"op": "regex_replace", "pattern": r"^int b;$", "replacement": "int c;"}]
    )
    assert edited == "int a;\rint c;\r"


@pytest.mark.asyncio
@pytest.mark.parametrize("newline", ["\r", "\n", "\r\n"])
async def test_line_anchored_replacement_meets_every_line_ending(newline):
    text = f"int a;{newline}int b;{newline}"
    edited = await _edit(
        text, [{"op": "regex_replace", "pattern": r"^int b;$", "replacement": "int c;"}]
    )
    assert edited == f"int a;{newline}int c;{newline}"


@pytest.mark.asyncio
async def test_replace_range_counts_only_cr_lf_and_crlf_lines():
    # Form feed and U+2028 are text, not line ends, for edit coordinates.
    text = "a\fb c\nd\n"
    edited = await _edit(
        text,
        [
            {
                "op": "replace_range",
                "startLine": 2,
                "startCol": 1,
                "endLine": 2,
                "endCol": 2,
                "text": "D",
            }
        ],
    )
    assert edited == "a\fb c\nD\n"


@pytest.mark.parametrize("ending", ["\r", "\n", "\r\n"])
def test_effective_scope_and_verbose_comments(ending):
    import regex

    source = ending.join(("top", "int X;", "bottom"))
    for pattern in [r"(?-m:^int X;$)", r"(?m:(?-m:^int X;$))", r"(?x)(? -m:^int\ X;$)"]:
        assert not bounded_regex.find_matches(pattern, source, regex.MULTILINE)
    matches = bounded_regex.find_matches("(?x)# [ ^ $\n" + r"^int\ X;$", source, regex.MULTILINE)
    assert [match.group() for match in matches] == ["int X;"]


@pytest.mark.asyncio
async def test_posix_class_keeps_literal_anchor_and_match_positions():
    import regex

    pattern = r"[[:alpha:]$]"
    text = "a=b$"
    assert [m.span() for m in bounded_regex.find_matches(pattern, text, re.MULTILINE)] == [
        m.span() for m in regex.finditer(pattern, text, flags=regex.MULTILINE)
    ]
    result = await _edit(
        text, [{"op": "regex_replace", "pattern": pattern, "replacement": "X", "count": 0}]
    )
    assert result == "X=XX"


@pytest.mark.parametrize("newline", ["\r", "\r\n", "\n"])
def test_escaped_end_in_regex_comment_preserves_following_anchors(newline):
    pattern = r"(?#note\) [)^a$"
    assert [
        m.group()
        for m in bounded_regex.find_matches(pattern, newline.join(("b", "a", "b")), re.MULTILINE)
    ] == ["a"]

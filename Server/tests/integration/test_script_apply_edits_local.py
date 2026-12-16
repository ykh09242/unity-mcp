"""Tests for script_apply_edits.py local helper functions.

Focuses on _find_best_closing_brace_match, _find_best_anchor_match
and _is_in_string_context — especially around C# string variants
(verbatim, interpolated, raw) that can fool brace/anchor matching.
"""

import re

from services.tools.script_apply_edits import (
    _find_best_closing_brace_match,
    _find_best_anchor_match,
    _iter_csharp_tokens,
)


def _is_in_string_context(text: str, position: int) -> bool:
    """Classify one position with the production C# tokenizer."""
    for pos, _, is_code, _ in _iter_csharp_tokens(text):
        if pos == position:
            return not is_code
        if pos > position:
            break
    return False


# ── _is_in_string_context ────────────────────────────────────────────


class TestIsInStringContext:
    def test_plain_code_not_in_string(self):
        text = "int x = 42;"
        assert not _is_in_string_context(text, 4)

    def test_inside_regular_string(self):
        text = 'string s = "hello world";'
        # Position inside "hello world"
        pos = text.index("hello")
        assert _is_in_string_context(text, pos)

    def test_inside_verbatim_string(self):
        text = 'string s = @"C:\\Users\\file";'
        pos = text.index("C:")
        assert _is_in_string_context(text, pos)

    def test_inside_interpolated_string(self):
        text = 'string s = $"Value: {x}";'
        # The "Value" part is inside the string
        pos = text.index("Value")
        assert _is_in_string_context(text, pos)

    def test_interpolation_hole_is_not_string(self):
        text = 'string s = $"Value: {x}";'
        # The x inside {x} is in an interpolation hole — it's code, not string
        brace_pos = text.index("{x}") + 1  # the 'x'
        assert not _is_in_string_context(text, brace_pos)

    def test_inside_single_line_comment(self):
        text = "int x = 1; // this is a comment"
        pos = text.index("this")
        assert _is_in_string_context(text, pos)

    def test_inside_multi_line_comment(self):
        text = "int x = 1; /* block { } */ int y = 2;"
        pos = text.index("block")
        assert _is_in_string_context(text, pos)

    def test_after_comment_is_code(self):
        text = "// comment\nint x = 1;"
        pos = text.index("int")
        assert not _is_in_string_context(text, pos)

    def test_verbatim_string_doubled_quotes(self):
        text = 'string s = @"He said ""hello""";'
        # The whole thing is one string ending at the final ";
        pos = text.index("hello")
        assert _is_in_string_context(text, pos)

    def test_interpolated_verbatim_combined(self):
        text = 'string s = $@"Path: {dir}\\file";'
        # "Path" is inside the string
        pos = text.index("Path")
        assert _is_in_string_context(text, pos)

    def test_raw_string_literal(self):
        text = 'string s = """\n{ }\n""";'
        pos = text.index("{ }")
        assert _is_in_string_context(text, pos)

    def test_interpolated_raw_string_content(self):
        text = 'string s = $"""\n    Hello {name}\n    """;'
        # "Hello" is string content (non-code)
        pos = text.index("Hello")
        assert _is_in_string_context(text, pos)

    def test_interpolated_raw_string_hole_is_code(self):
        text = 'string s = $"""\n    Hello {name}\n    """;'
        # "name" inside {name} is in an interpolation hole — code
        pos = text.index("name")
        assert not _is_in_string_context(text, pos)

    def test_multi_dollar_raw_string_content(self):
        text = 'string s = $$"""\n    {literal} {{interp}}\n    """;'
        # {literal} has only 1 brace — it's literal string content
        pos = text.index("literal")
        assert _is_in_string_context(text, pos)

    def test_multi_dollar_raw_string_hole_is_code(self):
        text = 'string s = $$"""\n    {literal} {{interp}}\n    """;'
        # {{interp}} has 2 braces matching $$ — it's an interpolation hole
        pos = text.index("interp")
        assert not _is_in_string_context(text, pos)

    def test_interpolated_raw_string_closing(self):
        text = 'string s = $"""\n    body\n    """; int x = 1;'
        # "x" after the closing """ is code
        pos = text.index("x = 1")
        assert not _is_in_string_context(text, pos)


# ── _find_best_closing_brace_match ───────────────────────────────────


class TestFindBestClosingBraceMatch:
    def test_skips_braces_in_interpolated_strings(self):
        """Braces inside $"...{x}..." should not be scored as class-end."""
        code = (
            'public class Foo {\n    void M() {\n        string s = $"Score: {score}";\n    }\n}\n'
        )
        pattern = r"^\s*}\s*$"
        matches = list(re.finditer(pattern, code, re.MULTILINE))
        # There should be matches for the method close and class close
        assert len(matches) >= 1
        best = _find_best_closing_brace_match(matches, code)
        # The best match should be the class-closing brace, not one inside a string
        assert best is not None
        line_num = code[: best.start()].count("\n")
        # Class close is the last "}" line
        assert line_num == 4  # 0-indexed, line 5 is "}"

    def test_skips_braces_in_verbatim_strings(self):
        """@"{ }" should not confuse the scorer."""
        code = 'public class Foo {\n    string s = @"{ }";\n}\n'
        pattern = r"^\s*}\s*$"
        matches = list(re.finditer(pattern, code, re.MULTILINE))
        best = _find_best_closing_brace_match(matches, code)
        assert best is not None

    def test_prefers_class_brace_over_method_brace(self):
        """Should pick class-closing } (depth 1) over method-closing } (depth 2)."""
        code = (
            "public class Foo : MonoBehaviour\n"
            "{\n"
            "    private int score = 42;\n"
            "\n"
            "    void Start()\n"
            "    {\n"
            '        Debug.Log($"Score: {score}");\n'
            "    }\n"
            "\n"
            "    void OnGUI()\n"
            "    {\n"
            '        GUI.Label(new Rect(10, 10, 200, 20), $"Score: {score}");\n'
            "    }\n"
            "}\n"
        )
        pattern = r"^\s*}\s*$"
        matches = list(re.finditer(pattern, code, re.MULTILINE))
        # Should have 3 matches: Start close, OnGUI close, class close
        assert len(matches) == 3
        best = _find_best_closing_brace_match(matches, code)
        assert best is not None
        best_line = code[: best.start()].count("\n")
        # Class close is the last "}" — line 13 (0-indexed)
        assert best_line == 13

    def test_skips_braces_in_interpolated_raw_strings(self):
        """$\"\"\"{x}\"\"\" braces should not confuse the scorer."""
        code = (
            "public class Foo {\n"
            '    string s = $"""\n'
            "        { literal }\n"
            "        {interp}\n"
            '        """;\n'
            "}\n"
        )
        pattern = r"^\s*}\s*$"
        matches = list(re.finditer(pattern, code, re.MULTILINE))
        best = _find_best_closing_brace_match(matches, code)
        assert best is not None
        best_line = code[: best.start()].count("\n")
        assert best_line == 5  # class-closing brace

    def test_closing_brace_scorer_with_interpolated_code(self):
        """Realistic C# with multiple $"" strings should still find class-end."""
        code = (
            "using UnityEngine;\n"
            "public class HUD : MonoBehaviour {\n"
            "    void OnGUI() {\n"
            '        Debug.Log($"Score: {score}");\n'
            '        Debug.Log($@"Path: {path}\\save");\n'
            "    }\n"
            "}\n"
        )
        pattern = r"^\s*}\s*$"
        matches = list(re.finditer(pattern, code, re.MULTILINE))
        best = _find_best_closing_brace_match(matches, code)
        assert best is not None
        # Should pick the class-closing brace (last one)
        best_line = code[: best.start()].count("\n")
        assert best_line == 6  # 0-indexed


# ── _find_best_anchor_match with string-aware filtering ──────────────


class TestAnchorMatchFiltering:
    def test_anchor_skips_braces_in_interpolated_strings(self):
        """$"...{x}..." brace should not be picked as anchor match."""
        code = 'class Foo {\n    string s = $"val: {x}";\n    void M() { }\n}\n'
        # Pattern looking for closing brace at end of line
        pattern = r"^\s*}\s*$"
        flags = re.MULTILINE
        match = _find_best_anchor_match(pattern, code, flags, prefer_last=True)
        assert match is not None
        # Should match the class-closing brace, not anything inside the string
        best_line = code[: match.start()].count("\n")
        assert best_line == 3  # 0-indexed, class close

    def test_anchor_skips_braces_in_verbatim_strings(self):
        """@"{ }" should not confuse anchor matching."""
        code = 'class Foo {\n    string s = @"{ }";\n}\n'
        pattern = r"^\s*}\s*$"
        flags = re.MULTILINE
        match = _find_best_anchor_match(pattern, code, flags, prefer_last=True)
        assert match is not None


def test_directive_prose_and_cr_lines_do_not_steal_closing_brace():
    for ending in ("\r", "\r\n", "\n"):
        for directive in (
            "#region User's note\n#endregion",
            "#error Editor's note",
            "#warning Editor's note",
            "#if false\nbad ' text }\n#endif",
            "#if false\n#elif false\n/*\n#endif",
            "#if true\n#elif true\n/*\n#else\n/*\n#endif",
            "#if false\n#if SYMBOL\n/*\n#endif\n#else\n// ok\n#endif",
            "// don't",
            "'",
            '"',
        ):
            source = (
                "class Example {\n void Before() {\n }\n" + directive + "\n void After() {\n }\n}\n"
            ).replace("\n", ending)
            match = _find_best_anchor_match(r"}$", source, re.MULTILINE)
            assert match.start() == source.rindex("}"), (ending, directive)


def test_raw_string_holes_do_not_close_the_outer_class():
    source = (
        'class C {\r void Before(){\r }\r string value=$$"""\r{{ new { x = "}" }.x }}\r}\r""";\r}\r'
    )
    assert _is_in_string_context(source, source.index('}\r"""'))
    assert not _is_in_string_context(source, source.index("new"))
    assert _find_best_anchor_match(r"}$", source, re.MULTILINE).start() == source.rindex("}")


def test_multiple_braces_with_unknown_defines_require_a_unique_anchor():
    import pytest

    source = "class C {\nvoid First(){\n}\n#if EXTERNAL\n/*\n#endif\n}\n"
    with pytest.raises(ValueError, match="compilation symbols"):
        _find_best_anchor_match(r"}$", source, re.MULTILINE)


def test_symbolic_branches_preserve_unconditional_winner():
    for conditional in (
        "#if DEBUG\nusing X;\n#endif",
        "#if(DEBUG)\nvoid A(){\n}\n#else\nvoid B(){}\n#endif",
        "#if false\n/*\n#elif A\n#if B\nvoid F(){}\n#endif\n#else\n// }\n#endif",
        '#if A\nint n;\n#elif B\nstring value="}";\n#endif',
    ):
        source = "class C {\nvoid Earlier(){\n}\n" + conditional + "\n}\n"
        assert _find_best_anchor_match(r"}$", source, re.MULTILINE).start() == source.rindex("}")


def test_symbolic_branches_reject_conditional_winner_and_preserve_error_code():
    import asyncio
    import pytest
    from services.tools.script_apply_edits import _text_edit_spans, _TextEditError

    for source in (
        "class C {\n#if A\n}\n#else\n}\n#endif\n",
        "class C {\n}\n#if B\nclass D {\n}\n#endif\n",
    ):
        with pytest.raises(_TextEditError) as error:
            asyncio.run(
                _text_edit_spans(
                    source, [{"op": "regex_replace", "pattern": "}$", "replacement": "}"}]
                )
            )
        assert error.value.code == "ambiguous_conditional_anchor"
        assert error.value.edit_index == 0


def test_symbolic_namespace_can_change_depth_without_changing_anchor():
    source = (
        "#if A\nnamespace N {\n#endif\nclass C {\nvoid M(){\n}\n}\n#if A\n} // namespace\n#endif"
    )
    for defines in ("A", "true", "false"):
        text = source.replace("#if A", "#if " + defines)
        assert _find_best_anchor_match(r"}$", text, re.MULTILINE).start() == text.index("}\n#if")


def test_only_candidate_must_exist_outside_symbolic_branch():
    import pytest
    from services.tools.script_apply_edits import _TextEditError

    with pytest.raises(_TextEditError, match="compilation symbols"):
        _find_best_anchor_match(r"}$", "#if A\nclass C {\n}\n#endif", re.MULTILINE)

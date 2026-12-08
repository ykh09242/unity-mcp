"""Editor C# builds PowerShell single-quoted strings through one escaper.

PowerShell closes a single-quoted string at U+0027 and at U+2018-U+201B, so
doubling only the ASCII apostrophe breaks paths such as ``C:\\Users\\O\u2019Brien``.
Every Editor caller uses LocalHttpAuth.EscapePowerShellSingleQuoted instead.
"""

from pathlib import Path
import re

EDITOR = Path(__file__).resolve().parents[2] / "MCPForUnity" / "Editor"
ASCII_ONLY_ESCAPE = re.compile(r"""\.Replace\(\s*"'"\s*,\s*"''"\s*\)""")


def test_no_editor_code_doubles_only_the_ascii_apostrophe():
    offenders = [
        f"{path.relative_to(EDITOR)}:{text.count(chr(10), 0, match.start()) + 1}"
        for path in sorted(EDITOR.rglob("*.cs"))
        for text in [path.read_text(encoding="utf-8-sig")]
        for match in ASCII_ONLY_ESCAPE.finditer(text)
    ]
    assert offenders == []


def test_escaper_covers_all_powershell_single_quotes():
    source = (EDITOR / "Helpers" / "LocalHttpAuth.cs").read_text(encoding="utf-8-sig")
    assert "c >= '\\u2018' && c <= '\\u201B'" in source

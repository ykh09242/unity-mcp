"""Editor C# never takes the first AssetDatabase.FindAssets hit as a choice.

FindAssets returns GUIDs in database order, which changes between imports and
machines. A caller either requires a unique hit or orders the candidates. Each
remaining ``guids[0]`` must sit behind a uniqueness guard or be classified here.
"""

from pathlib import Path
import re

EDITOR = Path(__file__).resolve().parents[2] / "MCPForUnity" / "Editor"
FIRST_HIT = re.compile(r"\bguids\[0\]")
UNIQUE_GUARD = re.compile(r"guids\.Length\s*(==\s*1|>\s*1)")
# Package-root discovery looks up this package's own script; a second copy is a broken install.
CLASSIFIED = {"Helpers/AssetPathUtility.cs"}


def test_first_find_assets_hit_requires_a_unique_guard():
    offenders = []
    for path in sorted(EDITOR.rglob("*.cs")):
        relative = path.relative_to(EDITOR).as_posix()
        text = path.read_text(encoding="utf-8-sig")
        for match in FIRST_HIT.finditer(text):
            preceding = text[max(0, match.start() - 800) : match.start()]
            if relative not in CLASSIFIED and not UNIQUE_GUARD.search(preceding):
                offenders.append(f"{relative}:{text.count(chr(10), 0, match.start()) + 1}")
    assert offenders == []


def test_vfx_template_lookup_orders_candidates():
    source = (EDITOR / "Tools" / "Vfx" / "VfxGraphAssets.cs").read_text(encoding="utf-8-sig")
    # Shipped defaults use the package's declared folder and name precedence.
    # Named selectors use a single sorted inventory of package and project paths.
    inventory = source.split("private static string[] TemplatePaths()", 1)[1].split(
        "private static", 1
    )[0]
    assert re.search(
        r"PackageTemplates\(\)\s*\.Concat\(project\)\s*\.Distinct\(StringComparer\.Ordinal\)"
        r"\s*\.OrderBy\((\w+)\s*=>\s*\1,\s*StringComparer\.Ordinal\)\s*\.ToArray\(\)",
        inventory,
    )
    package_files = source.split("private static string[] FindContainedTemplateFiles(", 1)[1].split(
        "private static", 1
    )[0]
    assert package_files.index("files.Sort(StringComparer.Ordinal);") < package_files.index(
        "return files.ToArray();"
    )
    selection = source.split("private static string[] FindTemplates(", 1)[1].split(
        "private static", 1
    )[0]
    assert "var shipped = PackageTemplates().ToArray();" in selection
    assert "var paths = TemplatePaths();" in selection
    assert "return exact;" in selection and "return possible;" in selection

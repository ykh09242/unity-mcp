"""Tool launches of a Python module name where the module search path comes from.

`python -m` puts the caller's current directory first on the module search path, so a folder
holding a package named like the launched module runs in its place. A launch therefore passes
-P or -I, or runs in a fixed directory of this checkout that the module needs on its path.
"""

import ast
from pathlib import Path

TOOLS = Path(__file__).resolve().parents[1]
ROOT = TOOLS.parent
VERIFICATION = ROOT / "TestProjects/UnityMCPTests/Verification"
# Each of these sets cwd to this checkout or its Server folder and imports from there.
FIXED_DIRECTORY = {
    ("check_codex_interop.py", "tests.http.codex_interop_server"),
    ("check_transport_catalog.py", "pytest"),
    ("check_windows_regressions.py", "pytest"),
    ("fork_compatibility.py", "pytest"),
    ("format_scripts.py", "ruff"),
    ("lint_python.py", "pylint"),
}


def test_module_launch_from_an_inherited_directory_is_isolated():
    unclassified = []
    for path in sorted((*TOOLS.rglob("*.py"), *VERIFICATION.rglob("*.py"))):
        if "tests" in path.parts:
            continue
        for node in ast.walk(ast.parse(path.read_text(encoding="utf-8"))):
            if not isinstance(node, (ast.List, ast.Tuple)):
                continue
            words = [
                item.value if isinstance(item, ast.Constant) and isinstance(item.value, str) else ""
                for item in node.elts
            ]
            if "-m" not in words[:-1]:
                continue
            index = words.index("-m")
            module = words[index + 1]
            # An option after -m belongs to another program, such as git diff-tree -m.
            if not module or module.startswith("-") or {"-P", "-I"} & set(words[:index]):
                continue
            if (path.name, module) not in FIXED_DIRECTORY:
                unclassified.append(f"{path.relative_to(ROOT).as_posix()}:{node.lineno} {module}")

    assert unclassified == []

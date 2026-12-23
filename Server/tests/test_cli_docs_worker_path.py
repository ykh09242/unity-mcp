"""The documentation worker imports the server from the parent's package root.

`python -c` puts the caller's current directory first on the module search path, so a folder
that holds a module named like one the worker imports could answer for the server.
"""

import json
import subprocess

from click.testing import CliRunner
import pytest

from cli.commands import docs
from cli.main import cli

# The child fetches a fixed URL. Its interpreter imports this module at startup.
STUB = """
import io
import urllib.request


class _Page(io.BytesIO):
    status = 200
    headers = {}

    def __init__(self, request):
        super().__init__(b"<html><body><h1>Physics</h1><p>Stubbed page.</p></body></html>")
        self.url = request.full_url


urllib.request.urlopen = lambda request, timeout=None: _Page(request)
"""
ANSWERS = 'import sys\nprint(\'{"success": true, "planted": true}\')\nsys.exit(0)\n'
FOLDERS = {
    "cli_package_that_answers": {"cli/__init__.py": ANSWERS},
    "empty_cli_package": {"cli/__init__.py": ""},
    "click_module_that_answers": {"click.py": ANSWERS},
    "utils_module": {"utils.py": "VALUE = 1\n"},
    "core_module": {"core.py": "VALUE = 1\n"},
}


def lookup(folder, stub):
    """Run `docs get` in a folder with the unmodified worker command and the stubbed fetch."""
    with pytest.MonkeyPatch.context() as patch:
        patch.setenv("PYTHONPATH", str(stub))
        patch.chdir(folder)
        result = CliRunner().invoke(
            cli, ["--no-project-context", "--format", "json", "docs", "get", "Physics"]
        )
    assert result.exit_code == 0, result.output
    return json.loads(result.output)


@pytest.fixture(scope="module")
def stub(tmp_path_factory):
    folder = tmp_path_factory.mktemp("stub")
    (folder / "sitecustomize.py").write_text(STUB, encoding="utf-8")
    return folder


@pytest.fixture(scope="module")
def clean_result(tmp_path_factory, stub):
    result = lookup(tmp_path_factory.mktemp("clean"), stub)
    assert result["success"] is True
    assert result["data"]["found"] is True
    assert result["data"]["class"] == "Physics"
    return result


@pytest.mark.parametrize("name", FOLDERS)
def test_docs_get_gives_the_same_result_beside_a_module_named_like_a_server_import(
    name, tmp_path, stub, clean_result
):
    for path, content in FOLDERS[name].items():
        (tmp_path / path).parent.mkdir(parents=True, exist_ok=True)
        (tmp_path / path).write_text(content, encoding="utf-8")

    assert lookup(tmp_path, stub) == clean_result


def test_worker_imports_the_parent_package_root_that_is_not_installed(tmp_path, monkeypatch):
    # A run from a source checkout has its package root only as the current-directory entry,
    # which the child does not get.
    commands = tmp_path / "checkout" / "src" / "cli" / "commands"
    commands.mkdir(parents=True)
    (commands.parent / "__init__.py").write_text("", encoding="utf-8")
    (commands / "__init__.py").write_text("", encoding="utf-8")
    (commands / "docs.py").write_text(
        "def _run_lookup_worker():\n    print('from the parent root')\n", encoding="utf-8"
    )
    monkeypatch.setattr(docs, "__file__", str(commands / "docs.py"))
    monkeypatch.chdir(tmp_path)

    completed = subprocess.run(
        docs._worker_command(), input="", capture_output=True, text=True, timeout=60
    )

    assert (completed.returncode, completed.stdout.strip()) == (0, "from the parent root")

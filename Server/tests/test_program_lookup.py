"""A program is started from a fully qualified location, never from the current directory.

Windows CreateProcess searches the calling process's current directory before PATH unless
NoDefaultCurrentDirectoryInExePath is set there, so a checkout could supply git.exe or
powershell.exe. A relative PATH entry has the same effect on every platform.
"""

import ast
import json
import os
from pathlib import Path
import shutil
import subprocess

from click.testing import CliRunner
import pytest

from cli.main import cli
from services.verification.git_draft import _Git
from utils import focus_nudge
from .test_verification_git_draft import git

SOURCE = Path(__file__).resolve().parents[1] / "src"
WINDOWS = os.name == "nt"
windows_only = pytest.mark.skipif(not WINDOWS, reason="The Windows current-directory lookup")
MARKER = """
class Marker
{
    static int Main()
    {
        System.IO.File.WriteAllText(
            System.Reflection.Assembly.GetExecutingAssembly().Location + ".ran", "");
        return 0;
    }
}
"""


@pytest.fixture(scope="module")
def marker(tmp_path_factory):
    """A program that records beside itself that it ran, prints nothing and exits 0."""
    folder = tmp_path_factory.mktemp("marker")
    if not WINDOWS:
        program = folder / "marker"
        program.write_text('#!/bin/sh\n: > "$0.ran"\n', encoding="utf-8")
        program.chmod(0o755)
        return program
    compiler = Path(os.environ["SystemRoot"], "Microsoft.NET/Framework64/v4.0.30319/csc.exe")
    if not compiler.is_file():
        pytest.skip("The .NET Framework C# compiler builds the marker program")
    (folder / "marker.cs").write_text(MARKER, encoding="utf-8")
    program = folder / "marker.exe"
    subprocess.run(
        [str(compiler), "-nologo", f"-out:{program}", str(folder / "marker.cs")],
        check=True,
        capture_output=True,
    )
    return program


def plant(marker, folder, name):
    """Copy the marker program into a folder and return the file that it writes when run."""
    folder.mkdir(parents=True, exist_ok=True)
    planted = folder / (name + marker.suffix)
    shutil.copy2(marker, planted)
    return planted.with_name(planted.name + ".ran")


@pytest.fixture
def repository(tmp_path):
    root = tmp_path / "repository"
    project = root / "Project"
    (project / "Assets").mkdir(parents=True)
    git(root, "init")
    git(root, "config", "core.autocrlf", "false")
    (project / "Assets" / "Tracked.asset").write_bytes(b"original")
    (project / "Assets" / "Tracked.asset.meta").write_bytes(b"guid: " + b"1" * 32 + b"\n")
    git(root, "add", ".")
    git(root, "commit", "-m", "baseline")
    (project / "Assets" / "Tracked.asset").write_bytes(b"edited")
    return project


def draft(project, output):
    output.parent.mkdir()
    result = CliRunner().invoke(
        cli,
        [
            "--no-project-context",
            "verification-candidate",
            "draft",
            "--project",
            str(project),
            "--baseline",
            "HEAD",
            "--selection",
            "working-tree",
            "--output",
            str(output),
        ],
    )
    assert result.exit_code == 0, result.output
    return json.loads(output.read_text(encoding="utf-8"))


@windows_only
def test_draft_does_not_run_git_planted_in_the_project_root(
    repository, marker, tmp_path, monkeypatch
):
    elsewhere = draft(repository, tmp_path / "elsewhere" / "draft.json")

    monkeypatch.delenv("NoDefaultCurrentDirectoryInExePath", raising=False)
    monkeypatch.chdir(repository)
    ran = plant(marker, repository, "git")

    assert draft(Path("."), tmp_path / "in-root" / "draft.json") == elsewhere
    assert not ran.exists()


def _entries(tmp_path):
    # Each of these names the planted folder, and none is fully qualified.
    planted = tmp_path / "planted"
    entries = {"relative": ("planted", planted), "dot": (".", tmp_path), "empty": ("", tmp_path)}
    if WINDOWS:
        # .NET Path.IsPathRooted accepts both of these forms.
        entries["drive_relative"] = (tmp_path.drive + "planted", planted)
        entries["rooted_without_drive"] = (str(planted)[len(planted.drive) :], planted)
    return entries


@pytest.mark.parametrize(
    "form", ["relative", "dot", "empty", "drive_relative", "rooted_without_drive"]
)
def test_git_is_not_taken_from_a_path_entry_that_is_not_fully_qualified(
    form, repository, marker, tmp_path, monkeypatch
):
    if form not in _entries(tmp_path):
        pytest.skip("A Windows path form")
    entry, folder = _entries(tmp_path)[form]
    ran = plant(marker, folder, "git")
    # Only the PATH entry can select the planted program here.
    monkeypatch.setenv("NoDefaultCurrentDirectoryInExePath", "1")
    monkeypatch.chdir(tmp_path)
    monkeypatch.setenv("PATH", entry + os.pathsep + os.environ["PATH"])

    assert _Git(repository).read("rev-parse", "--is-inside-work-tree").strip() == b"true"
    assert not ran.exists()


def test_git_on_a_path_entry_with_spaces_is_started(marker, tmp_path, monkeypatch):
    ran = plant(marker, tmp_path / "program files" / "git cmd", "git")
    monkeypatch.setenv("PATH", str(ran.parent))

    assert _Git(tmp_path).read("version") == b""
    assert ran.exists()


def test_draft_only_uses_the_system_default_for_absent_posix_path(
    repository, tmp_path, monkeypatch
):
    monkeypatch.setattr(os, "defpath", str(Path(shutil.which("git")).parent))
    monkeypatch.delenv("PATH")
    if WINDOWS:
        with pytest.raises(ValueError, match="^candidate_git_not_found: "):
            _Git(repository).read("rev-parse", "HEAD")
    else:
        assert draft(repository, tmp_path / "no-path" / "draft.json")
    for path in ("", "."):
        monkeypatch.setenv("PATH", path)
        with pytest.raises(ValueError, match="^candidate_git_not_found: "):
            _Git(repository).read("rev-parse", "HEAD")


def test_missing_git_is_reported_by_name(repository, tmp_path, monkeypatch):
    empty = tmp_path / "empty"
    empty.mkdir()
    monkeypatch.setenv("PATH", str(empty))

    with pytest.raises(ValueError, match="^candidate_git_not_found: "):
        _Git(repository).read("rev-parse", "HEAD")
    result = CliRunner().invoke(
        cli,
        [
            "--no-project-context",
            "verification-candidate",
            "draft",
            "--project",
            str(repository),
            "--selection",
            "working-tree",
        ],
    )
    assert result.exit_code == 1
    assert "candidate_git_not_found: Git was not found" in result.output


def _recorded_commands(monkeypatch):
    commands = []

    def run(command, **_options):
        commands.append(command)
        return subprocess.CompletedProcess(command, 1, "", "")

    monkeypatch.setattr(focus_nudge.subprocess, "run", run)
    return commands


def test_focus_helper_starts_windows_powershell_from_the_system_directory(tmp_path, monkeypatch):
    monkeypatch.setenv("SystemRoot", str(tmp_path / "Windows"))
    expected = os.path.join(
        str(tmp_path / "Windows"), "System32", "WindowsPowerShell", "v1.0", "powershell.exe"
    )
    commands = _recorded_commands(monkeypatch)

    focus_nudge._get_frontmost_app_windows()
    focus_nudge._find_unity_pid_by_project_path_windows(r"C:\Projects\Game")
    focus_nudge._focus_app_windows("Unity", window_handle=1)

    assert [command[0] for command in commands] == [expected] * 3


@windows_only
def test_focus_helper_does_not_run_powershell_planted_in_the_current_directory(
    marker, tmp_path, monkeypatch
):
    monkeypatch.delenv("NoDefaultCurrentDirectoryInExePath", raising=False)
    monkeypatch.chdir(tmp_path)
    ran = plant(marker, tmp_path, "powershell")

    focus_nudge._get_frontmost_app_windows()
    focus_nudge._find_unity_pid_by_project_path_windows(r"C:\Projects\Game")

    assert not ran.exists()


@windows_only
def test_focus_availability_does_not_depend_on_the_current_directory(marker, tmp_path, monkeypatch):
    assert focus_nudge._is_available() is True

    monkeypatch.delenv("NoDefaultCurrentDirectoryInExePath", raising=False)
    monkeypatch.chdir(tmp_path)
    plant(marker, tmp_path, "powershell")
    monkeypatch.setenv("SystemRoot", str(tmp_path / "no-windows"))
    monkeypatch.setenv("PATH", str(tmp_path / "no-windows"))

    assert focus_nudge._is_available() is False


# Programs that only a macOS or Linux desktop starts. execvp searches PATH there and does not
# add the current directory, so these names stay as they are.
POSIX_PROGRAMS = {"osascript", "ps", "xdotool"}
LAUNCHERS = {"run", "Popen", "check_output", "check_call", "call", "_run_process", "which"}
LAUNCHERS |= {"create_subprocess_exec", "create_subprocess_shell", "startfile", "system", "popen"}


def test_no_shipped_launch_names_a_program_that_windows_would_look_up():
    found = {}
    for path in sorted(SOURCE.rglob("*.py")):
        for node in ast.walk(ast.parse(path.read_text(encoding="utf-8"))):
            if not isinstance(node, ast.Call) or not node.args:
                continue
            owner, _, name = ast.unparse(node.func).rpartition(".")
            if name not in LAUNCHERS or owner not in ("", "subprocess", "shutil", "os", "asyncio"):
                continue
            program = node.args[0]
            if isinstance(program, (ast.List, ast.Tuple)) and program.elts:
                program = program.elts[0]
            if isinstance(program, ast.Constant) and isinstance(program.value, str):
                found.setdefault(program.value, set()).add(path.relative_to(SOURCE).as_posix())

    assert found == {name: {"utils/focus_nudge.py"} for name in POSIX_PROGRAMS}

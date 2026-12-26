"""Repository tools start Git and Windows PowerShell from a fully qualified location.

Windows CreateProcess searches the calling process's current directory before PATH unless
NoDefaultCurrentDirectoryInExePath is set there, so the folder a tool starts in could supply
git.exe or powershell.exe. A relative PATH entry has the same effect on every platform.
"""

import os
from pathlib import Path
import shutil
import subprocess
import sys

import pytest

_REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(_REPO_ROOT))
sys.path.insert(0, str(_REPO_ROOT / "tools"))
import mcp_source  # noqa: E402
import unity_windows_ci as windows  # noqa: E402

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
    root.mkdir()
    subprocess.run(["git", "-C", str(root), "init", "--quiet"], check=True, capture_output=True)
    return root


@windows_only
def test_source_switcher_does_not_run_git_planted_in_the_current_directory(
    repository, marker, tmp_path, monkeypatch
):
    monkeypatch.delenv("NoDefaultCurrentDirectoryInExePath", raising=False)
    monkeypatch.chdir(tmp_path)
    ran = plant(marker, tmp_path, "git")

    assert mcp_source.run_git(repository, "rev-parse", "--is-inside-work-tree") == "true"
    assert not ran.exists()


@pytest.mark.parametrize("entry", ["planted", "."])
def test_source_switcher_skips_a_relative_path_entry(
    entry, repository, marker, tmp_path, monkeypatch
):
    ran = plant(marker, tmp_path / entry, "git")
    # Only the PATH entry can select the planted program here.
    monkeypatch.setenv("NoDefaultCurrentDirectoryInExePath", "1")
    monkeypatch.chdir(tmp_path)
    monkeypatch.setenv("PATH", entry + os.pathsep + os.environ["PATH"])

    assert mcp_source.run_git(repository, "rev-parse", "--is-inside-work-tree") == "true"
    assert not ran.exists()


def test_source_switcher_starts_git_on_a_path_entry_with_spaces(marker, tmp_path, monkeypatch):
    ran = plant(marker, tmp_path / "program files" / "git cmd", "git")
    monkeypatch.setenv("PATH", str(ran.parent))

    assert mcp_source.run_git(tmp_path, "version") == ""
    assert ran.exists()


def test_source_switcher_defaults_only_an_absent_posix_path(repository, monkeypatch):
    monkeypatch.setattr(os, "defpath", str(Path(shutil.which("git")).parent))
    monkeypatch.delenv("PATH")
    if WINDOWS:
        with pytest.raises(FileNotFoundError, match="Git was not found"):
            mcp_source.run_git(repository, "rev-parse", "--is-inside-work-tree")
    else:
        assert mcp_source.run_git(repository, "rev-parse", "--is-inside-work-tree") == "true"
    for path in ("", "."):
        monkeypatch.setenv("PATH", path)
        with pytest.raises(FileNotFoundError, match="Git was not found"):
            mcp_source.run_git(repository, "rev-parse", "--is-inside-work-tree")


def test_source_switcher_names_a_missing_git(repository, tmp_path, monkeypatch):
    empty = tmp_path / "empty"
    empty.mkdir()
    monkeypatch.setenv("PATH", str(empty))

    # An OSError, as before: the callers that tolerate a missing Git catch that type.
    with pytest.raises(FileNotFoundError, match="Git was not found on a fully qualified PATH"):
        mcp_source.run_git(repository, "rev-parse", "HEAD")


@windows_only
def test_missing_installer_beside_a_planted_powershell_is_rejected(marker, tmp_path, monkeypatch):
    monkeypatch.delenv("NoDefaultCurrentDirectoryInExePath", raising=False)
    monkeypatch.chdir(tmp_path)
    ran = plant(marker, tmp_path, "powershell")

    # The planted program exits 0, which the caller would read as a valid publisher signature.
    with pytest.raises(ValueError, match="valid Unity publisher signature"):
        windows.verify_installer_signature(tmp_path / "missing-installer.exe")
    assert not ran.exists()

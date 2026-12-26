"""Unit tests for utils.log_paths.resolve_log_dir."""

from __future__ import annotations

import os
import ntpath
from pathlib import Path
import subprocess
import sys
from types import SimpleNamespace

import pytest

from utils.log_paths import resolve_log_dir


def test_server_log_stays_outside_launch_directory_with_relative_bases(tmp_path):
    cwd = tmp_path / "launch"
    cwd.mkdir()
    home = tmp_path / "home"
    home.mkdir()
    env = dict(
        os.environ,
        HOME=str(home),
        USERPROFILE=str(home),
        LOCALAPPDATA="relative",
        XDG_STATE_HOME="relative",
        DISABLE_TELEMETRY="true",
        PYTHONPATH=str(Path(__file__).resolve().parents[1] / "src"),
    )
    env.pop("UNITY_MCP_LOG_DIR", None)
    subprocess.run(
        [sys.executable, "-B", "-c", "import main; main.logger.error('setup-log-check')"],
        cwd=cwd,
        env=env,
        check=True,
        timeout=60,
    )
    assert not list(cwd.iterdir())
    logs = list(home.rglob("unity_mcp_server.log"))
    assert len(logs) == 1
    assert "setup-log-check" in logs[0].read_text(encoding="utf-8")


@pytest.mark.parametrize("platform", ["win32", "linux"])
@pytest.mark.parametrize("value", [None, "", "rel", "C:rel", r"\rel", "absolute"])
def test_os_bases_do_not_depend_on_launch_directory(monkeypatch, tmp_path, platform, value):
    from core import telemetry
    from services.reference_graph import service

    monkeypatch.chdir(tmp_path)
    home = tmp_path / "home"
    monkeypatch.setattr(Path, "home", lambda: home)
    monkeypatch.setattr(sys, "platform", platform)
    windows = platform == "win32"
    state = home / ("AppData/Local" if windows else ".local/state")
    data = home / ("AppData/Roaming" if windows else ".local/share")
    if value == "absolute":
        value = r"C:\data" if windows else "/var/data"
        state = data = Path(value)
    for name in ("UNITY_MCP_LOG_DIR", "UNITY_MCP_REFERENCE_GRAPH_DIR"):
        monkeypatch.delenv(name, raising=False)
    for name in ("LOCALAPPDATA", "APPDATA", "XDG_STATE_HOME", "XDG_DATA_HOME"):
        if value is None:
            monkeypatch.delenv(name, raising=False)
        else:
            monkeypatch.setenv(name, value)
    assert Path(resolve_log_dir()) == state / "UnityMCP/Logs"
    assert service.state_root() == state / "unity-mcp/reference-graphs"
    config = SimpleNamespace(enabled=False)
    assert telemetry.TelemetryConfig._get_data_directory(config) == data / "UnityMCP"
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_DIR", "relative")
    with pytest.raises(ValueError, match="absolute"):
        service.state_root()
    assert not list(tmp_path.iterdir())


@pytest.mark.parametrize("target", ["logs", "graph", "telemetry"])
@pytest.mark.parametrize("absolute", [False, True])
def test_macos_application_support_requires_absolute_home(monkeypatch, tmp_path, target, absolute):
    from core import telemetry
    from services.reference_graph import service

    monkeypatch.chdir(tmp_path)
    home = tmp_path / "home" if absolute else Path("home")
    monkeypatch.setattr(Path, "home", lambda: home)
    monkeypatch.setattr(sys, "platform", "darwin")
    monkeypatch.delenv("UNITY_MCP_LOG_DIR", raising=False)
    monkeypatch.delenv("UNITY_MCP_REFERENCE_GRAPH_DIR", raising=False)
    resolve, suffix = {
        "logs": (resolve_log_dir, "UnityMCP/Logs"),
        "graph": (service.state_root, "unity-mcp/reference-graphs"),
        "telemetry": (
            lambda: telemetry.TelemetryConfig._get_data_directory(SimpleNamespace(enabled=False)),
            "UnityMCP",
        ),
    }[target]
    if absolute:
        assert Path(resolve()) == home / "Library/Application Support" / suffix
    else:
        with pytest.raises(ValueError, match="OS home directory must be absolute"):
            resolve()
    assert not list(tmp_path.iterdir())


class TestEnvOverride:
    def test_override_wins_on_macos(self):
        path = resolve_log_dir(
            platform="darwin",
            env={"UNITY_MCP_LOG_DIR": "/tmp/custom-logs"},
        )
        assert path == "/tmp/custom-logs"

    def test_override_wins_on_windows(self):
        path = resolve_log_dir(
            platform="win32",
            env={"UNITY_MCP_LOG_DIR": "C:/tmp/custom-logs", "LOCALAPPDATA": r"C:\ignored"},
        )
        assert path == "C:/tmp/custom-logs"

    def test_override_wins_on_linux(self):
        path = resolve_log_dir(
            platform="linux",
            env={"UNITY_MCP_LOG_DIR": "/tmp/custom-logs", "XDG_STATE_HOME": "/ignored"},
        )
        assert path == "/tmp/custom-logs"

    def test_override_expands_user(self):
        path = resolve_log_dir(
            platform="linux",
            env={"UNITY_MCP_LOG_DIR": "~/my-logs"},
        )
        assert path == os.path.expanduser("~/my-logs")
        assert "~" not in path


def _norm(p: str) -> str:
    """Normalize for cross-host comparison: os.path.expanduser can leave
    mixed separators when a foreign platform is injected during testing."""
    return os.path.normpath(p)


class TestPlatformDefaults:
    def test_macos_uses_application_support(self):
        path = resolve_log_dir(platform="darwin", env={})
        assert _norm(path).endswith(_norm("Library/Application Support/UnityMCP/Logs"))
        assert "~" not in path

    def test_windows_uses_localappdata_env(self):
        path = resolve_log_dir(
            platform="win32",
            env={"LOCALAPPDATA": r"C:\Users\alice\AppData\Local"},
        )
        assert _norm(path) == _norm(
            os.path.join(r"C:\Users\alice\AppData\Local", "UnityMCP", "Logs")
        )

    def test_windows_falls_back_when_localappdata_missing(self):
        path = resolve_log_dir(platform="win32", env={})
        # Fallback expands ~/AppData/Local; assert shape, not the exact user home.
        assert _norm(path).endswith(_norm("AppData/Local/UnityMCP/Logs"))
        assert "~" not in path

    def test_linux_uses_xdg_state_home(self):
        path = resolve_log_dir(
            platform="linux",
            env={"XDG_STATE_HOME": "/home/alice/.local/state"},
        )
        assert _norm(path) == _norm(os.path.join("/home/alice/.local/state", "UnityMCP", "Logs"))

    def test_linux_falls_back_to_default_xdg_path(self):
        path = resolve_log_dir(platform="linux", env={})
        assert _norm(path).endswith(_norm(".local/state/UnityMCP/Logs"))
        assert "~" not in path

    @pytest.mark.parametrize("unix_like", ["freebsd", "openbsd", "sunos5"])
    def test_unknown_unix_variants_follow_linux_branch(self, unix_like):
        path = resolve_log_dir(
            platform=unix_like,
            env={"XDG_STATE_HOME": "/var/state"},
        )
        assert _norm(path) == _norm(os.path.join("/var/state", "UnityMCP", "Logs"))


class TestDefaults:
    def test_no_args_reads_live_environment(self, monkeypatch):
        """With no args, should read sys.platform and os.environ directly."""
        expected = os.path.abspath("/tmp/live-env-test")
        monkeypatch.setenv("UNITY_MCP_LOG_DIR", expected)
        assert resolve_log_dir() == expected


@pytest.mark.parametrize("override", ["logs", "../logs", "C:logs"])
def test_relative_override_rejected_independently_of_working_directory(
    tmp_path, monkeypatch, override
):
    first = tmp_path / "first"
    second = tmp_path / "second"
    first.mkdir()
    second.mkdir()
    for folder in (first, second):
        monkeypatch.chdir(folder)
        with pytest.raises(ValueError, match="absolute"):
            resolve_log_dir(env={"UNITY_MCP_LOG_DIR": override})
    assert list(first.iterdir()) == list(second.iterdir()) == []


@pytest.mark.parametrize("override", [r"\logs", "/logs"])
def test_windows_drive_relative_root_is_rejected_on_legacy_python(monkeypatch, override):
    # Python 3.11/3.12 treated a single Windows slash as absolute. Emulate that
    # documented runtime contract so current Python also exercises the regression.
    original = ntpath.isabs
    monkeypatch.setattr(
        ntpath,
        "isabs",
        lambda value: os.fspath(value).startswith(("/", "\\")) or original(value),
    )
    with pytest.raises(ValueError, match="absolute"):
        resolve_log_dir(platform="win32", env={"UNITY_MCP_LOG_DIR": override})


@pytest.mark.parametrize("override", [r"C:\logs", "C:/logs", r"\\server\share\logs"])
def test_windows_fully_qualified_override_remains_supported(override):
    assert resolve_log_dir(platform="win32", env={"UNITY_MCP_LOG_DIR": override}) == override

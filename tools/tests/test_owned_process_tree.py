"""Synthetic local process owners, no Editor or SDK required."""

import json
import os
from pathlib import Path
import subprocess
import sys
import time

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import local_harness as harness
from player_e2e_process import Invocation, execute
from run_managed_stripping_fixture import outcome


def running(pid):
    if os.name == "nt":
        import ctypes
        from ctypes import wintypes

        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel.OpenProcess.restype = wintypes.HANDLE
        kernel.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
        kernel.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
        kernel.CloseHandle.argtypes = [wintypes.HANDLE]
        handle = kernel.OpenProcess(0x100000, False, pid)
        if not handle:
            return False
        try:
            return kernel.WaitForSingleObject(handle, 0) == 0x102
        finally:
            kernel.CloseHandle(handle)
    try:
        status = Path(f"/proc/{pid}/stat")
        if status.exists() and status.read_text().split(") ", 1)[1].startswith("Z "):
            return False
        os.kill(pid, 0)
        return True
    except ProcessLookupError:
        return False


@pytest.mark.parametrize("owner", ["player", "stripping", "warmup", "resident"])
@pytest.mark.parametrize("exit_code", [0, 3])
@pytest.mark.parametrize("pipe", [False, True])
def test_early_exit_ends_only_owned_descendant(tmp_path, monkeypatch, owner, exit_code, pipe):
    base = getattr(sys, "_base_executable", sys.executable)
    pid_file = tmp_path / "child"
    code = (
        "import subprocess, pathlib, sys; "
        f"output = None if {pipe} else subprocess.DEVNULL; "
        "child = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(12)'], stdout=output, stderr=output); "
        f"pathlib.Path({str(pid_file)!r}).write_text(str(child.pid)); "
        f"sys.exit({exit_code})"
    )
    command = [base, "-c", code]
    if owner == "player":
        result = execute(Invocation(command, tmp_path, timeout=6))
        assert result["actual_exit_code"] == exit_code
        assert not result["output_capture_failed"]
        assert json.loads((tmp_path / "launch.json").read_bytes()) == result
    elif owner == "stripping":
        assert outcome(command, tmp_path, 6, "test") == exit_code
    else:
        launcher = harness.LocalLauncher(harness.build_arg_parser().parse_args([]))
        if owner == "warmup":
            monkeypatch.setattr(launcher, "warmup_argv", lambda *args: command)
            assert launcher.warmup(base, tmp_path, tmp_path / "log", 6) == exit_code
        else:
            monkeypatch.setattr(launcher, "resident_argv", lambda *args: command)
            handle = launcher.launch(base, tmp_path, tmp_path, tmp_path / "log", [])
            try:
                assert handle.proc.wait(timeout=6) == exit_code
            finally:
                launcher.teardown(handle)
    pid = int(pid_file.read_text())
    deadline = time.monotonic() + 2
    while running(pid) and time.monotonic() < deadline:
        time.sleep(0.01)
    assert not running(pid)


def test_capture_error_keeps_original_exit_code(tmp_path):
    (tmp_path / "process.log").write_bytes(b"preexisting")
    with pytest.raises(RuntimeError, match="output capture failed"):
        execute(Invocation([sys.executable, "-c", "raise SystemExit(3)"], tmp_path))
    record = json.loads((tmp_path / "launch.json").read_bytes())
    assert record["output_capture_failed"] and record["actual_exit_code"] == 3
    assert (tmp_path / "process.log").read_bytes() == b"preexisting"

"""Synthetic local process owners, no Editor or SDK required."""

import ctypes
import errno
import json
import os
from pathlib import Path
import subprocess
import sys
import time
from types import SimpleNamespace
from unittest.mock import Mock

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import local_harness as harness
import owned_process_tree as owner_module
from player_e2e_process import Invocation, execute
from run_managed_stripping_fixture import outcome


@pytest.fixture
def posix_tree(monkeypatch):
    child = Mock(pid=123, args=["launcher"], returncode=None)
    popen = Mock(return_value=child)
    monkeypatch.setattr(
        owner_module,
        "subprocess",
        SimpleNamespace(Popen=popen, TimeoutExpired=subprocess.TimeoutExpired),
    )
    posix = SimpleNamespace(name="posix", killpg=Mock(), WEXITED=1, WNOHANG=2, WNOWAIT=4)
    monkeypatch.setattr(owner_module, "os", posix)
    monkeypatch.setattr(owner_module, "signal", SimpleNamespace(SIGKILL=9))
    tree = owner_module.ProcessTree(child.args)
    popen.assert_called_once_with(child.args, start_new_session=True)
    return tree, posix


@pytest.mark.parametrize("observer", ["waitid", "kqueue", "exited_before_watch", "access_denied"])
def test_posix_poll_signals_group_before_reaping(monkeypatch, observer, posix_tree):
    tree, posix = posix_tree
    child = tree.process
    if observer == "waitid":
        posix.waitid = Mock(side_effect=[None, object()])
        posix.P_PID = 0
    else:
        # macOS has no os.waitid. A child can exit before the event is registered.
        running_queue, exited_queue = Mock(), Mock()
        running_queue.control.side_effect = [[], []]
        if observer == "exited_before_watch":
            exited_queue.control.side_effect = ProcessLookupError
        elif observer == "access_denied":
            exited_queue.control.side_effect = PermissionError
        else:
            exited_queue.control.side_effect = [[], [object()]]
        selector = Mock(KQ_FILTER_PROC=-5, KQ_NOTE_EXIT=0x80000000)
        selector.kqueue.side_effect = [running_queue, exited_queue]
        monkeypatch.setattr(owner_module, "select", selector, raising=False)

    def reap():
        posix.killpg.assert_called_once_with(child.pid, 9)
        child.returncode = 3
        return child.returncode

    child.poll.side_effect = reap
    with pytest.raises(subprocess.TimeoutExpired):
        tree.wait(timeout=0)
    posix.killpg.assert_not_called()
    child.poll.assert_not_called()

    if observer == "access_denied":
        with pytest.raises(PermissionError):
            tree.poll()
        child.poll.assert_not_called()
        posix.killpg.assert_not_called()
    else:
        assert tree.poll() == 3
    tree.stop()
    posix.killpg.assert_called_once_with(child.pid, 9)
    if observer == "waitid":
        posix.waitid.assert_called_with(posix.P_PID, child.pid, 7)
    else:
        selector.kevent.assert_called_with(child.pid, filter=-5, fflags=0x80000000)
        running_queue.control.assert_any_call([selector.kevent.return_value], 0, 0)
        running_queue.control.assert_called_with(None, 1, 0)
        running_queue.close.assert_called_once()
        exited_queue.close.assert_called_once()


@pytest.mark.parametrize("first", ["poll", "stop"])
@pytest.mark.parametrize("exit_code", [0, 3])
def test_darwin_eperm_keeps_lone_exited_leader_status(monkeypatch, posix_tree, first, exit_code):
    tree, posix = posix_tree
    monkeypatch.setattr(owner_module, "sys", SimpleNamespace(platform="darwin"))
    observed_exit = Mock(return_value=True)
    monkeypatch.setattr(owner_module, "_leader_exited", observed_exit)
    posix.killpg.side_effect = PermissionError(errno.EPERM, "no live group member")

    def list_members(pgid, pids, size):
        assert tree.returncode is None
        assert pgid == tree.pid and size == 2 * ctypes.sizeof(ctypes.c_int)
        pids[0] = pgid
        return 1

    def reap(**_kwargs):
        posix.killpg.assert_called_once_with(tree.pid, 9)
        library.proc_listpgrppids.assert_called_once()
        tree.process.returncode = exit_code
        return exit_code

    library = Mock()
    library.proc_listpgrppids.side_effect = list_members
    monkeypatch.setattr(ctypes, "CDLL", Mock(return_value=library))
    tree.process.poll.side_effect = tree.process.wait.side_effect = reap
    if first == "poll":
        assert tree.poll() == exit_code
    tree.stop()
    assert tree.wait(timeout=0) == exit_code
    observed_exit.assert_called_once_with(tree.pid)


@pytest.mark.parametrize("first", ["poll", "stop"])
@pytest.mark.parametrize(
    "case", ["descendant", "wrong_pid", "unknown", "unavailable", "linux", "eacces", "live"]
)
def test_group_permission_error_requires_proof(monkeypatch, posix_tree, first, case):
    tree, posix = posix_tree
    platform = "linux" if case == "linux" else "darwin"
    monkeypatch.setattr(owner_module, "sys", SimpleNamespace(platform=platform))
    monkeypatch.setattr(owner_module, "_leader_exited", Mock(return_value=case != "live"))
    error = PermissionError(errno.EACCES if case == "eacces" else errno.EPERM, "denied")
    posix.killpg.side_effect = error

    def list_members(pgid, pids, size):
        assert size == ctypes.sizeof(pids)
        pids[0] = pgid + 1 if case == "wrong_pid" else pgid
        pids[1] = pgid + 1
        return {"descendant": 2, "unknown": 0}.get(case, 1)

    library = Mock()
    library.proc_listpgrppids.side_effect = list_members
    loader = Mock(return_value=library, side_effect=OSError if case == "unavailable" else None)
    monkeypatch.setattr(ctypes, "CDLL", loader)
    if first == "poll" and case == "live":
        assert tree.poll() is None
        posix.killpg.assert_not_called()
    else:
        with pytest.raises(PermissionError) as caught:
            getattr(tree, first)()
        assert caught.value is error
    tree.process.poll.assert_not_called()
    tree.process.wait.assert_not_called()
    if case in {"linux", "eacces", "live"}:
        loader.assert_not_called()


@pytest.mark.parametrize("exit_code", [0, 3])
def test_lone_launcher_preserves_exit_status(tmp_path, exit_code):
    command = [sys.executable, "-c", f"raise SystemExit({exit_code})"]
    result = execute(Invocation(command, tmp_path, timeout=6))
    assert result["actual_exit_code"] == exit_code
    assert result["process_ended"] and not result["forced_termination"]
    assert json.loads((tmp_path / "launch.json").read_bytes()) == result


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
        status = Path(f"/proc/{pid}/stat").read_text()
    except FileNotFoundError:
        # The process may have exited, or procfs may be unavailable. Probe below.
        pass
    except ProcessLookupError:
        return False
    else:
        if status.rsplit(") ", 1)[1].startswith("Z "):
            return False
    try:
        os.kill(pid, 0)
        return True
    except ProcessLookupError:
        return False


@pytest.mark.parametrize("alive", [True, False])
def test_missing_proc_stat_rechecks_process_liveness(monkeypatch, alive):
    # A process can disappear between stat and open. Other POSIX systems have no procfs.
    status = Mock()
    status.exists.return_value = True
    status.read_text.side_effect = FileNotFoundError
    probe = Mock(side_effect=None if alive else ProcessLookupError)
    module = sys.modules[__name__]
    monkeypatch.setattr(module, "Path", Mock(return_value=status))
    monkeypatch.setattr(module, "os", SimpleNamespace(name="posix", kill=probe))
    assert running(123) is alive
    status.read_text.assert_called_once()
    probe.assert_called_once_with(123, 0)


def test_zombie_state_follows_the_full_process_name(monkeypatch):
    status = Mock()
    status.read_text.return_value = "123 (launcher) copy) Z 1 2 3"
    probe = Mock()
    module = sys.modules[__name__]
    monkeypatch.setattr(module, "Path", Mock(return_value=status))
    monkeypatch.setattr(module, "os", SimpleNamespace(name="posix", kill=probe))
    assert not running(123)
    probe.assert_not_called()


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

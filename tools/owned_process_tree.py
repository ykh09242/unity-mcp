"""Own a fresh process group or Job through the direct child's exit.

Do not reacquire an exited parent's PID. On POSIX, observe exit without
reaping the group leader. On Windows, attach the suspended child before its
first instruction and recheck Job membership on each open process handle.
"""

from contextlib import closing
import errno
import os
from pathlib import Path
import select
import signal
import subprocess
import sys
import threading
import time


class _WindowsJob:
    def __init__(self, process):
        import ctypes
        from ctypes import wintypes as w

        self.api = api = ctypes.WinDLL("kernel32", use_last_error=True)
        self.job = None
        handle = w.HANDLE
        pointer = ctypes.c_void_p
        dword = w.DWORD

        def bind(name, result, *args):
            function = getattr(api, name)
            function.argtypes = args
            function.restype = result

        bind("CreateJobObjectW", handle, pointer, w.LPCWSTR)
        bind("AssignProcessToJobObject", w.BOOL, handle, handle)
        bind("QueryInformationJobObject", w.BOOL, handle, dword, pointer, dword, pointer)
        bind("IsProcessInJob", w.BOOL, handle, handle, pointer)
        bind("QueryFullProcessImageNameW", w.BOOL, handle, dword, w.LPWSTR, pointer)
        bind("OpenProcess", handle, dword, w.BOOL, dword)
        bind("TerminateProcess", w.BOOL, handle, w.UINT)
        bind("WaitForSingleObject", dword, handle, dword)
        bind("CloseHandle", w.BOOL, handle)
        bind("CreateToolhelp32Snapshot", handle, dword, dword)
        bind("Thread32First", w.BOOL, handle, pointer)
        bind("Thread32Next", w.BOOL, handle, pointer)
        bind("OpenThread", handle, dword, w.BOOL, dword)
        bind("GetProcessIdOfThread", dword, handle)
        bind("ResumeThread", dword, handle)
        self.job = api.CreateJobObjectW(None, None)
        if not self.job:
            raise ctypes.WinError(ctypes.get_last_error())
        try:
            if not api.AssignProcessToJobObject(self.job, int(getattr(process, "_handle"))):
                raise ctypes.WinError(ctypes.get_last_error())
            self._resume(process.pid)
        except BaseException:
            api.CloseHandle(self.job)
            raise

    def _resume(self, pid):
        """Popen closes the primary thread handle. Reopen only our suspended thread."""
        import ctypes
        from ctypes import wintypes as w

        api = self.api
        snapshot = api.CreateToolhelp32Snapshot(4, 0)  # TH32CS_SNAPTHREAD
        if snapshot == ctypes.c_void_p(-1).value:
            raise ctypes.WinError(ctypes.get_last_error())
        try:
            # THREADENTRY32 is seven consecutive 32-bit fields.
            entry = (w.DWORD * 7)()
            entry[0] = ctypes.sizeof(entry)
            found = api.Thread32First(snapshot, entry)
            while found:
                if entry[3] == pid:
                    thread = api.OpenThread(
                        0x0802, False, entry[2]
                    )  # QUERY_LIMITED | SUSPEND_RESUME
                    if not thread:
                        raise ctypes.WinError(ctypes.get_last_error())
                    try:
                        if api.GetProcessIdOfThread(thread) != pid or api.ResumeThread(thread) != 1:
                            raise OSError("Could not resume the owned process thread")
                        return
                    finally:
                        api.CloseHandle(thread)
                entry[0] = ctypes.sizeof(entry)
                found = api.Thread32Next(snapshot, entry)
            raise OSError("Owned suspended thread not found")
        finally:
            api.CloseHandle(snapshot)

    def _members(self):
        import ctypes

        # JOBOBJECT_BASIC_PROCESS_ID_LIST starts with two DWORD counts.
        for count in (64, 1024, 16384):
            data = ctypes.create_string_buffer(8 + count * ctypes.sizeof(ctypes.c_size_t))
            if self.api.QueryInformationJobObject(self.job, 3, data, len(data), None):
                length = ctypes.c_uint32.from_buffer(data, 4).value
                return list((ctypes.c_size_t * length).from_buffer(data, 8))
            if ctypes.get_last_error() != 234:  # ERROR_MORE_DATA
                raise ctypes.WinError(ctypes.get_last_error())
        raise OSError("Owned Job member limit exceeded")

    def _stop_member(self, pid, deadline):
        import ctypes
        from ctypes import wintypes as w

        api = self.api
        handle = api.OpenProcess(0x101001, False, pid)  # SYNCHRONIZE | QUERY_LIMITED | TERMINATE
        if not handle:
            if ctypes.get_last_error() == 87:  # exited since enumeration
                return True
            raise ctypes.WinError(ctypes.get_last_error())
        try:
            member = w.BOOL()
            if not api.IsProcessInJob(handle, self.job, ctypes.byref(member)):
                raise ctypes.WinError(ctypes.get_last_error())
            if not member.value or api.WaitForSingleObject(handle, 0) == 0:
                return True
            size = w.DWORD(32768)
            image = ctypes.create_unicode_buffer(size.value)
            if not api.QueryFullProcessImageNameW(handle, 0, image, ctypes.byref(size)):
                error = ctypes.get_last_error()
                if (
                    api.WaitForSingleObject(
                        handle, min(100, max(0, int((deadline - time.monotonic()) * 1000)))
                    )
                    == 0
                ):
                    return True
                raise ctypes.WinError(error)
            if "licens" in Path(image.value).name.casefold():
                return False
            if not api.TerminateProcess(handle, 1) and ctypes.get_last_error() != 5:
                raise ctypes.WinError(ctypes.get_last_error())
            if (
                api.WaitForSingleObject(handle, max(0, int((deadline - time.monotonic()) * 1000)))
                != 0
            ):
                raise TimeoutError("Owned Job member did not exit")
            return True
        finally:
            api.CloseHandle(handle)

    def finish(self, timeout):
        if self.job is None:
            return
        deadline = time.monotonic() + timeout
        # Repeat after termination to catch descendants created during enumeration.
        while True:
            changed = False
            for pid in self._members():
                if time.monotonic() >= deadline:
                    raise TimeoutError("Owned Job cleanup expired")
                changed |= self._stop_member(pid, deadline)
            if not changed:
                self.api.CloseHandle(self.job)
                self.job = None
                return


def _leader_exited(pid: int) -> bool:
    """Observe the direct child without releasing its process group ID."""
    waitid = getattr(os, "waitid", None)
    if waitid is not None:
        flags = getattr(os, "WEXITED") | getattr(os, "WNOHANG") | getattr(os, "WNOWAIT")
        return waitid(getattr(os, "P_PID"), pid, flags) is not None

    # macOS lacks os.waitid. Register separately with no event slots so a child
    # that already exited reports ESRCH as an exception instead of an EV_ERROR.
    event = getattr(select, "kevent")(
        pid, filter=getattr(select, "KQ_FILTER_PROC"), fflags=getattr(select, "KQ_NOTE_EXIT")
    )
    with closing(getattr(select, "kqueue")()) as queue:
        try:
            queue.control([event], 0, 0)
        except ProcessLookupError:
            return True
        return bool(queue.control(None, 1, 0))


def _darwin_only_exited_leader(pid: int, leader_exited: bool) -> bool:
    """Prove the unreaped leader is the sole member before accepting Darwin EPERM."""
    try:
        if not leader_exited and not _leader_exited(pid):
            return False
        import ctypes

        # XNU killpg1 excludes zombies. proc_listpgrppids includes them and
        # returns a PID count. Two slots distinguish a lone leader from a
        # truncated group without inspecting or signalling individual PIDs.
        list_members = ctypes.CDLL("/usr/lib/libSystem.B.dylib").proc_listpgrppids
        list_members.argtypes = [ctypes.c_int, ctypes.c_void_p, ctypes.c_int]
        list_members.restype = ctypes.c_int
        members = (ctypes.c_int * 2)()
        count = list_members(pid, members, ctypes.sizeof(members))
        return count == 1 and members[0] == pid
    except (AttributeError, ImportError, OSError):
        return False


class ProcessTree:
    """The only wait/poll owner for a tree. The watchdog may race normal cleanup."""

    def __init__(self, command, **kwargs):
        self._lock = threading.Lock()
        if os.name == "nt":
            kwargs["creationflags"] = kwargs.get("creationflags", 0) | 4  # CREATE_SUSPENDED
        else:
            kwargs["start_new_session"] = True
        self.process = subprocess.Popen(command, **kwargs)
        self.job = None
        try:
            if os.name == "nt":
                self.job = _WindowsJob(self.process)
        except BaseException:
            self.process.kill()
            self.process.wait(timeout=10)
            for stream in (self.process.stdin, self.process.stdout, self.process.stderr):
                if stream:
                    stream.close()
            raise

    def __getattr__(self, name):
        return getattr(self.process, name)

    def _kill_group(self, *, leader_exited=False):
        if self.process.returncode is None:
            try:
                getattr(os, "killpg")(self.pid, getattr(signal, "SIGKILL"))
            except ProcessLookupError:
                pass
            except PermissionError as error:
                if (
                    sys.platform != "darwin"
                    or error.errno != errno.EPERM
                    or not _darwin_only_exited_leader(self.pid, leader_exited)
                ):
                    raise

    def poll(self):
        with self._lock:
            if self.job is None and self.process.returncode is None:
                if not _leader_exited(self.pid):
                    return None
                self._kill_group(leader_exited=True)
            return self.process.poll()

    def wait(self, timeout):
        if self.job is not None:
            return self.process.wait(timeout=timeout)
        deadline = time.monotonic() + timeout
        while (code := self.poll()) is None:
            if time.monotonic() >= deadline:
                raise subprocess.TimeoutExpired(self.process.args, timeout)
            time.sleep(0.01)
        return code

    def terminate(self):
        with self._lock:
            if self.job is not None:
                self.process.terminate()
            elif self.process.returncode is None:
                # Popen.terminate() can reap before the rest of the group is signalled.
                try:
                    os.kill(self.pid, signal.SIGTERM)
                except ProcessLookupError:
                    pass

    def stop(self, timeout=10):
        with self._lock:
            if self.job is not None:
                # Stop a running launcher via the original handle before enumerating
                # its descendants. A Windows venv redirector may exit with its child.
                if self.process.poll() is None:
                    self.process.kill()
                    self.process.wait(timeout=timeout)
                self.job.finish(timeout)
            else:
                self._kill_group()
            self.process.wait(timeout=timeout)

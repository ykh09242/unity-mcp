"""
Focus nudge utility for handling OS-level throttling of background Unity.

When Unity is unfocused, the OS (especially macOS App Nap) can heavily throttle
the process, causing PlayMode tests to stall. This utility temporarily brings
Unity to focus, allows it to process, then returns focus to the original app.
"""

from __future__ import annotations

import asyncio
from collections.abc import Callable
from contextvars import ContextVar
from threading import Event
import json
import logging
import ntpath
import os
import posixpath
import re
import platform
import shutil
import subprocess
import time
from dataclasses import dataclass

from core.config import config

logger = logging.getLogger(__name__)


def _parse_env_float(env_var: str, default: float) -> float:
    """Safely parse environment variable as float, logging warnings on failure."""
    value = os.environ.get(env_var)
    if value is None:
        return default
    try:
        parsed = float(value)
        if parsed <= 0:
            logger.warning(f"Invalid {env_var}={value!r}, using default {default}: must be > 0")
            return default
        return parsed
    except (ValueError, TypeError) as e:
        logger.warning(f"Invalid {env_var}={value!r}, using default {default}: {e}")
        return default


# Base interval between nudges (exponentially increases with consecutive nudges)
# Can be overridden via UNITY_MCP_NUDGE_BASE_INTERVAL_S environment variable
_BASE_NUDGE_INTERVAL_S = _parse_env_float("UNITY_MCP_NUDGE_BASE_INTERVAL_S", 1.0)

# Maximum interval between nudges (cap for exponential backoff)
# Can be overridden via UNITY_MCP_NUDGE_MAX_INTERVAL_S environment variable
_MAX_NUDGE_INTERVAL_S = _parse_env_float("UNITY_MCP_NUDGE_MAX_INTERVAL_S", 10.0)

# Default duration to keep Unity focused during a nudge
# Can be overridden via UNITY_MCP_NUDGE_DURATION_S environment variable
_DEFAULT_FOCUS_DURATION_S = _parse_env_float("UNITY_MCP_NUDGE_DURATION_S", 3.0)

_last_nudge_time: float = 0.0
_consecutive_nudges: int = 0
_last_progress_time: float = 0.0
_nudge_in_flight: bool = False


@dataclass
class _FrontmostAppInfo:
    """Info about the frontmost application for focus restore."""

    name: str
    bundle_id: str | None = None  # macOS only: bundle identifier for precise activation
    process_id: int | None = None
    window_handle: int | None = None  # Windows only: stable identity for focus restore
    input_tick: int | None = None  # Windows session activity before activation

    def __str__(self) -> str:
        return self.name


# The desktop lease belongs to the nudge, not to the waiting MCP request.
wait_deadline: ContextVar[float | None] = ContextVar("focus_wait_deadline", default=None)


@dataclass
class _Attempt:
    stop: Event
    original: _FrontmostAppInfo | None = None
    unity_pid: int | None = None
    target_window: str | None = None
    restoring: bool = False
    revoke_restore: Event | None = None


_attempt: ContextVar[_Attempt | None] = ContextVar("focus_attempt", default=None)


def _run_process(*args, **options):
    attempt = _attempt.get()
    if (
        attempt is not None
        and attempt.restoring
        and attempt.revoke_restore is not None
        and attempt.revoke_restore.is_set()
    ):
        raise TimeoutError("Focus restore retired")
    if attempt is not None and not attempt.restoring:
        deadline = wait_deadline.get()
        if attempt.stop.is_set() or (deadline is not None and deadline <= time.monotonic()):
            raise TimeoutError("Focus attempt retired")
        if deadline is not None:
            options["timeout"] = min(options["timeout"], max(0.001, deadline - time.monotonic()))
    return subprocess.run(*args, **options)


async def _desktop_call(function, *args):
    # A cancelled asyncio waiter cannot stop an active subprocess. Retain
    # exclusive desktop ownership until the real call settles before restore.
    worker = asyncio.create_task(asyncio.to_thread(function, *args))
    try:
        return await asyncio.shield(worker)
    except asyncio.CancelledError:
        _attempt.get().stop.set()
        while not worker.done():
            try:
                await asyncio.shield(worker)
            except asyncio.CancelledError:
                continue
            except Exception:
                break
        if not worker.cancelled():
            worker.exception()
        raise


def _is_disabled() -> bool:
    """Legacy recovery changes desktop state, so it requires explicit opt-in."""
    enabled_values = ("1", "true", "yes", "on")
    disable = os.environ.get("UNITY_MCP_DISABLE_FOCUS_NUDGE", "").strip().lower()
    enable = os.environ.get("UNITY_MCP_ENABLE_FOCUS_NUDGE", "").strip().lower()
    return disable in enabled_values or enable not in enabled_values


def _windows_powershell() -> str:
    # A bare name lets Windows start a powershell.exe in the server's current directory first.
    return os.path.join(
        os.environ.get("SystemRoot") or r"C:\Windows",
        "System32",
        "WindowsPowerShell",
        "v1.0",
        "powershell.exe",
    )


def _is_available() -> bool:
    """Check if focus nudging is available on this platform."""
    system = platform.system()
    if system == "Darwin":
        return shutil.which("osascript") is not None
    elif system == "Windows":
        return os.path.isfile(_windows_powershell())
    elif system == "Linux":
        return shutil.which("xdotool") is not None
    return False


def _get_current_nudge_interval() -> float:
    """
    Calculate current nudge interval using exponential backoff.

    Returns interval based on consecutive nudges without progress:
    - 0 nudges: base interval (1.0s)
    - 1 nudge: base * 2 (2.0s)
    - 2 nudges: base * 4 (4.0s)
    - 3+ nudges: base * 8 (8.0s, capped at max)
    """
    if _consecutive_nudges == 0:
        return _BASE_NUDGE_INTERVAL_S

    # Exponential backoff: interval = base * (2 ^ consecutive_nudges)
    interval = _BASE_NUDGE_INTERVAL_S * (2**_consecutive_nudges)
    return min(interval, _MAX_NUDGE_INTERVAL_S)


def _get_current_focus_duration() -> float:
    """
    Calculate current focus duration using exponential backoff.

    Base durations (3, 5, 8, 12 seconds) are scaled proportionally by the
    configured UNITY_MCP_NUDGE_DURATION_S relative to _DEFAULT_FOCUS_DURATION_S.
    For example, if UNITY_MCP_NUDGE_DURATION_S=6.0 (2x default), all durations
    are doubled: (6, 10, 16, 24 seconds).
    """
    # Base durations for each nudge level
    base_durations = [3.0, 5.0, 8.0, 12.0]
    base_duration = base_durations[min(_consecutive_nudges, len(base_durations) - 1)]

    # Scale by ratio of configured to default duration (if UNITY_MCP_NUDGE_DURATION_S is set)
    scale = 1.0
    if os.environ.get("UNITY_MCP_NUDGE_DURATION_S") is not None:
        configured_duration = _parse_env_float(
            "UNITY_MCP_NUDGE_DURATION_S", _DEFAULT_FOCUS_DURATION_S
        )
        if _DEFAULT_FOCUS_DURATION_S > 0:
            scale = configured_duration / _DEFAULT_FOCUS_DURATION_S
    duration = base_duration * scale
    if duration <= 0:
        return _DEFAULT_FOCUS_DURATION_S
    return duration


def reset_nudge_backoff() -> None:
    """
    Reset exponential backoff when progress is detected.

    Call this when test job makes progress to reset the nudge interval
    back to the base interval for quick response to future stalls.
    """
    global _consecutive_nudges, _last_progress_time
    _consecutive_nudges = 0
    _last_progress_time = time.monotonic()


def _get_frontmost_app_macos() -> _FrontmostAppInfo | None:
    """Get the name and bundle identifier of the frontmost application on macOS.

    Returns both process name and bundle ID so we can restore focus precisely.
    Using bundle ID avoids the Electron bug where `tell application "Electron"`
    launches a standalone Electron instance instead of returning to VS Code.
    """
    try:
        result = _run_process(
            [
                "osascript",
                "-e",
                'tell application "System Events"\n'
                "    set frontProc to first process whose frontmost is true\n"
                "    set procName to name of frontProc\n"
                '    set bundleID to ""\n'
                "    try\n"
                "        set bID to bundle identifier of frontProc\n"
                "        if bID is not missing value then set bundleID to bID\n"
                "    end try\n"
                '    return (unix id of frontProc as text) & "|" & procName & "|" & bundleID\n'
                "end tell",
            ],
            capture_output=True,
            text=True,
            timeout=5,
        )
        if result.returncode == 0:
            output = result.stdout.strip()
            pid, separator, descriptor = output.partition("|")
            if not separator or not pid.isascii() or not pid.isdigit() or int(pid) < 1:
                return None
            parts = descriptor.split("|", 1)
            name = parts[0]
            bundle_id: str | None = None
            if len(parts) > 1:
                raw_bundle_id = parts[1].strip()
                # Some processes report "missing value" as bundle ID; treat as absent
                if raw_bundle_id and raw_bundle_id.lower() != "missing value":
                    bundle_id = raw_bundle_id
            return _FrontmostAppInfo(name=name, bundle_id=bundle_id, process_id=int(pid))
    except Exception as e:
        logger.debug(f"Failed to get frontmost app: {e}")
    return None


def _find_unity_pid_by_project_path(project_path: str) -> int | None:
    """Require the Editor's project record as well as a matching process."""
    try:
        if not posixpath.isabs(project_path):
            return None
        project_path = project_path.rstrip("/")
        # ps flattens argv. A suffix such as " -Preview" can be part of
        # the directory name. Never infer the intended PID from ps alone.
        with open(posixpath.join(project_path, "Library", "EditorInstance.json"), "rb") as stream:
            payload = stream.read(16385)
        if len(payload) > 16384:
            return None
        record = json.loads(payload)
        expected = record.get("process_id") if isinstance(record, dict) else None
        if type(expected) is not int or expected <= 0:
            return None
        # Use ps to find Unity processes with -projectpath argument
        result = _run_process(
            ["ps", "aux"],
            capture_output=True,
            text=True,
            timeout=5,
        )
        if result.returncode != 0:
            return None

        matches = set()
        for line in result.stdout.splitlines():
            if "Unity.app/Contents/MacOS/Unity" not in line:
                continue
            args = re.split(r"(?:^|\s)-projectpath\s+", line, flags=re.I)
            if len(args) != 2 or not re.match(
                r'"?' + re.escape(project_path) + r'/?"?(?:\s+-[A-Za-z]|$)', args[1]
            ):
                continue
            parts = line.split(None, 2)
            if len(parts) >= 2 and parts[1].isdigit():
                matches.add(int(parts[1]))
        return expected if matches == {expected} else None
    except Exception as e:
        logger.debug(f"Failed to find Unity PID: {e}")
        return None


def _focus_app_macos(
    app_name: str,
    unity_project_path: str | None = None,
    bundle_id: str | None = None,
) -> bool:
    """Focus an application on macOS.

    For Unity, can target a specific instance by project path (multi-instance support).
    For other apps, prefers bundle_id activation to avoid the Electron bug where
    generic process names like "Electron" cause macOS to launch the wrong app.

    Args:
        app_name: Application name to focus ("Unity" or specific app name)
        unity_project_path: For Unity apps, the full project root path to match against
            -projectpath command line arg (e.g., "/path/to/project" NOT "/path/to/project/Assets")
        bundle_id: Bundle identifier for precise activation (e.g. "com.microsoft.VSCode").
            Preferred over app_name for non-Unity apps.
    """
    try:
        # For Unity, use PID-based activation for precise targeting
        if app_name == "Unity":
            if unity_project_path:
                # Find specific Unity instance by project path
                pid = _find_unity_pid_by_project_path(unity_project_path)
                if pid is None:
                    logger.warning(
                        f"Could not find Unity PID for project {unity_project_path}, falling back to any Unity"
                    )
                    return _focus_any_unity_macos()

                # Two-step activation for full Unity wake-up:
                # 1. Bring window to front
                # 2. Activate the application bundle (triggers full app activation like cmd+tab or clicking)
                script = f"""
tell application "System Events"
    set targetProc to first process whose unix id is {pid}
    set frontmost of targetProc to true

    -- Get bundle identifier to activate the app properly
    set bundleID to bundle identifier of targetProc
end tell

-- Activate using bundle identifier (ensures Unity wakes up and starts processing)
tell application id bundleID to activate
"""
                result = _run_process(
                    ["osascript", "-e", script],
                    capture_output=True,
                    text=True,
                    timeout=5,
                )
                if result.returncode != 0:
                    logger.debug(f"Failed to activate Unity PID {pid}: {result.stderr}")
                    return False
                logger.info(
                    f"Activated Unity instance with PID {pid} for project {unity_project_path}"
                )
                return True
            else:
                # No project path provided - activate any Unity process
                return _focus_any_unity_macos()
        else:
            # For non-Unity apps, prefer bundle_id to avoid the Electron bug:
            # VS Code's process name is "Electron", and `tell application "Electron"`
            # can launch a standalone Electron instance instead of returning to VS Code.
            if bundle_id:
                escaped_bundle_id = bundle_id.replace('"', '""')
                result = _run_process(
                    ["osascript", "-e", f'tell application id "{escaped_bundle_id}" to activate'],
                    capture_output=True,
                    text=True,
                    timeout=5,
                )
                if result.returncode == 0:
                    return True
                logger.debug(
                    "Bundle ID activation failed for %s, falling back to name: %s",
                    bundle_id,
                    result.stderr.strip() if result.stderr else "(no stderr)",
                )

            # Fallback to name-based activation
            escaped_app_name = app_name.replace('"', '""')
            result = _run_process(
                ["osascript", "-e", f'tell application "{escaped_app_name}" to activate'],
                capture_output=True,
                text=True,
                timeout=5,
            )
            return result.returncode == 0
    except Exception as e:
        logger.debug(f"Failed to focus app {app_name}: {e}")
    return False


def _focus_any_unity_macos() -> bool:
    """Focus any Unity process on macOS (fallback when no project path specified)."""
    try:
        script = """
tell application "System Events"
    set unityProc to first process whose name contains "Unity"
    set frontmost of unityProc to true
end tell
"""
        result = _run_process(
            ["osascript", "-e", script],
            capture_output=True,
            text=True,
            timeout=5,
        )
        if result.returncode != 0:
            logger.debug(f"Failed to activate Unity via System Events: {result.stderr}")
            return False
        return True
    except Exception as e:
        logger.debug(f"Failed to focus Unity: {e}")
        return False


# A foreground HWND can be the same again after a user switches away
# and back during a long hold. Compare the last input tick for equality
# inside each existing native operation, without polling or recording input.
_WINDOWS_INPUT_CLOCK = """
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput {
        public uint cbSize;
        public uint dwTime;
    }
    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInput info);
    public static uint LastInputTime() {
        var info = new LastInput();
        info.cbSize = (uint)Marshal.SizeOf(typeof(LastInput));
        if (!GetLastInputInfo(ref info)) throw new InvalidOperationException();
        return info.dwTime;
    }
"""


def _get_frontmost_app_windows() -> _FrontmostAppInfo | None:
    """Capture the foreground HWND and title without mixing native return values."""
    try:
        script = (
            """
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$ErrorActionPreference = 'Stop'
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class Win32 {
"""
            + _WINDOWS_INPUT_CLOCK
            + """
    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextW(IntPtr hWnd, System.Text.StringBuilder text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextLengthW(IntPtr hWnd);
}
"@
$inputTick = [Win32]::LastInputTime()
$hwnd = [Win32]::GetForegroundWindow()
if ($hwnd -eq [IntPtr]::Zero) { exit 1 }
$length = [Win32]::GetWindowTextLengthW($hwnd) + 1
$sb = New-Object System.Text.StringBuilder $length
[void][Win32]::GetWindowTextW($hwnd, $sb, $length)
@{ name = $sb.ToString(); window_handle = $hwnd.ToInt64(); input_tick = $inputTick } | ConvertTo-Json -Compress
"""
        )
        result = _run_process(
            [_windows_powershell(), "-NoProfile", "-NonInteractive", "-Command", script],
            capture_output=True,
            text=True,
            encoding="utf-8",
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            timeout=5,
        )
        if result.returncode == 0:
            info = json.loads(result.stdout)
            hwnd = info.get("window_handle")
            tick = info.get("input_tick")
            if type(hwnd) is int and hwnd > 0 and type(tick) is int and 0 <= tick <= 0xFFFFFFFF:
                return _FrontmostAppInfo(
                    name=str(info.get("name", "")), window_handle=hwnd, input_tick=tick
                )
    except Exception as e:
        logger.debug(f"Failed to get frontmost window: {e}")
    return None


def _find_unity_pid_by_project_path_windows(project_path: str) -> int | None:
    """Resolve one Unity.exe by its exact absolute -projectPath argument."""
    if not ntpath.isabs(project_path) or not ntpath.splitdrive(project_path)[0]:
        return None
    try:
        # Native tokenization distinguishes a real flag from text inside another
        # quoted argument and handles Windows quote/backslash escaping.
        script = """
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$ErrorActionPreference = 'Stop'
Add-Type @"
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
public class UnityCommandLine {
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int argc);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
    public static string[] Parse(string commandLine) {
        if (String.IsNullOrWhiteSpace(commandLine)) return new string[0];
        int count;
        IntPtr argv = CommandLineToArgvW(commandLine, out count);
        if (argv == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try {
            string[] args = new string[count];
            for (int i = 0; i < count; i++) {
                args[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size));
            }
            return args;
        } finally {
            LocalFree(argv);
        }
    }
}
"@
$processes = @(Get-CimInstance Win32_Process -Filter "Name = 'Unity.exe'" | ForEach-Object {
    [PSCustomObject]@{
        ProcessId = $_.ProcessId
        Arguments = [UnityCommandLine]::Parse($_.CommandLine)
    }
})
ConvertTo-Json -InputObject $processes -Depth 3 -Compress
"""
        result = _run_process(
            [_windows_powershell(), "-NoProfile", "-NonInteractive", "-Command", script],
            capture_output=True,
            text=True,
            encoding="utf-8",
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            timeout=5,
        )
        if result.returncode != 0 or not result.stdout.strip():
            return None
        processes = json.loads(result.stdout)
        if isinstance(processes, dict):
            processes = [processes]
        if not isinstance(processes, list):
            return None
        target = ntpath.normcase(ntpath.normpath(project_path))
        matches = set()
        for process in processes:
            arguments = process.get("Arguments")
            if not isinstance(arguments, list) or not all(
                isinstance(arg, str) for arg in arguments
            ):
                continue
            project_arguments = []
            for index, argument in enumerate(arguments[1:], start=1):
                if argument.lower() == "-projectpath":
                    project_arguments.append(
                        arguments[index + 1] if index + 1 < len(arguments) else ""
                    )
                elif argument.lower().startswith("-projectpath="):
                    project_arguments.append(argument.split("=", 1)[1])
            # Multiple flags are ambiguous even if they happen to agree.
            if len(project_arguments) != 1:
                continue
            candidate = project_arguments[0]
            if not candidate or ntpath.normcase(ntpath.normpath(candidate)) != target:
                continue
            pid = process.get("ProcessId")
            if isinstance(pid, int) and not isinstance(pid, bool) and pid > 0:
                matches.add(pid)
        return next(iter(matches)) if len(matches) == 1 else None
    except Exception as exc:
        logger.debug("Failed to resolve Windows Unity project: %s", exc)
        return None


def _focus_app_windows(
    window_title: str,
    unity_project_path: str | None = None,
    window_handle: int | None = None,
) -> bool:
    """Activate a saved HWND or the editor uniquely matching a project path."""
    try:
        attempt = _attempt.get()
        guard = ""
        if window_handle is not None:
            if (
                not isinstance(window_handle, int)
                or isinstance(window_handle, bool)
                or window_handle <= 0
            ):
                return False
            target_script = f"$targetHwnd = [IntPtr]{window_handle}"
            if attempt is not None:
                if not attempt.unity_pid:
                    return False
                # Do not undo a user's subsequent switch to a third window.
                guard = f"""
$owned = (Get-Process -Id {attempt.unity_pid} -ErrorAction Stop).MainWindowHandle
if ($owned -eq [IntPtr]::Zero -or [Win32]::GetForegroundWindow() -ne $owned) {{ exit 1 }}
"""
        elif window_title == "Unity" and unity_project_path:
            pid = _find_unity_pid_by_project_path_windows(unity_project_path)
            if pid is None:
                logger.debug(
                    "Skipping focus nudge: no unique Unity process for %s", unity_project_path
                )
                return False
            if attempt is not None:
                original = attempt.original.window_handle
                if not original:
                    return False
                guard = f"""
if ([Win32]::GetForegroundWindow() -ne [IntPtr]{original} -or $targetHwnd -eq [IntPtr]{original}) {{ exit 3 }}
"""
            target_script = (
                f"$targetHwnd = (Get-Process -Id {pid} -ErrorAction Stop).MainWindowHandle"
            )
        else:
            return False
        if attempt is not None:
            tick = attempt.original.input_tick if attempt.original else None
            if type(tick) is not int or not 0 <= tick <= 0xFFFFFFFF:
                return False
            guard += f"\nif ([Win32]::LastInputTime() -ne [uint32]{tick}) {{ exit 3 }}\n"
        script = (
            """
$ErrorActionPreference = 'Stop'
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class Win32 {
"""
            + _WINDOWS_INPUT_CLOCK
            + """
    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();
}
"@
"""
            + target_script
            + guard
            + """
if (-not [Win32]::IsWindow($targetHwnd)) { exit 3 }
$restored = [Win32]::IsIconic($targetHwnd)
if ($restored) {
    [void][Win32]::ShowWindow($targetHwnd, 9)
}
if (-not [Win32]::SetForegroundWindow($targetHwnd)) {
    if ($restored -and [Win32]::GetForegroundWindow() -eq $targetHwnd) { exit 4 }
    exit 3
}
if ([Win32]::GetForegroundWindow() -ne $targetHwnd) { exit 3 }
exit 0
"""
        )
        result = _run_process(
            [_windows_powershell(), "-NoProfile", "-NonInteractive", "-Command", script],
            capture_output=True,
            text=True,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            timeout=5,
        )
        if attempt is not None and window_handle is None and result.returncode in (0, 4):
            # ShowWindow can itself activate a minimized Editor. Without
            # observed activation there is no foreground transition to undo.
            attempt.unity_pid = pid
        return result.returncode == 0
    except Exception as e:
        logger.debug(f"Failed to focus window {window_title}: {e}")
    return False


def _get_frontmost_app_linux() -> _FrontmostAppInfo | None:
    """Get the window ID of the frontmost window on Linux."""
    try:
        result = _run_process(
            ["xdotool", "getactivewindow"],
            capture_output=True,
            text=True,
            timeout=5,
        )
        if result.returncode == 0 and re.fullmatch(r"[1-9][0-9]{0,9}", result.stdout.strip()):
            return _FrontmostAppInfo(name=result.stdout.strip())
    except Exception as e:
        logger.debug(f"Failed to get active window: {e}")
    return None


def _linux_window_matches_project(window_id: str, project: str) -> bool:
    """Check the window owner, never a title or an ambiguous project prefix."""
    result = _run_process(
        ["xdotool", "getwindowpid", window_id], capture_output=True, text=True, timeout=0.5
    )
    pid = result.stdout.strip()
    if result.returncode or not re.fullmatch(r"[1-9][0-9]{0,9}", pid):
        return False
    try:
        with open(f"/proc/{pid}/cmdline", "rb") as command:
            raw = command.read(65537)
    except OSError:
        return False
    if len(raw) > 65536 or not raw.endswith(b"\0"):
        return False
    argv = [os.fsdecode(value) for value in raw[:-1].split(b"\0")]
    if posixpath.basename(argv[0]) != "Unity" or not posixpath.isabs(project):
        return False
    flags = [i for i, value in enumerate(argv) if value.lower() == "-projectpath"]
    return (
        len(flags) == 1
        and flags[0] + 1 < len(argv)
        and posixpath.normpath(argv[flags[0] + 1]) == posixpath.normpath(project)
    )


def _focus_app_linux(window_id: str, unity_project_path: str | None = None) -> bool:
    """Focus only a uniquely identified editor or a previously observed window."""
    try:
        if window_id == "Unity":
            result = _run_process(
                ["xdotool", "search", "--onlyvisible", "--name", "Unity"],
                capture_output=True,
                text=True,
                timeout=5,
            )
            candidates = result.stdout.splitlines()
            if result.returncode or not 1 <= len(candidates) <= 8:
                return False
            if any(not re.fullmatch(r"[1-9][0-9]{0,9}", value) for value in candidates):
                return False
            if unity_project_path:
                candidates = [
                    value
                    for value in candidates
                    if _linux_window_matches_project(value, unity_project_path)
                ]
            if len(candidates) != 1:
                return False
            window_id = candidates[0]
        if not re.fullmatch(r"[1-9][0-9]{0,9}", window_id):
            return False

        attempt = _attempt.get()
        if attempt is not None:
            active = _get_frontmost_app_linux()
            expected = attempt.target_window if attempt.restoring else attempt.original.name
            if active is None or active.name != expected or active.name == window_id:
                return False
        result = _run_process(
            ["xdotool", "windowactivate", window_id],
            capture_output=True,
            text=True,
            timeout=5,
        )
        if result.returncode == 0 and attempt is not None and not attempt.restoring:
            attempt.target_window = window_id
        return result.returncode == 0
    except Exception as e:
        logger.debug(f"Failed to focus window {window_id}: {e}")
    return False


def _get_frontmost_app() -> _FrontmostAppInfo | None:
    """Get the frontmost application/window (platform-specific)."""
    system = platform.system()
    if system == "Darwin":
        return _get_frontmost_app_macos()
    elif system == "Windows":
        return _get_frontmost_app_windows()
    elif system == "Linux":
        return _get_frontmost_app_linux()
    return None


def _focus_app(
    app_info: _FrontmostAppInfo | str,
    unity_project_path: str | None = None,
) -> bool:
    """Focus an application/window (platform-specific).

    Args:
        app_info: Application info (name + optional bundle_id) or plain name string
        unity_project_path: For Unity apps on macOS/Windows, the full project root path for
            multi-instance support
    """
    if isinstance(app_info, str):
        app_info = _FrontmostAppInfo(name=app_info)

    system = platform.system()
    if system == "Darwin":
        attempt = _attempt.get()
        if attempt is not None:
            original = attempt.original.process_id
            if not original:
                return False
            if attempt.restoring:
                source, target = attempt.unity_pid, original
            else:
                if not unity_project_path:
                    return False
                source, target = original, _find_unity_pid_by_project_path(unity_project_path)
            if not target or not source or source == target:
                return False
            # Validate the exact process just before acting, including when
            # another Editor with the same display name is now foreground.
            script = (
                f'tell application "System Events"\n'
                f'if (unix id of first process whose frontmost is true) is not {source} then return "skipped"\n'
                f"set frontmost of first process whose unix id is {target} to true\n"
                'return "activated"\nend tell'
            )
            try:
                result = _run_process(
                    ["osascript", "-e", script], capture_output=True, text=True, timeout=5
                )
            except (OSError, subprocess.SubprocessError):
                return False
            if result.returncode != 0 or result.stdout.strip() != "activated":
                return False
            if not attempt.restoring:
                attempt.unity_pid = target
            return True
        return _focus_app_macos(app_info.name, unity_project_path, app_info.bundle_id)
    elif system == "Windows":
        return _focus_app_windows(app_info.name, unity_project_path, app_info.window_handle)
    elif system == "Linux":
        return _focus_app_linux(app_info.name, unity_project_path)
    return False


async def nudge_unity_focus(
    focus_duration_s: float | None = None,
    force: bool = False,
    unity_project_path: str | None = None,
    *,
    retired: Event | None = None,
    revoke_restore: Event | None = None,
    on_activated: Callable[[], None] | None = None,
) -> bool:
    """
    Temporarily focus Unity to allow it to process, then return focus.

    Uses exponential backoff for both interval and duration:
    - Interval: 1s, 2s, 4s, 8s, 10s (time between nudges)
    - Duration: 3s, 5s, 8s, 12s (how long Unity stays focused)
    Resets on progress.

    Args:
        focus_duration_s: How long to keep Unity focused (seconds).
            If None, uses exponential backoff (3s/5s/8s/12s based on consecutive nudges).
            Can be overridden with UNITY_MCP_NUDGE_DURATION_S env var.
        force: If True, ignore the minimum interval, but respect the disable setting
        unity_project_path: Full path to Unity project root for multi-instance support.
            e.g., "/Users/name/project" (NOT "/Users/name/project/Assets")
            Windows skips the nudge if the project cannot be uniquely resolved.

    Returns:
        True if nudge was performed, False if skipped or failed
    """
    if config.http_remote_hosted or _is_disabled():
        return False
    if focus_duration_s is None:
        # Use exponential backoff for focus duration
        focus_duration_s = _get_current_focus_duration()
    if focus_duration_s <= 0:
        focus_duration_s = _DEFAULT_FOCUS_DURATION_S
    global _last_nudge_time, _consecutive_nudges, _nudge_in_flight

    if _nudge_in_flight:
        return False

    if not _is_available():
        logger.debug("Focus nudging not available on this platform")
        return False

    # Rate limit nudges using exponential backoff
    now = time.monotonic()
    current_interval = 0.0 if force else _get_current_nudge_interval()
    if not force and (now - _last_nudge_time) < current_interval:
        logger.debug(
            f"Skipping nudge - too soon since last nudge (interval: {current_interval:.1f}s)"
        )
        return False

    # Pollers may overlap before the first activation wait updates the backoff.
    # Hold this guard through restoration so another nudge cannot save Unity as
    # its original window and bring it back after we restore the user's app.
    _nudge_in_flight = True
    original_app = None
    activation_attempted = False
    attempt = _Attempt(retired if retired is not None else Event(), revoke_restore=revoke_restore)
    token = _attempt.set(attempt)
    try:
        original_app = await _desktop_call(_get_frontmost_app)
        attempt.original = original_app
        if attempt.stop.is_set():
            return False
        if original_app is None:
            logger.debug("Could not determine frontmost app")
            return False

        if platform.system() != "Windows" and "Unity" in original_app.name:
            logger.debug("Unity already focused, no nudge needed")
            return False

        project_info = f" for {unity_project_path}" if unity_project_path else ""
        logger.info(
            f"Nudging Unity focus{project_info} (interval: {current_interval:.1f}s, consecutive: {_consecutive_nudges}, duration: {focus_duration_s:.1f}s, will return to {original_app})"
        )

        # ShowWindow can change focus even if the later activation check fails.
        # Restore after every attempt, including a subprocess failure or timeout.
        activation_attempted = True
        if not await _desktop_call(_focus_app, "Unity", unity_project_path):
            logger.warning(f"Failed to focus Unity{project_info}")
            return False

        # macOS activation is asynchronous; Windows verifies the target HWND itself.
        if platform.system() == "Windows" and on_activated is not None:
            on_activated()
        await asyncio.sleep(0.5)
        if platform.system() != "Windows":
            current_app = await _desktop_call(_get_frontmost_app)
            if current_app and (
                current_app.name != attempt.target_window
                if platform.system() == "Linux"
                else (
                    current_app.process_id != attempt.unity_pid
                    if attempt.unity_pid
                    else "Unity" not in current_app.name
                )
            ):
                # A later user switch back to Unity cannot revive this lease.
                activation_attempted = False
                logger.warning(f"Unity activation didn't complete - current app is {current_app}")
            elif current_app and on_activated is not None:
                on_activated()

        _last_nudge_time = now
        _consecutive_nudges += 1
        await asyncio.sleep(focus_duration_s)
    finally:
        try:
            if (
                activation_attempted
                and original_app is not None
                and not (revoke_restore is not None and revoke_restore.is_set())
            ):
                attempt.restoring = True
                if await _desktop_call(_focus_app, original_app):
                    logger.info(f"Returned focus to {original_app}")
                else:
                    logger.warning(f"Failed to return focus to {original_app}")
        finally:
            _attempt.reset(token)
            _nudge_in_flight = False

    return True


def should_nudge(
    status: str,
    editor_is_focused: bool,
    last_update_unix_ms: int | None,
    current_time_ms: int | None = None,
    stall_threshold_ms: int = 3_000,
) -> bool:
    """
    Determine if we should nudge Unity based on test job state.

    Works with exponential backoff in nudge_unity_focus():
    - First nudge happens after 3s of no progress
    - Subsequent nudges use exponential backoff (1s, 2s, 4s, 8s, 10s max)
    - Backoff resets when progress is detected (call reset_nudge_backoff())

    Args:
        status: Job status ("running", "succeeded", "failed")
        editor_is_focused: Whether Unity reports being focused
        last_update_unix_ms: Last time the job was updated (Unix ms)
        current_time_ms: Current time (Unix ms), or None to use current time
        stall_threshold_ms: How long without updates before considering it stalled
            (default 3s for quick stall detection with exponential backoff)

    Returns:
        True if conditions suggest a nudge would help
    """
    if _is_disabled():
        return False
    # Only nudge running jobs
    if status != "running":
        return False

    # Only nudge unfocused Unity
    if editor_is_focused:
        return False

    # Check if job appears stalled
    if last_update_unix_ms is None:
        return True  # No updates yet, might be stuck at start

    if current_time_ms is None:
        current_time_ms = int(time.time() * 1000)

    time_since_update_ms = current_time_ms - last_update_unix_ms
    return time_since_update_ms > stall_threshold_ms

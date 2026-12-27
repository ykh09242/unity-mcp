#!/usr/bin/env python3
"""Local headless test harness for MCP for Unity.

A single, stdlib-only, cross-platform Python orchestrator that, from one command,
boots a headless Hub-licensed Unity Editor, reuses the resident route-B stdio
bridge, runs up to three test legs (bridge smoke + Unity EditMode + Unity
PlayMode over the Unity Test Framework wire protocol), aggregates a JUnit report,
and tears down. The same entry point is callable from CI so
``.github/workflows/e2e-bridge.yml`` can collapse its boot/wait/discover/run-smoke
shell into one invocation.

Design: ``docs/superpowers/specs/2026-06-07-local-headless-test-harness-design.md``.

The pure (filesystem/Unity-free) helpers sit at the top of this module and are
importable + unit-testable without Unity. The reused server modules
(``transport.legacy.unity_connection`` / ``transport.legacy.port_discovery``)
are imported INSIDE the live functions (after prepending ``Server/src`` to
``sys.path``, mirroring ``Server/tests/e2e/bridge_smoke.py``), so importing this
module never requires ``Server/src`` on ``sys.path``. CI can explicitly set
``UNITY_MCP_BRIDGE_SERVER_MODE=installed`` to use the installed immutable server
without inserting the checkout source path in either process.

Exit-code contract:
    0  All blocking legs passed. PlayMode non-blocking failures still 0
       (surfaced in the report).
    1  A blocking leg failed = real regression (smoke returncode 1; OR EditMode
       status=="failed"; OR PlayMode failure under --strict-playmode).
    2  Bridge unreachable / setup failure (smoke returncode 2; OR editor
       PID/container died during wait with no license/compile signal; OR the
       overall watchdog timed out).
    3  Project does not compile (read_console compile probe OR compile_fatal
       log-grep).
    4  No Unity license / Hub seat (license_fatal log-grep after warm-up grace).
    5  Editor binary/version not found (discovery layer, before any boot; lists
       every searched path).

Run locally (against TestProjects/UnityMCPTests, default isolated tmp status dir)::

    python tools/local_harness.py --legs smoke,editmode,playmode \
        --project-path TestProjects/UnityMCPTests

    # Attach to an already-resident bridge instead of booting one:
    python tools/local_harness.py --reuse --legs smoke \
        --project-path TestProjects/UnityMCPTests

    # Point at an arbitrary consumer project with an explicit editor binary:
    python tools/local_harness.py --editor /path/to/Unity \
        --project-path ~/TestbedMCP --legs smoke,editmode

    # CI parity (DockerLauncher; license threaded as an opaque editor arg):
    python tools/local_harness.py --ci --no-warmup \
        --legs smoke,editmode,playmode \
        --project-path TestProjects/UnityMCPTests --status-dir .unity-mcp \
        --editor-arg -manualLicenseFile --editor-arg /root/.../Unity_lic.ulf
"""

from __future__ import annotations

import argparse
import glob
import json
import math
import os
import re
import shutil
import signal
import socket
import subprocess
import sys
import tempfile
import threading
import inspect
import runpy
from concurrent.futures import Future
import time
import uuid
import xml.etree.ElementTree as ET
from contextlib import contextmanager
from dataclasses import dataclass, field
from pathlib import Path, PurePath, PurePosixPath, PureWindowsPath
from typing import Any, Callable

if __package__:
    from tools.owned_process_tree import ProcessTree
else:
    from owned_process_tree import ProcessTree

# ---------------------------------------------------------------------------
# Repo geometry. This file lives at <repo>/tools/local_harness.py, so the repo
# root is parents[1] and Server/src is <repo>/Server/src. We compute these once
# but only mutate sys.path lazily inside the live functions (see _ensure_src_on_path).
# ---------------------------------------------------------------------------
_THIS = Path(__file__).resolve()
REPO_ROOT = _THIS.parents[1]
SERVER_SRC = REPO_ROOT / "Server" / "src"

DEFAULT_PROJECT_PATH = "TestProjects/UnityMCPTests"
BOOT_METHOD = "MCPForUnity.Editor.McpCiBoot.StartStdioForCi"

# Socket-release delay before any resident re-launch, matching StdioBridgeHost's
# own toWait.Wait(2000) for the #688/#692/#1173 Windows TcpListener leak fix.
SOCKET_RELEASE_MS = 2000

# License-fatal grace: tolerate transient Licensing chatter for this long after
# boot (matches claude-nl-suite.yml fatal_after = boot_start + 120 s).
LICENSE_GRACE_S = 120

# PlayMode init-timeout (ms). C# default is 15000; 120000 is only a docstring
# recommendation, so the harness passes it explicitly.
DEFAULT_PLAYMODE_INIT_TIMEOUT_MS = 120000


# ===========================================================================
# Dataclasses / exceptions (Unity-free)
# ===========================================================================
@dataclass
class EditorNotFound(Exception):
    """Raised when no Unity editor binary can be resolved.

    Carries the full list of absolute paths probed so main() can print a
    remediation hint and exit 5.
    """

    searched: list[str] = field(default_factory=list)

    def __str__(self) -> str:  # pragma: no cover - trivial
        return "No Unity editor binary found. Searched:\n  " + "\n  ".join(self.searched)


@dataclass
class EditorSpec:
    """A resolved editor binary plus the Unity version it satisfies."""

    binary: str
    version: str


@dataclass
class ReadyInfo:
    """Result of bridge discovery: the port, the instance id, and the status file."""

    port: int
    instance_id: str
    status_file: str


@dataclass
class JUnitCase:
    name: str
    time_s: float = 0.0
    failure: str | None = None
    skipped: bool = False
    error: str | None = None
    classname: str | None = None


@dataclass
class JUnitSuite:
    name: str
    cases: list[JUnitCase] = field(default_factory=list)


@dataclass
class LegOutcome:
    """The result of running one leg.

    status is one of: "pass", "fail", "skip", "error".
    blocking marks whether a failure here can raise the top-level exit code.
    exit_code carries a specific severity (1/2/3/4) a failing leg maps to.
    """

    name: str
    status: str
    blocking: bool
    detail: str = ""
    exit_code: int = 0
    junit_suite: JUnitSuite | None = None
    terminal_status: str | None = None


# ===========================================================================
# Pure helpers: version resolution
# ===========================================================================
def read_project_version(project_path: str | Path) -> str | None:
    """Parse <P>/ProjectSettings/ProjectVersion.txt for the m_EditorVersion line.

    Returns the trimmed token after the colon, or None if the file/line is
    absent or malformed (BOM, garbled). Tolerant: never raises.
    """
    try:
        pv = Path(project_path) / "ProjectSettings" / "ProjectVersion.txt"
        text = pv.read_text(encoding="utf-8-sig", errors="replace")
    except OSError:
        return None
    for raw in text.splitlines():
        line = raw.lstrip("﻿").strip()
        if line.startswith("m_EditorVersion:"):
            token = line.split(":", 1)[1].strip()
            return token or None
    return None


def read_default_version(versions_json: str | Path | None = None) -> str | None:
    """Read defaultVersion from tools/unity-versions.json. Tolerant: returns None
    rather than raising on a missing/garbled file."""
    path = Path(versions_json) if versions_json else (REPO_ROOT / "tools" / "unity-versions.json")
    try:
        data = json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    val = data.get("defaultVersion")
    return val if isinstance(val, str) and val else None


def resolve_version(
    project_path: str | Path, versions_json: str | Path | None = None
) -> str | None:
    """Version precedence: ProjectVersion.txt, else unity-versions.json defaultVersion."""
    return read_project_version(project_path) or read_default_version(versions_json)


def parse_version(version: str) -> tuple[int, int, int, str]:
    """Parse '6000.0.75f1' -> (6000, 0, 75, 'f1').

    Tolerant of partial versions; missing numeric parts default to 0 and a
    missing suffix to "". Used for comparison and nearest-patch selection.
    """
    m = re.match(r"^\s*(\d+)(?:\.(\d+))?(?:\.(\d+))?\s*([A-Za-z]\w*)?", version or "")
    if not m:
        return (0, 0, 0, "")
    major = int(m.group(1))
    minor = int(m.group(2)) if m.group(2) else 0
    patch = int(m.group(3)) if m.group(3) else 0
    suffix = m.group(4) or ""
    return (major, minor, patch, suffix)


# ===========================================================================
# Pure helpers: editor binary discovery
# ===========================================================================
def editor_relpath(platform: str | None = None) -> str:
    """Per-OS path of the Unity binary relative to a Hub/<version> directory."""
    plat = platform or sys.platform
    if plat == "darwin":
        return "Unity.app/Contents/MacOS/Unity"
    if plat.startswith("win"):
        return "Editor/Unity.exe"
    return "Editor/Unity"  # linux + everything else


def _pure_path(platform: str) -> type[PurePath]:
    """Path flavour for the *target* platform, not the host.

    Discovery is parameterised by platform so it can be unit-tested for every OS
    from any OS. `Path` would silently use the host's separator, which turns
    "/home/dev/Unity" into "\\home\\dev\\Unity" when the tests run on Windows.
    """
    return PureWindowsPath if platform.startswith("win") else PurePosixPath


def hub_roots(platform: str | None = None, environ: dict[str, str] | None = None) -> list[str]:
    """Per-OS Hub Editor install roots (the directory that holds <version>/ dirs).

    Mirrors check-unity-versions.{sh,ps1}. On Windows, both ProgramFiles roots
    are iterated.
    """
    plat = platform or sys.platform
    env = environ if environ is not None else os.environ
    home = env.get("HOME") or env.get("USERPROFILE") or str(Path.home())
    P = _pure_path(plat)
    if plat == "darwin":
        return ["/Applications/Unity/Hub/Editor"]
    if plat.startswith("win"):
        roots: list[str] = []
        for var in ("ProgramFiles", "ProgramFiles(x86)"):
            base = env.get(var)
            if base:
                roots.append(str(P(base) / "Unity" / "Hub" / "Editor"))
        if not roots:
            roots.append(r"C:\Program Files\Unity\Hub\Editor")
        return roots
    # linux + everything else
    return [str(P(home) / "Unity" / "Hub" / "Editor")]


def read_secondary_install_path(
    platform: str | None = None,
    environ: dict[str, str] | None = None,
    read_text: Callable[[str], str] | None = None,
) -> str | None:
    """Read Hub's secondaryInstallPath JSON-encoded string.

    macOS: ~/Library/Application Support/UnityHub/secondaryInstallPath.json
    Windows: %APPDATA%/UnityHub/secondaryInstallPath.json
    Linux: ~/.config/UnityHub/secondaryInstallPath.json

    Tolerates a missing file, "" or a non-string payload (returns None).
    """
    plat = platform or sys.platform
    env = environ if environ is not None else os.environ
    home = env.get("HOME") or env.get("USERPROFILE") or str(Path.home())
    P = _pure_path(plat)
    if plat == "darwin":
        cfg = P(home) / "Library" / "Application Support" / "UnityHub" / "secondaryInstallPath.json"
    elif plat.startswith("win"):
        appdata = env.get("APPDATA") or str(P(home) / "AppData" / "Roaming")
        cfg = P(appdata) / "UnityHub" / "secondaryInstallPath.json"
    else:
        xdg = env.get("XDG_CONFIG_HOME") or str(P(home) / ".config")
        cfg = P(xdg) / "UnityHub" / "secondaryInstallPath.json"

    reader = read_text or (lambda p: Path(p).read_text(encoding="utf-8"))
    try:
        raw = reader(str(cfg))
    except OSError:
        return None
    try:
        val = json.loads(raw)
    except ValueError:
        # The file may store a bare path string without JSON quoting.
        val = raw.strip()
    if isinstance(val, str) and val.strip():
        return val.strip()
    return None


def candidate_editor_paths(
    version: str,
    explicit_editor: str | None = None,
    platform: str | None = None,
    environ: dict[str, str] | None = None,
    read_text: Callable[[str], str] | None = None,
) -> list[str]:
    """Ordered candidate editor binary paths for a resolved version.

    Precedence:
      1. --editor (explicit_editor)
      2. $UNITY_EDITOR
      3. Per-OS Hub layout for <version>
      4. Hub secondaryInstallPath root, searched for <version>
    Nearest-patch fallback (precedence 5) is NOT enumerated here — it is handled
    by discover_editor(), which needs to inspect the filesystem.
    """
    plat = platform or sys.platform
    env = environ if environ is not None else os.environ
    relpath = editor_relpath(plat)
    P = _pure_path(plat)
    out: list[str] = []

    if explicit_editor:
        out.append(explicit_editor)

    env_editor = env.get("UNITY_EDITOR")
    if env_editor:
        out.append(env_editor)

    for root in hub_roots(plat, env):
        out.append(str(P(root) / version / relpath))

    sec = read_secondary_install_path(plat, env, read_text)
    if sec:
        out.append(str(P(sec) / version / relpath))

    return out


def _default_exists(path: str) -> bool:
    return os.path.exists(path)


def _default_is_exec(path: str) -> bool:
    # On Windows the +x bit is meaningless; existence is enough.
    if sys.platform.startswith("win"):
        return os.path.isfile(path)
    return os.path.isfile(path) and os.access(path, os.X_OK)


def discover_editor(
    version: str,
    explicit_editor: str | None = None,
    platform: str | None = None,
    environ: dict[str, str] | None = None,
    exists: Callable[[str], bool] | None = None,
    is_exec: Callable[[str], bool] | None = None,
    list_dir: Callable[[str], list[str]] | None = None,
    read_text: Callable[[str], str] | None = None,
) -> EditorSpec:
    """Resolve a Unity editor binary for the requested version.

    First existing + executable candidate wins (precedence 1-4 from
    candidate_editor_paths). If none match, fall back to the nearest patch
    *restricted to the same major.minor*: enumerate installed <version> dirs
    under every Hub/secondary root, keep only those whose (major, minor) equals
    the target's, pick the max by (patch, suffix). Never cross major.minor.

    Filesystem access is injectable (exists / is_exec / list_dir / read_text)
    so the whole function is hermetically unit-testable.

    Raises EditorNotFound(searched=[...]) carrying every absolute path probed.
    """
    plat = platform or sys.platform
    env = environ if environ is not None else os.environ
    _exists = exists or _default_exists
    _is_exec = is_exec or _default_is_exec
    _listdir = list_dir or (lambda d: os.listdir(d) if os.path.isdir(d) else [])
    relpath = editor_relpath(plat)
    searched: list[str] = []

    # Precedence 1-4: direct candidates.
    for cand in candidate_editor_paths(version, explicit_editor, plat, env, read_text):
        searched.append(cand)
        if _exists(cand) and _is_exec(cand):
            return EditorSpec(binary=cand, version=version)

    # Precedence 5: nearest-patch fallback, same major.minor only.
    target = parse_version(version)
    roots = list(hub_roots(plat, env))
    sec = read_secondary_install_path(plat, env, read_text)
    if sec:
        roots.append(sec)

    best: tuple[tuple[int, str], str, str] | None = None  # ((patch, suffix), binary, dir_version)
    for root in roots:
        try:
            entries = _listdir(root)
        except OSError:
            continue
        for name in entries:
            pv = parse_version(name)
            if (pv[0], pv[1]) != (target[0], target[1]):
                continue
            binary = str(_pure_path(plat)(root) / name / relpath)
            searched.append(binary)
            if not (_exists(binary) and _is_exec(binary)):
                continue
            key = (pv[2], pv[3])
            # The short-circuit excludes None; Pylint misses the loop assignment.
            if best is None or key > best[0]:  # pylint: disable=unsubscriptable-object
                best = (key, binary, name)

    if best is not None:
        return EditorSpec(binary=best[1], version=best[2])

    raise EditorNotFound(searched=searched)


# ===========================================================================
# Pure helpers: status-file discovery
# ===========================================================================
def newest_status_file(
    status_dir: str | Path,
    glob_fn: Callable[[str], list[str]] | None = None,
    mtime_fn: Callable[[str], float] | None = None,
) -> str | None:
    """Return the path to the newest unity-mcp-status-*.json under status_dir, or None."""
    pattern = str(Path(status_dir) / "unity-mcp-status-*.json")
    g = glob_fn or glob.glob
    files = list(g(pattern))
    if not files:
        return None
    m = mtime_fn or (lambda p: os.path.getmtime(p))
    try:
        return max(files, key=m)
    except OSError:
        # If stat races a deletion, fall back to lexical newest.
        return sorted(files)[-1]


def instance_id_from_status(status_file: str | Path, data: dict[str, Any] | None = None) -> str:
    """Derive the <name>@<hash> instance id from a status file path + payload.

    hash = the filename segment between 'unity-mcp-status-' and '.json'
    (= sha1(Application.dataPath)[:8]). Glob the newest file rather than
    recomputing the hash so the harness is robust to /Users vs /private/var
    symlink canonicalization. name = project root folder name, derived from the
    status payload's project_path (strip trailing /Assets) when available, else
    project_name, else "Unknown" — mirroring the C# project_name derivation.
    """
    fname = os.path.basename(str(status_file))
    h = fname
    if h.startswith("unity-mcp-status-"):
        h = h[len("unity-mcp-status-") :]
    if h.endswith(".json"):
        h = h[: -len(".json")]

    name = "Unknown"
    if data:
        project_path = data.get("project_path")
        if isinstance(project_path, str) and project_path:
            p = project_path.rstrip("/\\")
            if p.lower().endswith("assets"):
                p = p[:-6].rstrip("/\\")
            base = os.path.basename(p)
            if base:
                name = base
        if name == "Unknown":
            pn = data.get("project_name")
            if isinstance(pn, str) and pn:
                name = pn
    return f"{name}@{h}"


def port_from_status(data: dict[str, Any] | None) -> int | None:
    """Extract unity_port from a status payload, or None."""
    if not isinstance(data, dict):
        return None
    port = data.get("unity_port")
    return port if isinstance(port, int) else None


# ===========================================================================
# Pure helpers: log classification + redaction
# ===========================================================================
_LICENSE_RE = re.compile(
    r"No valid Unity"
    r"|License is not active"
    r"|cannot load ULF"
    r"|Signature element not found"
    r"|Token not found"
    r"|0 entitlement"
    r"|Entitlement.*(failed|denied)"
    r"|License (activation|return|renewal).*(failed|expired|denied)",
    re.IGNORECASE,
)
_COMPILE_RE = re.compile(
    r"error CS\d|Scripts have compiler errors|Compilation failed",
    re.IGNORECASE,
)
_READY_RE = re.compile(
    r"(Bridge|MCP(For)?Unity|AutoConnect).*(listening|ready|started|port|bound)",
    re.IGNORECASE,
)
_REDACT_RE = re.compile(
    r"(?im)^.*\b(?:e-?mail|serial|license|licensing|password|token|username)\b.*$"
)
_EMAIL_RE = re.compile(r"[^\s@]+@[^\s@]+\.[^\s@]+")
_CS_ERROR_RE = re.compile(r"error CS\d")


def redact(text: str) -> str:
    """Omit credential-related lines, including values separated from their labels."""
    return _EMAIL_RE.sub("[REDACTED]", _REDACT_RE.sub("[REDACTED]", text or ""))


def classify_log(text: str, license_grace_elapsed: bool = True) -> str:
    """Classify an editor log tail.

    Returns one of: "license_fatal", "compile_fatal", "ready_ok", "none".
    Order: license > compile > ready > none. The license gate is suppressed
    until license_grace_elapsed is True (the caller passes whether
    boot_start + LICENSE_GRACE_S has passed) to tolerate transient
    Licensing::... chatter during warm-up.
    """
    if not text:
        return "none"
    if license_grace_elapsed and _LICENSE_RE.search(text):
        return "license_fatal"
    if _COMPILE_RE.search(text):
        return "compile_fatal"
    if _READY_RE.search(text):
        return "ready_ok"
    return "none"


# ===========================================================================
# Pure helpers: bridge_smoke-shaped response handling (mirrors bridge_smoke.py)
# ===========================================================================
def _ok(resp: Any) -> bool:
    """True when Unity reports success, tolerant of both response shapes."""
    if not isinstance(resp, dict):
        return False
    return resp.get("success") is True or resp.get("status") == "success"


def _result(resp: Any) -> dict:
    """Extract the payload dict from either response shape."""
    if isinstance(resp, dict):
        inner = resp.get("result")
        if isinstance(inner, dict):
            return inner
        if isinstance(inner, str):
            return {"message": inner}
        return resp
    return {}


def _message(resp: Any) -> str:
    """Best-effort human-readable message from a response."""
    if not isinstance(resp, dict):
        return repr(resp)
    return (
        str(resp.get("message"))
        if resp.get("message")
        else str(resp.get("error"))
        if resp.get("error")
        else str(_result(resp).get("message"))
        if _result(resp).get("message")
        else ""
    )


def _dig(resp: Any, key: str) -> Any:
    """Return the first value found for ``key`` anywhere in a nested response.

    Tolerates the transport wrapping the C# payload under result/data so contract
    checks depend on the field, not the exact envelope shape.
    """
    stack: list[Any] = [resp]
    while stack:
        cur = stack.pop()
        if isinstance(cur, dict):
            if key in cur:
                return cur[key]
            stack.extend(cur.values())
        elif isinstance(cur, list):
            stack.extend(cur)
    return None


# ===========================================================================
# Pure helpers: JUnit merge + exit aggregation
# ===========================================================================
_INVALID_XML = re.compile(r"[^\t\n\r\x20-\uD7FF\uE000-\uFFFD\U00010000-\U0010FFFF]")


def _xml_text(value: str) -> str:
    return _INVALID_XML.sub("\ufffd", str(value))


def merge_junit(suites: list[JUnitSuite]) -> ET.ElementTree:
    """Merge JUnitSuites into a single <testsuites> ElementTree."""
    root = ET.Element("testsuites")
    total_tests = total_failures = total_skipped = total_errors = 0
    total_time = 0.0
    for suite in suites:
        if suite is None:
            continue
        s_failures = sum(1 for c in suite.cases if c.failure is not None)
        s_skipped = sum(1 for c in suite.cases if c.skipped)
        s_errors = sum(1 for c in suite.cases if c.error is not None)
        s_time = sum(c.time_s for c in suite.cases)
        total_tests += len(suite.cases)
        total_failures += s_failures
        total_skipped += s_skipped
        total_errors += s_errors
        total_time += s_time
        suite_el = ET.SubElement(
            root,
            "testsuite",
            {
                "name": _xml_text(suite.name),
                "tests": str(len(suite.cases)),
                "failures": str(s_failures),
                "skipped": str(s_skipped),
                "errors": str(s_errors),
                "time": f"{s_time:.3f}",
            },
        )
        for case in suite.cases:
            case_el = ET.SubElement(
                suite_el,
                "testcase",
                {
                    "name": _xml_text(case.name),
                    "classname": _xml_text(case.classname or suite.name),
                    "time": f"{case.time_s:.3f}",
                },
            )
            if case.skipped:
                ET.SubElement(case_el, "skipped")
            if case.failure is not None:
                message = _xml_text(case.failure)
                fail_el = ET.SubElement(case_el, "failure", {"message": message[:200]})
                fail_el.text = message
            if case.error is not None:
                message = _xml_text(case.error)
                error_el = ET.SubElement(case_el, "error", {"message": message[:200]})
                error_el.text = message
    root.set("tests", str(total_tests))
    root.set("failures", str(total_failures))
    root.set("skipped", str(total_skipped))
    root.set("errors", str(total_errors))
    root.set("time", f"{total_time:.3f}")
    return ET.ElementTree(root)


def aggregate_exit(outcomes: list[LegOutcome]) -> int:
    """Top-level exit code = max-severity by precedence 5 > 4 > 3 > 2 > 1 > 0.

    Setup/infra codes dominate test-result codes so CI can tell environment
    problems from regressions. A non-blocking leg (PlayMode without
    --strict-playmode) never raises the code above 0 on its own.
    """
    code = 0
    precedence = {5: 5, 4: 4, 3: 3, 2: 2, 1: 1, 0: 0}
    best_rank = -1
    for o in outcomes:
        if o.status not in ("fail", "error"):
            continue
        if not o.blocking:
            continue
        c = o.exit_code if o.exit_code else 1
        rank = precedence.get(c, 0)
        if rank > best_rank:
            best_rank = rank
            code = c
    return code


# ===========================================================================
# Argument parser (pure, importable, Unity-free)
# ===========================================================================
class CleanupUnconfirmed(RuntimeError):
    """The owned Editor's exit could not be confirmed."""


def positive_integer_seconds(value: str) -> int:
    seconds = int(value)
    if seconds <= 0:
        raise argparse.ArgumentTypeError("time budget must be positive")
    return seconds


def positive_seconds(value: str) -> float:
    """Parse a finite positive operator time budget."""
    seconds = float(value)
    if not math.isfinite(seconds) or seconds <= 0:
        raise argparse.ArgumentTypeError("time budget must be finite and positive")
    return seconds


def build_arg_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(
        prog="local_harness.py",
        description="Local headless test harness: boot Unity, run smoke/EditMode/PlayMode legs, aggregate, teardown.",
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    p.add_argument(
        "--legs",
        default="smoke,editmode,playmode",
        help="Comma list of legs to run (subset of smoke,editmode,playmode).",
    )
    p.add_argument(
        "--project-path",
        default=DEFAULT_PROJECT_PATH,
        help="Unity project to boot (repo-relative or absolute). Default: TestProjects/UnityMCPTests.",
    )
    p.add_argument("--editor", default=None, help="Explicit Unity binary (discovery precedence 1).")
    p.add_argument("--unity-version", default=None, help="Override the resolved Unity version.")
    p.add_argument(
        "--ci",
        action="store_true",
        help="Use DockerLauncher + repo .unity-mcp status dir; implies --no-warmup semantics.",
    )
    p.add_argument(
        "--status-dir",
        default=None,
        help="Fresh launches create an owned subdirectory under this parent; --reuse reads the exact directory. Default parent: system temp (local) / <workspace>/.unity-mcp (--ci).",
    )
    p.add_argument(
        "--reuse",
        action="store_true",
        help="Attach to an already-resident bridge via ~/.unity-mcp; owns_editor=False.",
    )
    p.add_argument(
        "--keep-alive",
        action="store_true",
        help="Leave the editor running after legs (no teardown of an owned editor).",
    )
    p.add_argument("--no-warmup", action="store_true", help="Skip the warm-up phase.")
    p.add_argument(
        "--strict-playmode",
        action="store_true",
        help="Promote a PlayMode failure to a blocking failure (exit 1).",
    )
    p.add_argument(
        "--native-editmode",
        action="store_true",
        help="Optional CI-parity native -runTests EditMode leg, serialized after resident teardown.",
    )
    p.add_argument(
        "--junit",
        default="reports/junit-e2e-bridge.xml",
        help="Smoke JUnit path. EditMode/PlayMode write reports/junit-editmode.xml / reports/junit-playmode.xml alongside.",
    )
    p.add_argument(
        "--reports", default=None, help="Reports directory. Default: dirname(--junit) or reports/."
    )
    p.add_argument(
        "--boot-timeout",
        type=positive_integer_seconds,
        default=900,
        help="Warm-up + resident-boot budget (s).",
    )
    p.add_argument(
        "--bridge-wait", type=positive_integer_seconds, default=600, help="Bridge-ready budget (s)."
    )
    p.add_argument(
        "--playmode-init-timeout",
        type=int,
        default=DEFAULT_PLAYMODE_INIT_TIMEOUT_MS,
        help="initTimeout (ms) passed verbatim to PlayMode run_tests.",
    )
    p.add_argument(
        "--overall-timeout",
        type=positive_integer_seconds,
        default=2400,
        help="Execution watchdog (s); on expiry attempt owned cleanup, then exit 2.",
    )
    p.add_argument(
        "--cleanup-timeout",
        type=positive_seconds,
        default=30.0,
        help="Independent hard cleanup budget (s), including force-kill/reap and diagnostics.",
    )
    p.add_argument("--max-retries", type=int, default=8, help="Reload retries per wire command.")
    p.add_argument("--retry-ms", type=int, default=250, help="Reload retry delay (ms).")
    p.add_argument(
        "--editor-arg",
        action="append",
        default=[],
        dest="editor_args",
        help="Opaque extra editor arg appended to the resident argv (repeatable).",
    )
    return p


# Task-prose aliases for the canonical pure helpers (design spec §13 uses
# discover_editor / resolve_version / classify_log / aggregate_exit; the harness
# task wording uses these descriptive names). Both are importable + Unity-free.
resolve_editor_binary = discover_editor
resolve_unity_version = resolve_version
classify_editor_log = classify_log
aggregate_exit_code = aggregate_exit


ALLOWED_LEGS = ("smoke", "editmode", "playmode")


def parse_legs(legs: str) -> list[str]:
    """Normalize the --legs CSV into an ordered, de-duplicated list.

    Lenient by design -- unknown values are dropped (see test_drops_unknown_legs).
    The CLI entry point (main) validates raw input against ALLOWED_LEGS and
    rejects unknown values before calling this; keep this a pure normalizer.
    """
    seen: set[str] = set()
    out: list[str] = []
    for part in (legs or "").split(","):
        leg = part.strip().lower()
        if leg and leg in ALLOWED_LEGS and leg not in seen:
            seen.add(leg)
            out.append(leg)
    return out


# ===========================================================================
# Launcher seam (local vs docker). Inlined here so the harness is a single,
# self-contained, runnable file. Arg-builders are pure string assemblers.
# ===========================================================================
@dataclass
class Handle:
    """A live editor handle. Exactly one of (proc, container) is meaningful."""

    proc: Any = None  # subprocess.Popen for LocalLauncher
    container: str | None = None  # container name for DockerLauncher
    log_path: str | None = None
    pid: int | None = None


class LocalLauncher:
    """Boots a native Hub editor via detached Popen; PID-based liveness."""

    def __init__(self, args: argparse.Namespace):
        self.args = args

    def resolve_editor(self, project_path: Path) -> EditorSpec:
        version = self.args.unity_version or resolve_version(project_path)
        if not version:
            raise EditorNotFound(searched=[])
        return discover_editor(version, explicit_editor=self.args.editor)

    @staticmethod
    def warmup_argv(editor: str, project_path: Path, log_path: Path) -> list[str]:
        return [
            editor,
            "-batchmode",
            "-nographics",
            "-quit",
            "-projectPath",
            str(project_path),
            "-logFile",
            str(log_path),
        ]

    @staticmethod
    def resident_argv(
        editor: str, project_path: Path, log_path: Path, extra_editor_args: list[str]
    ) -> list[str]:
        return [
            editor,
            "-batchmode",
            "-nographics",
            "-projectPath",
            str(project_path),
            "-logFile",
            str(log_path),
            *list(extra_editor_args or []),
            "-executeMethod",
            BOOT_METHOD,
        ]

    @staticmethod
    def resident_env(base_env: dict[str, str], status_dir: Path) -> dict[str, str]:
        env = dict(base_env)
        env["UNITY_MCP_ALLOW_BATCH"] = "1"
        env["UNITY_MCP_STATUS_DIR"] = str(status_dir)
        return env

    def warmup(self, editor: str, project_path: Path, log_path: Path, timeout_s: int) -> int:
        argv = self.warmup_argv(editor, project_path, log_path)
        proc = ProcessTree(argv)
        self.args._warmup_handle = Handle(proc=proc, log_path=str(log_path), pid=proc.pid)
        # Popen itself can return after the watchdog saw an empty acquisition.
        # Leave the handle published for the acquisition handoff and cleanup.
        expired = getattr(self.args, "_execution_expired", None)
        if expired is not None and expired.is_set():
            return -1
        try:
            result = proc.wait(timeout=timeout_s)
        except subprocess.TimeoutExpired:
            result = -1
        finally:
            proc.stop(timeout=self.args.cleanup_timeout / 2)
        self.args._warmup_handle = None
        return result

    def launch(
        self,
        editor: str,
        project_path: Path,
        status_dir: Path,
        log_path: Path,
        extra_editor_args: list[str],
    ) -> Handle:
        argv = self.resident_argv(editor, project_path, log_path, extra_editor_args)
        env = self.resident_env(os.environ, status_dir)
        kwargs: dict[str, Any] = {"env": env}
        if hasattr(os, "setsid"):
            kwargs["start_new_session"] = True
        elif sys.platform.startswith("win"):
            kwargs["creationflags"] = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
        proc = ProcessTree(argv, **kwargs)
        return Handle(proc=proc, log_path=str(log_path), pid=proc.pid)

    def is_alive(self, handle: Handle) -> bool:
        if handle.proc is not None:
            return handle.proc.poll() is None
        if handle.pid is None:
            return False
        try:
            os.kill(handle.pid, 0)
            return True
        except OSError:
            return False

    def tail_log(self, handle: Handle, n: int) -> str:
        if not handle.log_path:
            return ""
        try:
            with open(handle.log_path, "r", encoding="utf-8", errors="replace") as f:
                return "".join(f.readlines()[-n:])
        except OSError:
            return ""

    def fixup_permissions(self, status_dir: Path) -> None:
        return  # local: no-op

    def teardown(self, handle: Handle, grace_s: float = 10.0) -> None:
        proc = handle.proc
        pid = handle.pid
        if proc is not None:
            try:
                proc.terminate()
                try:
                    proc.wait(timeout=grace_s)
                except subprocess.TimeoutExpired:
                    pass
            finally:
                proc.stop(timeout=self.args.cleanup_timeout / 2)
            return
        try:
            if pid is not None:
                os.kill(pid, signal.SIGTERM)
                deadline = time.monotonic() + grace_s
                while time.monotonic() < deadline:
                    try:
                        os.kill(pid, 0)
                    except OSError:
                        return
                    time.sleep(0.2)
                try:
                    os.kill(pid, getattr(signal, "SIGKILL", signal.SIGTERM))
                except OSError:
                    pass
        except OSError:
            pass


def _run_docker(
    argv: list[str],
    *,
    timeout: float,
    capture_output: bool = False,
    check: bool = False,
    cleanup_timeout: float = 10.0,
) -> subprocess.CompletedProcess[str]:
    """Bound the owned Docker CLI's kill/reap without pipe-reader backpressure."""
    with tempfile.TemporaryFile() as stdout, tempfile.TemporaryFile() as stderr:
        proc = subprocess.Popen(
            argv,
            stdout=stdout if capture_output else subprocess.DEVNULL,
            stderr=stderr if capture_output else subprocess.DEVNULL,
        )
        try:
            returncode = proc.wait(timeout=timeout)
        except subprocess.TimeoutExpired:
            try:
                proc.kill()
            except ProcessLookupError:
                pass
            proc.wait(timeout=cleanup_timeout)
            raise
        stdout.seek(0)
        stderr.seek(0)
        result = subprocess.CompletedProcess(
            argv,
            returncode,
            stdout.read().decode("utf-8", errors="replace"),
            stderr.read().decode("utf-8", errors="replace"),
        )
        if check:
            result.check_returncode()
        return result


class DockerLauncher:
    """Launch an owned CI Editor container with shared license/cache mounts."""

    def __init__(self, args: argparse.Namespace):
        self.args = args
        self._owned_containers: dict[str, Path] = {}
        self.pending_handle: Handle | None = None

    def resolve_editor(self, project_path: Path) -> EditorSpec:
        # CI short-circuits to the fixed image entrypoint; never touches Hub.
        return EditorSpec(
            binary="/opt/unity/Editor/Unity", version=self.args.unity_version or "docker"
        )

    @staticmethod
    def docker_run_argv(
        image: str,
        workspace: Path,
        project_path: Path,
        status_dir: Path,
        log_path: str,
        extra_editor_args: list[str],
        container: str | None = None,
        runner_temp: str | None = None,
    ) -> list[str]:
        # When RUNNER_TEMP is present (GitHub Actions), mount the same license /
        # config / cache volumes the warm-up + activation steps populated so the
        # resident bridge container sees the staged ULF/EBL seat. Locally these
        # mounts are simply omitted.
        container = container or f"unity-mcp-{uuid.uuid4().hex}"
        license_mounts: list[str] = []
        if runner_temp:
            rt = str(runner_temp)
            license_mounts = [
                "-v",
                f"{rt}/unity-config:/root/.config/unity3d",
                "-v",
                f"{rt}/unity-local:/root/.local/share/unity3d",
                "-v",
                f"{rt}/unity-cache:/root/.cache/unity3d",
                "-v",
                f"{rt}/unity-machine-id:/etc/machine-id:ro",
            ]
        return [
            "docker",
            "run",
            "-d",
            "--name",
            container,
            "--label",
            f"com.ykh09242.unity-mcp.harness={container}",
            "--network",
            "host",
            "-e",
            "HOME=/root",
            "-e",
            "UNITY_MCP_ALLOW_BATCH=1",
            "-e",
            f"UNITY_MCP_STATUS_DIR={status_dir}",
            "-e",
            "UNITY_MCP_BIND_HOST=127.0.0.1",
            "-v",
            f"{workspace}:{workspace}",
            "-v",
            f"{status_dir}:{status_dir}",
            "-w",
            str(workspace),
            *license_mounts,
            image,
            "/opt/unity/Editor/Unity",
            "-batchmode",
            "-nographics",
            "-logFile",
            log_path,
            "-projectPath",
            str(project_path),
            *list(extra_editor_args or []),
            "-executeMethod",
            BOOT_METHOD,
        ]

    def warmup(self, editor: str, project_path: Path, log_path: Path, timeout_s: int) -> int:
        return 0  # no-op in CI (YAML already warmed up)

    def launch(
        self,
        editor: str,
        project_path: Path,
        status_dir: Path,
        log_path: Path,
        extra_editor_args: list[str],
    ) -> Handle:
        image = os.environ.get("UNITY_IMAGE", "")
        workspace = Path(os.environ.get("GITHUB_WORKSPACE", str(REPO_ROOT)))
        runner_temp = os.environ.get("RUNNER_TEMP")
        container_log = "/root/.config/unity3d/Editor.log"
        container_name = f"unity-mcp-{uuid.uuid4().hex}"
        argv = self.docker_run_argv(
            image,
            workspace,
            project_path,
            status_dir,
            container_log,
            extra_editor_args,
            container_name,
            runner_temp,
        )
        # A timed-out launch may have reached the daemon without returning an
        # ID. Retain its unique requested name as recovery evidence, but never
        # acquire removal authority until Docker returns the exact container ID.
        self.pending_handle = Handle(container=container_name, log_path=container_log)
        result = _run_docker(
            argv,
            check=True,
            capture_output=True,
            timeout=self.args.boot_timeout,
            cleanup_timeout=self.args.cleanup_timeout / 3,
        )
        container_id = result.stdout.strip()
        if not re.fullmatch(r"[0-9a-f]{64}", container_id):
            raise RuntimeError("Docker did not return the launched container ID")
        self._owned_containers[container_id] = status_dir.absolute()
        self.pending_handle = None
        return Handle(container=container_id, log_path=container_log)

    def is_alive(self, handle: Handle) -> bool:
        if handle.container not in self._owned_containers:
            return self.pending_handle is not None and handle is self.pending_handle
        # An ambiguous inspect cannot authorize cleanup.
        return self.resident_running(handle) is not False

    def resident_running(self, handle: Handle) -> bool | None:
        if handle.container not in self._owned_containers:
            return None
        try:
            out = _run_docker(
                ["docker", "inspect", "-f", "{{.State.Status}}", handle.container],
                timeout=min(10.0, self.args.cleanup_timeout / 3),
                cleanup_timeout=self.args.cleanup_timeout / 3,
                capture_output=True,
                check=False,
            )
            if out.returncode == 0:
                state = out.stdout.strip()
                if state == "running":
                    return True
                if state in ("exited", "dead"):
                    return False
        except (OSError, subprocess.TimeoutExpired):
            pass
        return None

    def tail_log(self, handle: Handle, n: int) -> str:
        container = handle.container
        if not container:
            return ""
        try:
            # Unity uses -logFile, so its diagnostics are not on Docker stdout.
            if handle.log_path:
                file_log = _run_docker(
                    ["docker", "exec", container, "tail", "-n", str(n), handle.log_path],
                    capture_output=True,
                    check=False,
                    timeout=10,
                )
                if file_log.returncode == 0:
                    return file_log.stdout or ""
            out = _run_docker(
                ["docker", "logs", "--tail", str(n), container],
                capture_output=True,
                check=False,
                timeout=10,
            )
            return (out.stdout or "") + (out.stderr or "")
        except (OSError, subprocess.TimeoutExpired):
            return ""

    def fixup_permissions(self, status_dir: Path) -> None:
        # Root in the Linux container can leave private status files unreadable
        # by the host runner. Transfer only this run's files to that host owner.
        owned = getattr(self.args, "_owned_status_dir", None)
        if owned is None or Path(owned).absolute() != status_dir.absolute():
            return
        if _has_linked_ancestor(status_dir):
            return
        owner_uid = getattr(os, "getuid", lambda: None)()
        owner_gid = getattr(os, "getgid", lambda: None)()
        if owner_uid is None or owner_gid is None:
            return
        container = next(
            (key for key, path in self._owned_containers.items() if path == status_dir.absolute()),
            None,
        )
        if container is None:
            return
        files = []
        for candidate in status_dir.iterdir():
            if (
                not (
                    candidate.name.startswith("unity-mcp-status-")
                    or candidate.name.startswith("unity-mcp-port")
                )
                or candidate.suffix != ".json"
            ):
                continue
            if (
                candidate.is_file()
                and not _has_linked_ancestor(candidate)
                and candidate.stat().st_uid != owner_uid
            ):
                files.append(str(candidate))
        if files:
            _run_docker(
                [
                    "docker",
                    "exec",
                    container,
                    "chown",
                    "--no-dereference",
                    f"{owner_uid}:{owner_gid}",
                    *files,
                ],
                timeout=self.args.boot_timeout,
                check=False,
            )

    def teardown(self, handle: Handle, grace_s: float = 10.0) -> None:
        if handle.container not in self._owned_containers:
            return
        result = _run_docker(
            ["docker", "rm", "-f", handle.container],
            timeout=min(grace_s, self.args.cleanup_timeout / 3),
            cleanup_timeout=self.args.cleanup_timeout / 3,
            check=False,
        )
        if result.returncode == 0:
            self._owned_containers.pop(handle.container, None)


def _has_linked_ancestor(path: Path) -> bool:
    for candidate in (path.absolute(), *path.absolute().parents):
        try:
            info = candidate.lstat()
            if candidate.is_symlink() or getattr(info, "st_file_attributes", 0) & 0x400:
                return True
        except FileNotFoundError:
            continue
        except OSError:
            return True
    return False


def make_launcher(args: argparse.Namespace):
    return DockerLauncher(args) if args.ci else LocalLauncher(args)


# ===========================================================================
# Live functions (Unity-touching; guarded under main()).
# ===========================================================================
def _ensure_src_on_path() -> None:
    """Use the checkout unless CI explicitly selects the installed archive server."""
    if os.environ.get("UNITY_MCP_BRIDGE_SERVER_MODE") == "installed":
        return
    src = str(SERVER_SRC)
    if SERVER_SRC.is_dir() and src not in sys.path:
        sys.path.insert(0, src)


def _read_status(status_file: str) -> dict[str, Any] | None:
    try:
        with open(status_file, "r", encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return None


def _tcp_probe(port: int, timeout: float = 0.5) -> bool:
    try:
        with socket.create_connection(("127.0.0.1", int(port)), timeout):
            return True
    except OSError:
        return False


def wait_for_ready(
    launcher,
    handle: Handle,
    status_dir: Path,
    bridge_wait_s: int,
    boot_start: float,
    deadline: float,
) -> ReadyInfo:
    """Poll status-file discovery + TCP probe up to bridge_wait_s.

    Liveness (launcher.is_alive) is the authoritative death signal: a slow-but-
    healthy cold boot may show zero discoverable instances for a while, which is
    tolerated. On editor death, classify the log tail -> raise SystemExit with
    the mapped exit code (4 license / 3 compile / else 2). On overall watchdog
    expiry -> SystemExit(2).
    """
    wait_deadline = time.monotonic() + bridge_wait_s
    while True:
        now = time.monotonic()
        if now > deadline:
            _redacted_tail(launcher, handle)
            raise SystemExit(2)
        if now > wait_deadline:
            print("::error:: bridge not ready before --bridge-wait deadline")
            _redacted_tail(launcher, handle)
            raise SystemExit(2)

        if not launcher.is_alive(handle):
            grace_elapsed = (now - boot_start) >= LICENSE_GRACE_S
            tail = launcher.tail_log(handle, 200)
            kind = classify_log(tail, license_grace_elapsed=grace_elapsed)
            print("::error:: editor process died during bridge wait")
            print(redact(tail))
            if kind == "license_fatal":
                raise SystemExit(4)
            if kind == "compile_fatal":
                raise SystemExit(3)
            raise SystemExit(2)

        launcher.fixup_permissions(status_dir)
        status_file = newest_status_file(status_dir)
        if status_file:
            data = _read_status(status_file)
            port = port_from_status(data)
            if port and _tcp_probe(port):
                instance_id = instance_id_from_status(status_file, data)
                return ReadyInfo(port=port, instance_id=instance_id, status_file=status_file)

        time.sleep(2)


def _redacted_tail(launcher, handle: Handle, n: int = 200) -> None:
    tail = launcher.tail_log(handle, n)
    if tail:
        print(redact(tail))


def preserve_editor_diagnostics(launcher, handle: Handle, reports_dir: Path, stage: str) -> None:
    """Keep a sanitized snapshot before a retry or teardown removes the Editor log."""
    tail = redact(launcher.tail_log(handle, 200))
    if not tail:
        return
    print(f"== Unity Editor diagnostics: {stage} ==", flush=True)
    print(tail, flush=True)
    try:
        reports_dir.mkdir(parents=True, exist_ok=True)
        (reports_dir / f"unity-editor-{stage}.log").write_text(tail, encoding="utf-8")
    except OSError:
        print("::warning::Unable to save the Unity Editor diagnostic snapshot.", flush=True)


def _console_entries(resp: Any) -> list[Any]:
    """Pull read_console log entries out of either envelope shape.

    Non-paging read_console returns the entries as a BARE LIST under "data"
    (ReadConsole.HandleCommand -> SuccessResponse(message, entries)); paging
    returns them under data.items. Either may sit under a top-level "result".
    """
    body = _dig(resp, "data")
    if isinstance(body, list):
        return body
    if isinstance(body, dict) and isinstance(body.get("items"), list):
        return body["items"]
    dug = _dig(resp, "items")
    if isinstance(dug, list):
        return dug
    raw = resp.get("result") if isinstance(resp, dict) else None
    if isinstance(raw, list):
        return raw
    return []


def compile_probe(instance_id: str, max_retries: int, retry_ms: int, send=None) -> bool:
    """Run a read-only read_console probe before any UTF leg.

    Returns True if the project compiles (no `error CS\\d`), False if a compile
    error is detected. Driving raw run_tests bypasses the Python preflight()
    that would otherwise hang on a non-compiling project, so this probe guards
    the UTF legs explicitly. ``send`` is an injection seam for tests; in
    production it defaults to the real bridge wire.
    """
    if send is None:
        _ensure_src_on_path()
        from transport.legacy.unity_connection import send_command_with_retry as send

    try:
        resp = send(
            "read_console",
            {"action": "get", "types": ["error"], "count": "200", "include_stacktrace": False},
            instance_id=instance_id,
            max_retries=max_retries,
            retry_ms=retry_ms,
            retry_on_reload=True,
        )
    except Exception:
        # A timed-out / errored probe is inconclusive; do not block the UTF legs.
        return True
    if not _ok(resp):
        # An errored probe is inconclusive; do not block on it.
        return True

    entries = _console_entries(resp)
    for e in entries:
        if isinstance(e, dict):
            msg = str(e.get("message") or "")
        elif isinstance(e, str):
            msg = e
        else:
            msg = ""
        if _CS_ERROR_RE.search(msg):
            return False
    return True


def _read_smoke_report(path: Path) -> JUnitSuite:
    """Read only this subprocess's bounded JUnit artifact, never an older report."""
    with path.open("rb") as stream:
        payload = stream.read(1024 * 1024 + 1)
    if len(payload) > 1024 * 1024:
        raise ValueError("smoke report exceeds 1 MiB")
    root = ET.fromstring(payload)
    suites = [root] if root.tag == "testsuite" else list(root.findall("testsuite"))
    if root.tag not in ("testsuite", "testsuites") or len(suites) != 1:
        raise ValueError("expected one smoke test suite")
    source = suites[0]
    suite = JUnitSuite(source.get("name") or "smoke")
    for row in source.findall("testcase"):
        name = row.get("name")
        duration = float(row.get("time", "0"))
        if not name or not math.isfinite(duration) or duration < 0:
            raise ValueError("invalid smoke test identity or duration")
        failure = row.find("failure")
        error = row.find("error")
        suite.cases.append(
            JUnitCase(
                name=name,
                time_s=duration,
                classname=row.get("classname"),
                failure=(failure.text or failure.get("message") or "assertion failed")
                if failure is not None
                else None,
                error=(error.text or error.get("message") or "test error")
                if error is not None
                else None,
                skipped=row.find("skipped") is not None,
            )
        )
    counts = {
        "tests": len(suite.cases),
        "failures": sum(case.failure is not None for case in suite.cases),
        "errors": sum(case.error is not None for case in suite.cases),
        "skipped": sum(case.skipped for case in suite.cases),
    }
    if not suite.cases or all(case.skipped for case in suite.cases):
        raise ValueError("smoke report contains no executed cases")
    for key, actual in counts.items():
        for element in (root, source):
            if element.get(key) is not None and int(element.get(key)) != actual:
                raise ValueError(f"smoke report {key} count does not match its cases")
    return suite


def run_smoke_leg(
    instance_id: str,
    junit_path: Path,
    max_retries: int,
    retry_ms: int,
    deadline: float | None = None,
    python_exe: str | None = None,
) -> LegOutcome:
    """Run a bounded smoke child and retain its fresh cases for both report outputs."""
    smoke = REPO_ROOT / "Server" / "tests" / "e2e" / "bridge_smoke.py"
    suite = None
    detail = ""
    rc = 2
    # A unique path prevents a failed child from appearing to pass via stale XML.
    with tempfile.TemporaryDirectory(prefix="unity-mcp-smoke-") as directory:
        report = Path(directory) / junit_path.name
        argv = [
            python_exe or sys.executable,
            str(smoke),
            "--instance",
            instance_id,
            "--junit",
            str(report),
            "--max-retries",
            str(max_retries),
            "--retry-ms",
            str(retry_ms),
        ]
        try:
            timeout = deadline - time.monotonic() if deadline is not None else None
            if timeout is not None and timeout <= 0:
                raise subprocess.TimeoutExpired(argv, 0)
            rc = subprocess.run(argv, check=False, timeout=timeout).returncode
            suite = _read_smoke_report(report)
        except subprocess.TimeoutExpired:
            detail = "bridge smoke timed out (overall budget)"
        except (OSError, ValueError, ET.ParseError) as error:
            detail = f"bridge smoke did not produce a valid report: {error}"
    if suite is not None and not detail:
        failed = any(case.failure is not None or case.error is not None for case in suite.cases)
        if rc == 0 and not failed:
            return LegOutcome("smoke", "pass", True, "bridge smoke passed", 0, suite)
        if rc == 1 and failed:
            return LegOutcome("smoke", "fail", True, "bridge smoke assertion regression", 1, suite)
        detail = f"bridge smoke exit {rc} does not confirm its reported result"
    if suite is None:
        suite = JUnitSuite("smoke")
    suite.cases.append(JUnitCase("smoke_report", error=detail))
    return LegOutcome("smoke", "error", True, detail, 2, suite)


def cleanup_ci_scene(args: argparse.Namespace, project_path: Path) -> None:
    """Remove only this run's named scene after its Editor is confirmed stopped."""
    scene = getattr(args, "_harness_scene", None)
    if not scene or Path(scene["project"]).absolute() != project_path.absolute():
        return
    if not re.fullmatch(r"Scene_[0-9a-f]{32}", scene["name"]):
        return
    directory = project_path / "Assets" / "__MCPHarness"
    if _has_linked_ancestor(directory):
        return
    target = directory / (scene["name"] + ".unity")
    for file in (target, Path(str(target) + ".meta")):
        if file.is_file() and not _has_linked_ancestor(file):
            file.unlink()
    if scene["directory_created"] and directory.is_dir() and not any(directory.iterdir()):
        directory.rmdir()
        meta = Path(str(directory) + ".meta")
        if scene["directory_meta_created"] and meta.is_file() and not _has_linked_ancestor(meta):
            meta.unlink()
    args._harness_scene = None


def prepare_ci_scene(args: argparse.Namespace, instance_id: str, *, send=None) -> bool:
    """Name the disposable CI scene before smoke can dirty it and block UTF's save task."""
    if not args.ci or args.reuse:
        return True
    if send is None:
        _ensure_src_on_path()
        from transport.legacy.unity_connection import send_command_with_retry as send
    project = Path(args.project_path)
    project = (REPO_ROOT / project).absolute() if not project.is_absolute() else project.absolute()
    directory = project / "Assets" / "__MCPHarness"
    if _has_linked_ancestor(directory):
        print("::error:: Linked CI scene destination refused.")
        return False
    if not getattr(args, "_harness_scene", None):
        name = f"Scene_{uuid.uuid4().hex}"
        target = directory / (name + ".unity")
        if target.exists() or Path(str(target) + ".meta").exists():
            return False
        args._harness_scene = {
            "project": str(project),
            "name": name,
            "directory_created": not directory.exists(),
            "directory_meta_created": not Path(str(directory) + ".meta").exists(),
        }
    scene = args._harness_scene
    if scene["project"] != str(project):
        return False
    try:
        response = send(
            "manage_scene",
            {"action": "save", "path": "Assets/__MCPHarness", "name": scene["name"]},
            instance_id=instance_id,
            max_retries=args.max_retries,
            retry_ms=args.retry_ms,
            retry_on_reload=True,
        )
        if _ok(response):
            return True
    except Exception:
        pass
    print("::error:: Could not save the disposable CI scene; UTF tests were not started.")
    return False


def _completed_probe_envelope(reply):
    return (
        isinstance(reply, dict)
        and reply.get("success", True) is True
        and reply.get("isError", False) is False
        and reply.get("status") in (None, "success")
        and reply.get("_mcp_status") in (None, "complete")
        and not reply.get("error")
    )


def _source_dispatch_failure(reply):
    """Check dispatch metadata still visible through the installed bridge."""
    uncertain = False
    for frame in (reply, _result(reply)):
        if not isinstance(frame, dict):
            continue
        for value in (frame, frame.get("data")):
            if not isinstance(value, dict):
                continue
            if (
                value.get("started") is False
                or value.get("execution") == "not_started"
                or value.get("dispatch") == "not_dispatched"
                or value.get("reason") == "command_not_dispatched"
            ):
                return "not_dispatched"
            # The legacy ledger's own outcome=unknown is valid on an unowned probe ID.
            if (
                value.get("dispatch") == "unknown"
                or value.get("reason") == "outcome_unknown"
                or (value.get("dispatch") == "dispatched" and value.get("outcome") == "unknown")
                or (
                    value.get("reason") == "response_payload_limit"
                    and value.get("execution") in ("completed", "unknown")
                    and value.get("retry_safe") is False
                )
                or (
                    value.get("execution") == "completed"
                    and value.get("native_resume_state") == "completed"
                )
            ):
                uncertain = True
    return "unknown" if uncertain else None


class _HarnessDispatchExpired(TimeoutError):
    """The bridge call never entered the transport."""


def _bounded_send(send, command, params, *, deadline, **kwargs):
    """Negotiate the immutable bridge signature before dispatch. Never replay a start."""
    signature = inspect.signature(send)
    if time.monotonic() >= deadline:
        raise _HarnessDispatchExpired("Harness dispatch deadline expired")
    if "deadline" in signature.parameters or any(
        p.kind == p.VAR_KEYWORD for p in signature.parameters.values()
    ):
        return send(command, params, deadline=deadline, **kwargs)

    # Older installed servers have no deadline parameter. Bound the outer wait
    # independently. Timeout leaves this one dispatch uncertain and never retries it.
    result = Future()

    def invoke():
        try:
            if time.monotonic() >= deadline:
                raise _HarnessDispatchExpired("Harness dispatch deadline expired")
            result.set_result(send(command, params, **kwargs))
        except BaseException as error:
            result.set_exception(error)

    threading.Thread(target=invoke, name="unity-bridge-legacy-send", daemon=True).start()
    return result.result(timeout=max(0, deadline - time.monotonic()))


def _utf_source(send, instance_id, max_retries, retry_ms, deadline):
    """Observe one Editor and, when necessary, request one import and one identified compile."""
    compile_id = uuid.uuid4().hex
    identity = None
    imports = 0
    observed_compile_id = None
    last_observed_reason = None
    editor_generation = None

    def same_editor(reply):
        # The standalone harness owns the status-file name@hash. Inspect every
        # supplied identity before unwrapping, including on older bridge installs.
        nonlocal editor_generation
        for layer in (reply, _result(reply)):
            if not isinstance(layer, dict):
                continue
            for value in (layer, layer.get("data")):
                if not isinstance(value, dict):
                    continue
                if "unity_instance" in value and value["unity_instance"] not in (
                    instance_id,
                    instance_id.rsplit("@", 1)[-1],
                ):
                    return False
                if "editor_target" not in value:
                    continue
                target = value["editor_target"]
                if not isinstance(target, dict) or target.get("instance") != instance_id:
                    return False
                generation = target.get("generation")
                if not isinstance(generation, str) or not re.fullmatch(r"[a-f0-9]{32}", generation):
                    return False
                if editor_generation is not None and editor_generation != generation:
                    return False
                editor_generation = generation
        return True

    def with_recovery(evidence):
        # Only this invocation can report its issued or uncertain request. The
        # observed ID comes separately from an identified Editor's evidence.
        result = {
            key: value
            for key, value in evidence.items()
            if key
            not in {
                "compile_id",
                "requested_compile_id",
                "unconfirmed_compile_id",
                "last_observed_reason",
            }
        }
        if observed_compile_id:
            result["compile_id"] = observed_compile_id
        if last_observed_reason and last_observed_reason != result.get("reason"):
            result["last_observed_reason"] = last_observed_reason
        if imports == 2:
            result["requested_compile_id"] = compile_id
        return result

    def unavailable(reason, *, compile_unconfirmed=False):
        result = with_recovery({"status": "unavailable", "reason": reason})
        if imports and compile_unconfirmed:
            result["unconfirmed_compile_id"] = compile_id
        return result

    while time.monotonic() < deadline:
        opts = dict(
            instance_id=instance_id,
            max_retries=max_retries,
            retry_ms=retry_ms,
            retry_on_reload=False,
            deadline=deadline,
        )
        try:
            reply = _bounded_send(
                send, "get_compile_job", {"compile_id": compile_id, "observe_source": True}, **opts
            )
        except Exception as error:
            if isinstance(error, TimeoutError) and time.monotonic() >= deadline:
                return unavailable("source_admission_deadline")
            return unavailable("source_observation_unavailable")
        if time.monotonic() >= deadline:
            return unavailable("source_admission_deadline")
        if hasattr(reply, "model_dump"):
            reply = reply.model_dump()
        if not same_editor(reply):
            return unavailable("editor_identity_changed")
        nested = reply.get("result") if isinstance(reply, dict) else None
        if (
            not _ok(reply)
            or _source_dispatch_failure(reply)
            or not _completed_probe_envelope(reply)
            or isinstance(nested, dict)
            and not _completed_probe_envelope(nested)
        ):
            return unavailable("test_job_capability_unavailable")
        if isinstance(nested, dict) and reply.get("status") == "success":
            reply = nested
        evidence = reply.get("source_freshness")
        if not isinstance(evidence, dict):
            legacy = reply.get("data", nested)
            if (
                evidence is None
                and isinstance(legacy, dict)
                and not legacy.get("error")
                and (
                    not legacy
                    or (
                        legacy.get("schema_version") == "unity-mcp/compile_job@1"
                        and legacy.get("compile_id") == compile_id
                        and legacy.get("state") == "finished"
                        and legacy.get("outcome") == "unknown"
                        and legacy.get("reason") == "result_unavailable"
                    )
                )
            ):
                return unavailable("editor_identity_changed") if identity or imports else None
            return unavailable("test_job_capability_unavailable")
        pair = (evidence.get("project_id"), evidence.get("session_id"))
        if identity is not None and identity != pair:
            return unavailable("editor_identity_changed")
        identified = all(isinstance(part, str) and part.strip() for part in pair)
        if identified:
            identity = pair
        status = evidence.get("status")
        reason = evidence.get("reason")
        terminal = status in ("observed_current", "compile_failed", "unavailable")
        if terminal:
            supported = evidence.get("test_job_identity", False)
            if type(supported) is not bool or (
                supported and not (isinstance(pair[1], str) and pair[1].strip())
            ):
                return unavailable("test_job_capability_unavailable")
        elif status not in ("pending", "changed", "incomplete"):
            return unavailable("test_job_capability_unavailable")
        if identified:
            if isinstance(reason, str) and reason:
                last_observed_reason = reason
            observed_id = evidence.get("compile_id")
            if isinstance(observed_id, str) and re.fullmatch(r"[a-f0-9]{32}", observed_id):
                observed_compile_id = observed_id
        if terminal:
            return with_recovery(evidence)
        if status == "pending" or (
            status == "incomplete" and reason == "compilation_started" and identified
        ):
            # The compilation invalidated this capture. Keep the same observation
            # request and check the next capture before considering an import.
            time.sleep(min(0.1, max(0, deadline - time.monotonic())))
            continue
        coverage = evidence.get("coverage") or {}
        if (
            imports >= 2
            or imports
            and not coverage.get("complete")
            or set(coverage.get("reasons", ()))
            & {"input_limit", "metadata_limit", "excluded_discovery_path"}
        ):
            return with_recovery(evidence)
        params = {
            "mode": "force",
            "scope": "scripts" if imports else "all",
            "compile": "request" if imports else "none",
            "wait_for_ready": False,
            "timeout_seconds": max(0.001, deadline - time.monotonic()),
        }
        if imports:
            params.update(force_recompile=True, compile_id=compile_id)
        if time.monotonic() >= deadline:
            return unavailable("source_admission_deadline")
        try:
            answer = _bounded_send(send, "refresh_unity", params, **{**opts, "max_retries": 0})
        except _HarnessDispatchExpired:
            return unavailable("source_admission_deadline")
        except Exception:
            return unavailable("refresh_outcome_unknown", compile_unconfirmed=True)
        if hasattr(answer, "model_dump"):
            answer = answer.model_dump()
        if not same_editor(answer):
            return unavailable("editor_identity_changed", compile_unconfirmed=True)
        inner = _result(answer)
        data = inner.get("data")
        data = data if isinstance(data, dict) else {}
        failure = _source_dispatch_failure(answer)
        if (
            failure
            or not _ok(answer)
            or not all(_completed_probe_envelope(v) for v in (answer, inner))
        ):
            compile_job = data.get("compilation")
            native_outcome_unknown = (
                isinstance(compile_job, dict)
                and compile_job.get("compile_id") == compile_id
                and compile_job.get("reason") == "compilation_trigger_outcome_unknown"
            )
            if failure != "not_dispatched" and (failure == "unknown" or native_outcome_unknown):
                return unavailable("refresh_outcome_unknown", compile_unconfirmed=True)
            return unavailable("refresh_not_confirmed")
        if (
            imports
            and data.get("compile_requested") is False
            and data.get("compilation_goal_satisfied") is not True
        ):
            return unavailable("refresh_not_confirmed")
        imports += 1
    return unavailable("source_admission_deadline")


def _start_utf(
    send,
    mode: str,
    instance_id: str,
    init_timeout_ms: int | None,
    max_retries: int,
    retry_ms: int,
    deadline: float | None = None,
) -> tuple[str | None, dict[str, Any] | Any]:
    """Issue run_tests; return (job_id, raw_start_response). Gates on result.success."""
    if deadline is None:
        deadline = time.monotonic() + 300
    params: dict[str, Any] = {"mode": mode, "includeFailedTests": True}
    if init_timeout_ms is not None:
        params["initTimeout"] = init_timeout_ms
    identity = None
    try:
        freshness = _utf_source(
            send,
            instance_id,
            max_retries,
            retry_ms,
            deadline,
        )
    except Exception as exc:
        return None, {"error": f"Test source observation unavailable: {exc}"}
    if isinstance(freshness, dict):
        if freshness.get("status") != "observed_current" or not freshness.get("source_token"):
            return None, {"error": "source_freshness_required", "source_freshness": freshness}
        params["source_token"] = freshness["source_token"]
        if freshness.get("test_job_identity") is True and freshness.get("session_id"):
            identity = f"{time.time_ns() // 1_000_000:012x}7{uuid.uuid4().hex[13:]}"
            params["mode"] = {
                "name": mode,
                "job_id": identity,
                "job_session": freshness["session_id"],
            }
    # Load the checkout's stdlib-only policy without importing an installed server.
    contract = runpy.run_path(str(SERVER_SRC / "services" / "test_selectors.py"))
    # tests_running back-off: a "tests already running" reply is an ErrorResponse
    # (success:false), so it must be detected BEFORE the _ok() gate, not after.
    for _ in range(5):
        if time.monotonic() >= deadline:
            return None, {"error": "test_start_deadline", "dispatch": "not_dispatched"}
        try:
            start = _bounded_send(
                send,
                "run_tests",
                params,
                instance_id=instance_id,
                max_retries=0,
                retry_ms=retry_ms,
                retry_on_reload=False,
                deadline=deadline,
            )
        except Exception as exc:
            return identity, {
                "error": "test_start_not_confirmed",
                "job_id": identity,
                "detail": str(exc),
            }
        if hasattr(start, "model_dump"):
            start = start.model_dump()
        start = contract["normalize_test_start_envelope"](start)
        envelope = start if isinstance(start, dict) else {}
        data = envelope.get("data")
        data = data if isinstance(data, dict) else {}
        err = envelope.get("error") or envelope.get("code")
        if err == "test_start_not_confirmed":
            # The first tuple element authorizes an automatic poll. Keep the
            # reserved job for manual inspection only, including in JUnit.
            recovery = contract["project_test_start"](start, identity, instance_id)
            if identity:
                recovery["message"] = (
                    f"Test start not confirmed. Inspect job {identity} on {instance_id}."
                )
            return None, recovery
        if contract["can_retry_busy_test_start"](envelope):
            back = data.get("retry_after_ms") or 1000
            if type(back) not in (float, int):
                return None, start
            time.sleep(max(0.0, min(float(back) / 1000.0, 5.0, deadline - time.monotonic())))
            continue
        if not _ok(start) or not _completed_probe_envelope(start):
            refused = contract["has_test_start_refusal"](envelope) or contract[
                "has_test_start_refusal"
            ](data)
            uncertain = (
                not isinstance(start, dict)
                or not start
                or data.get("reason") == "outcome_unknown"
                or data.get("dispatch") == "dispatched"
                and data.get("phase") == "result_delivery"
            ) or str(err).startswith("Failed to start test job:")
            if identity and uncertain and not refused:
                return identity, {
                    **(start if isinstance(start, dict) else {}),
                    "job_id": identity,
                    "next_read": {
                        "tool": "get_test_job",
                        "job_id": identity,
                        "unity_instance": instance_id,
                    },
                }
            return None, start
        data = start.get("data")
        job_id = (
            data.get("job_id") if isinstance(data, dict) and start.get("success") is True else None
        )
        if identity and job_id != identity:
            return None, contract["test_start_recovery"](identity, instance_id)
        if type(job_id) in (str, int) and str(job_id).strip():
            return str(job_id), start
        return None, start
    return None, {"error": "tests_running (exhausted)"}


def _poll_utf(
    send, job_id: str, instance_id: str, deadline: float, max_retries: int, retry_ms: int
) -> dict[str, Any] | Any:
    """Poll get_test_job until terminal status and native cleanup, or the deadline.

    A returned MCPResponse / reason=="reloading" / hint=="retry" is treated as
    non-terminal (keep polling). Returns the last response (terminal or a wedge
    marker dict when the deadline expires).
    """
    _ensure_src_on_path()
    # Load only the checkout's stdlib-only response rules as harness policy.
    # Never prepend checkout modules to an installed transport's import path.
    contract = runpy.run_path(str(SERVER_SRC / "services" / "test_selectors.py"))
    checked_test_job_observation = contract["checked_test_job_observation"]
    terminal_statuses = contract["TERMINAL_TEST_STATUSES"]

    while time.monotonic() < deadline:
        try:
            # Running jobs have no result payload. Request complete rows for the terminal
            # response so JUnit represents passes as well as failures and ignored tests.
            poll = _bounded_send(
                send,
                "get_test_job",
                {"job_id": job_id, "includeDetails": True},
                deadline=deadline,
                instance_id=instance_id,
                max_retries=max_retries,
                retry_ms=retry_ms,
                retry_on_reload=True,
            )
        except Exception:
            # Unity blocks its main thread while running tests, so get_test_job can
            # time out mid-run. That is NOT terminal -- keep polling until the editor
            # frees up or the deadline expires (rather than crashing the harness).
            time.sleep(min(2, max(0, deadline - time.monotonic())))
            continue
        if hasattr(poll, "model_dump"):
            poll = poll.model_dump()
        if not isinstance(poll, dict):
            time.sleep(min(2, max(0, deadline - time.monotonic())))
            continue
        inner = (
            _result(poll)
            if poll.get("status") == "success" and _completed_probe_envelope(poll)
            else poll
        )
        if inner.get("success") is False:
            data = inner.get("data")
            data = data if isinstance(data, dict) else {}
            if data.get("command", "get_test_job") == "get_test_job" and (
                contract["lost_test_job_read"](data)
                or data.get("reason") == "reloading"
                or inner.get("hint") == "retry"
                and data.get("reason") != "outcome_unknown"
            ):
                time.sleep(min(2, max(0, deadline - time.monotonic())))
                continue
        # A flat reply may carry supplementary UTF rows in result. They do
        # not replace the job payload or supply a second protocol envelope.
        nested = poll.get("result")
        wrapped = (
            inner is not poll
            or isinstance(nested, dict)
            and ("success" in nested or "data" in nested)
        )
        confirm = contract["confirmed_job_observation" if wrapped else "confirmed_test_dispatch"]
        if not _ok(poll) or not confirm(poll):
            return {
                "success": False,
                "error": "Test job observation was not confirmed.",
                "data": {"job_id": job_id},
            }
        checked = checked_test_job_observation(inner, job_id)
        if checked.get("success") is False:
            return checked
        data = checked["data"]
        control = data.get("native_control")
        if data.get("status") in terminal_statuses:
            if control is None or control.get("released") is True:
                return checked
            if control.get("ambiguous") or control.get("observation_lost"):
                return {
                    "success": False,
                    "error": "Native test cleanup requires inspection of the original Editor.",
                    "data": {"job_id": job_id},
                }
        time.sleep(min(2, max(0, deadline - time.monotonic())))
    return {"_wedge": True, "data": {"job_id": job_id}}


def _outcome_from_terminal(
    name: str, mode: str, terminal: dict[str, Any] | Any, blocking: bool
) -> LegOutcome:
    """Map a terminal get_test_job response into a LegOutcome + JUnit suite."""
    suite = JUnitSuite(name=name)
    if isinstance(terminal, dict) and terminal.get("success") is False:
        detail = terminal.get("error") or "Test job observation failed."
        suite.cases.append(JUnitCase(name=f"{mode}.observation", failure=detail))
        return LegOutcome(
            name, "fail", blocking=blocking, detail=detail, exit_code=1, junit_suite=suite
        )
    data = terminal.get("data", {}) if isinstance(terminal, dict) else {}
    data = data if isinstance(data, dict) else {}
    status = data.get("status")

    if isinstance(terminal, dict) and terminal.get("_wedge"):
        owned_job = data.get("job_id")
        recovery = f" (poll job {owned_job})" if owned_job else ""
        suite.cases.append(
            JUnitCase(name=f"{mode}.wedge", failure="no terminal status within budget" + recovery)
        )
        return LegOutcome(
            name,
            "fail",
            blocking=blocking,
            detail="wedge (no terminal status)" + recovery,
            exit_code=1,
            junit_suite=suite,
        )

    result = data.get("result")
    if status == "succeeded" or (status in ("failed", "inconclusive") and isinstance(result, dict)):
        summary = (result.get("summary") if isinstance(result, dict) else None) or {}

        def invalid_results(detail: str) -> LegOutcome:
            suite.cases.append(JUnitCase(name=f"{mode}.results", failure=detail))
            return LegOutcome(
                name, "fail", blocking=blocking, detail=detail, exit_code=1, junit_suite=suite
            )

        try:
            total = int(summary.get("total", 0) or 0)
            counts = {
                key: int(summary.get(key, 0) or 0)
                for key in ("passed", "failed", "skipped", "inconclusive")
            }
            if min(counts.values()) < 0 or total != sum(counts.values()):
                return invalid_results("inconsistent Unity test summary counts")
            rows = result.get("results") if isinstance(result, dict) else None
            if not isinstance(rows, list) or len(rows) != total:
                return invalid_results("Unity test result rows do not match the complete summary")
            recorded = dict.fromkeys(counts, 0)
            for r in rows:
                if not isinstance(r, dict):
                    return invalid_results("invalid Unity test result row")
                rname = str(r.get("fullName") or r.get("name") or f"{mode}.test")
                rtime = float(r.get("durationSeconds", 0.0) or 0.0)
                if not math.isfinite(rtime) or rtime < 0:
                    return invalid_results("invalid Unity test duration")
                # NUnit ResultState can include a label/site, e.g. Skipped:Ignored.
                state = str(r.get("state") or "").lower().split(":", 1)[0].split("(", 1)[0]
                if state in ("failed", "error"):
                    recorded["failed"] += 1
                    fmsg = str(r.get("message") or "") + "\n" + str(r.get("stackTrace") or "")
                    suite.cases.append(
                        JUnitCase(name=rname, time_s=rtime, failure=fmsg.strip() or "test failed")
                    )
                elif state in ("skipped", "ignored", "inconclusive"):
                    recorded["inconclusive" if state == "inconclusive" else "skipped"] += 1
                    suite.cases.append(JUnitCase(name=rname, time_s=rtime, skipped=True))
                elif state == "passed":
                    recorded["passed"] += 1
                    suite.cases.append(JUnitCase(name=rname, time_s=rtime))
                else:
                    return invalid_results(
                        f"unsupported Unity test state for {rname}: {state or '<missing>'}"
                    )
        except (AttributeError, TypeError, ValueError, OverflowError):
            return invalid_results("invalid Unity test summary or duration")

        if recorded != counts:
            return invalid_results("Unity test result states disagree with the summary counts")
        passed, failed = counts["passed"], counts["failed"]
        if failed > 0:
            return LegOutcome(
                name,
                "fail",
                blocking=blocking,
                detail=f"{failed}/{total} {mode} tests failed",
                exit_code=1,
                junit_suite=suite,
            )
        if status == "failed":
            return invalid_results(str(data.get("error") or "test job failed"))
        # Older Editors can report succeeded even when suite, progress or
        # cancellation evidence contradicts the captured passing leaves.
        progress = data.get("progress") or {}
        if not isinstance(progress, dict) or any(
            progress.get(field) is not None
            and (type(progress[field]) is not int or progress[field] != total)
            for field in ("completed", "total")
        ):
            return invalid_results("Unity test progress disagrees with the terminal count")
        if data.get("completion_kind") not in (None, "completed"):
            return invalid_results("Unity test execution did not complete")
        if progress.get("failures_so_far") or progress.get("failures_capped"):
            return invalid_results("Unity reported failure evidence missing from the final rows")
        state = str(summary.get("resultState") or "").lower().split(":", 1)[0].split("(", 1)[0]
        if state in ("failed", "error", "partial", "cancelled", "canceled"):
            return invalid_results("Unity suite did not complete successfully")
        if not counts["inconclusive"] and (status == "inconclusive" or state == "inconclusive"):
            return invalid_results(
                "Unity reported an inconclusive run without corresponding leaf results"
            )
        if counts["inconclusive"]:
            return LegOutcome(
                name,
                "fail",
                blocking=blocking,
                detail=f"{counts['inconclusive']}/{total} {mode} tests inconclusive",
                exit_code=1,
                junit_suite=suite,
            )
        if passed == 0:
            return invalid_results("Unity did not execute any passing tests")
        return LegOutcome(
            name,
            "pass",
            blocking=blocking,
            detail=f"{passed}/{total} {mode} tests passed",
            exit_code=0,
            junit_suite=suite,
        )

    # Initialization/runtime failures may have no result: surface error + capped failures.
    error = data.get("error") or (
        "test job cancelled" if status == "cancelled" else "test job failed"
    )
    progress = data.get("progress")
    failures = progress.get("failures_so_far", []) if isinstance(progress, dict) else []
    detail = str(error)
    fail_text = detail
    if isinstance(failures, list) and failures:
        for fr in failures:
            if isinstance(fr, dict):
                fail_text += (
                    "\n  - " + str(fr.get("full_name") or "") + ": " + str(fr.get("message") or "")
                )
    suite.cases.append(JUnitCase(name=f"{mode}.job", failure=fail_text))
    return LegOutcome(
        name,
        "fail",
        blocking=blocking,
        detail=detail,
        exit_code=1,
        junit_suite=suite,
        terminal_status=status,
    )


def run_utf_leg(
    mode: str,
    instance_id: str,
    blocking: bool,
    deadline: float,
    max_retries: int,
    retry_ms: int,
    init_timeout_ms: int | None = None,
) -> LegOutcome:
    """Drive one EditMode/PlayMode leg over the raw run_tests/get_test_job wire."""
    _ensure_src_on_path()
    from transport.legacy.unity_connection import send_command_with_retry as send

    name = "editmode" if mode == "EditMode" else "playmode"
    job_id, start = _start_utf(
        send, mode, instance_id, init_timeout_ms, max_retries, retry_ms, deadline
    )
    if job_id is None:
        detail = "run_tests start failed"
        message = _message(start) or detail
        freshness = start.get("source_freshness") if isinstance(start, dict) else None
        if isinstance(freshness, dict) and freshness.get("reason"):
            message += f" ({freshness['reason']})"
            for key in (
                "last_observed_reason",
                "compile_id",
                "requested_compile_id",
                "unconfirmed_compile_id",
            ):
                if value := freshness.get(key):
                    message += f" [{key}={value}]"
            detail = message
        suite = JUnitSuite(
            name=name,
            cases=[JUnitCase(name=f"{name}.start", failure=message)],
        )
        return LegOutcome(
            name,
            "fail",
            blocking=blocking,
            detail=detail,
            exit_code=1,
            junit_suite=suite,
        )
    terminal = _poll_utf(send, job_id, instance_id, deadline, max_retries, retry_ms)
    return _outcome_from_terminal(name, mode, terminal, blocking)


def _ensure_clean_editmode(
    send, instance_id: str, max_retries: int, retry_ms: int, deadline: float
) -> bool:
    """Wait for clean EditMode using the remaining overall monotonic budget."""
    end = deadline
    while time.monotonic() < end:
        try:
            resp = _bounded_send(
                send,
                "get_editor_state",
                {},
                deadline=deadline,
                instance_id=instance_id,
                max_retries=max_retries,
                retry_ms=retry_ms,
                retry_on_reload=True,
            )
        except Exception:
            # Editor busy/unresponsive; best-effort wait, treat as still settling.
            time.sleep(min(2, max(0, end - time.monotonic())))
            continue
        if hasattr(resp, "model_dump"):
            resp = resp.model_dump()
        inner = (
            _result(resp) if isinstance(resp, dict) and resp.get("status") == "success" else resp
        )
        data = (
            inner.get("data")
            if _ok(resp) and _completed_probe_envelope(resp) and _completed_probe_envelope(inner)
            else None
        )
        if isinstance(data, dict):
            activity = data.get("activity")
            editor = data.get("editor")
            play = editor.get("play_mode") if isinstance(editor, dict) else None
            tests = data.get("tests")
            if (
                isinstance(activity, dict)
                and activity.get("phase") == "idle"
                and isinstance(play, dict)
                and play.get("is_playing") is False
                and play.get("is_changing") is False
                and isinstance(tests, dict)
                and tests.get("is_running") is False
                and tests.get("native_control_unreleased", False) is False
            ):
                return time.monotonic() < end
        time.sleep(min(2, max(0, end - time.monotonic())))
    return False


def run_playmode_with_retry(
    instance_id: str,
    deadline: float,
    max_retries: int,
    retry_ms: int,
    init_timeout_ms: int,
    strict: bool,
    relaunch: Callable[[], str] | None = None,
    before_retry: Callable[[], None] | None = None,
) -> LegOutcome:
    """PlayMode state machine: start, poll, classify-can-rerun, retry ONCE.

    Non-blocking by default; --strict-playmode promotes failure to blocking.
    On a "can rerun" failure (error contains 'failed to initialize') or a wedge,
    re-establish clean EditMode and repeat once. A wedge may relaunch the editor
    (honoring the socket-release delay) before the single retry.
    """
    _ensure_src_on_path()
    from transport.legacy.unity_connection import send_command_with_retry as send

    blocking = bool(strict)

    def attempt(inst: str) -> LegOutcome:
        if not _ensure_clean_editmode(send, inst, max_retries, retry_ms, deadline):
            return LegOutcome(
                "playmode",
                "fail",
                blocking=blocking,
                detail="Deadline exhausted waiting for clean EditMode",
                exit_code=1,
            )
        job_id, start = _start_utf(
            send, "PlayMode", inst, init_timeout_ms, max_retries, retry_ms, deadline
        )
        if job_id is None:
            suite = JUnitSuite(
                name="playmode",
                cases=[
                    JUnitCase(
                        name="playmode.start", failure=_message(start) or "run_tests start failed"
                    )
                ],
            )
            return LegOutcome(
                "playmode",
                "fail",
                blocking=blocking,
                detail="run_tests start failed",
                exit_code=1,
                junit_suite=suite,
            )
        terminal = _poll_utf(send, job_id, inst, deadline, max_retries, retry_ms)
        return _outcome_from_terminal("playmode", "PlayMode", terminal, blocking)

    first = attempt(instance_id)
    if first.status == "pass":
        return first

    error_text = (first.detail or "").lower()
    can_rerun = ("failed to initialize" in error_text) or ("wedge" in error_text)
    if first.terminal_status == "cancelled" or not can_rerun or time.monotonic() >= deadline:
        return first

    if before_retry is not None:
        before_retry()

    # A wedge may need the editor relaunched (respecting the socket-release delay).
    inst = instance_id
    if "wedge" in error_text and relaunch is not None:
        time.sleep(min(SOCKET_RELEASE_MS / 1000.0, max(0, deadline - time.monotonic())))
        if time.monotonic() >= deadline:
            return first
        inst = relaunch()

    second = attempt(inst)
    second.detail = f"retry-once: {second.detail}"
    return second


def write_reports(junit_path: Path, reports_dir: Path, outcomes: list[LegOutcome]) -> None:
    """Write merged + per-leg JUnit files: smoke -> --junit, others alongside."""
    reports_dir.mkdir(parents=True, exist_ok=True)
    per_leg_file = {
        "smoke": junit_path,
        "editmode": reports_dir / "junit-editmode.xml",
        "playmode": reports_dir / "junit-playmode.xml",
    }
    for o in outcomes:
        if o.junit_suite is None:
            continue
        target = per_leg_file.get(o.name, reports_dir / f"junit-{o.name}.xml")
        target.parent.mkdir(parents=True, exist_ok=True)
        merge_junit([o.junit_suite]).write(str(target), encoding="utf-8", xml_declaration=True)
    # Also write a combined report.
    suites = [o.junit_suite for o in outcomes if o.junit_suite is not None]
    if suites:
        merge_junit(suites).write(
            str(reports_dir / "junit-all.xml"), encoding="utf-8", xml_declaration=True
        )


def _print_summary(outcomes: list[LegOutcome], exit_code: int) -> None:
    print("== local harness summary ==")
    for o in outcomes:
        tag = {"pass": "PASS", "fail": "FAIL", "skip": "SKIP", "error": "ERROR"}.get(
            o.status, o.status.upper()
        )
        block = "blocking" if o.blocking else "non-blocking"
        print(f"  [{tag}] {o.name} ({block}) -- {o.detail}")
    print(f"== exit {exit_code} ==")


def _cleanup_warning(message):
    try:
        print(message, flush=True)
    except OSError:
        # A closed reporting stream cannot cancel owned teardown.
        pass


def _main(argv: list[str] | None = None) -> int:
    args = build_arg_parser().parse_args(argv)

    requested_legs = [p.strip().lower() for p in (args.legs or "").split(",") if p.strip()]
    invalid_legs = [leg for leg in requested_legs if leg not in ALLOWED_LEGS]
    if invalid_legs:
        print(
            f"::error:: --legs included invalid value(s): {', '.join(invalid_legs)} "
            f"(allowed: {', '.join(ALLOWED_LEGS)})"
        )
        return 2
    legs = parse_legs(args.legs)
    if not legs:
        print(
            f"::error:: --legs did not include any valid values (allowed: {', '.join(ALLOWED_LEGS)})"
        )
        return 2
    if args.ci:
        args.no_warmup = True
        if not os.environ.get("UNITY_IMAGE"):
            print(
                "::error:: --ci requires the UNITY_IMAGE environment variable "
                "(the unityci/editor image to run the headless Editor in)"
            )
            return 2

    # Resolve project path (repo-relative or absolute).
    project_path = Path(args.project_path)
    if not project_path.is_absolute():
        project_path = REPO_ROOT / project_path
    project_path = Path(os.path.abspath(project_path))
    args.project_path = str(project_path)

    # Reports / JUnit geometry.
    junit_path = Path(args.junit)
    if not junit_path.is_absolute():
        junit_path = (REPO_ROOT / junit_path).resolve()
    reports_dir = Path(args.reports).resolve() if args.reports else junit_path.parent

    owns_status_dir = not args.reuse
    if args.reuse:
        status_dir = Path(args.status_dir) if args.status_dir else Path.home() / ".unity-mcp"
        if not status_dir.is_absolute():
            status_dir = (REPO_ROOT / status_dir).absolute()
    else:
        base = None
        if args.status_dir or args.ci:
            base = Path(args.status_dir) if args.status_dir else REPO_ROOT / ".unity-mcp"
            if not base.is_absolute():
                base = (REPO_ROOT / base).absolute()
            if _has_linked_ancestor(base):
                print("::error:: Linked status directory refused.")
                return 2
            base.mkdir(parents=True, exist_ok=True)
        status_dir = Path(tempfile.mkdtemp(prefix="unity-mcp-harness-", dir=base))
    # The compatibility alias is shared by successive runs. The owned
    # registry's unique name remains the stable recovery address.
    run_receipt = reports_dir / f"reuse-{status_dir.name}.json"
    latest_receipt = reports_dir / "reuse.json"
    args._owned_status_dir = status_dir if owns_status_dir else None

    launcher = make_launcher(args)
    boot_start = time.monotonic()
    deadline = boot_start + args.overall_timeout

    handle: Handle | None = None
    owns_editor = not (args.reuse or args.keep_alive)
    outcomes: list[LegOutcome] = []

    def capture_diagnostics(stage: str) -> None:
        if handle is not None:
            preserve_editor_diagnostics(launcher, handle, reports_dir, stage)

    def record_outcome(outcome: LegOutcome) -> None:
        outcomes.append(outcome)
        if outcome.status in ("fail", "error"):
            capture_diagnostics(outcome.name)

    def record_scene_setup_failure() -> None:
        detail = "could not prepare CI scene"
        record_outcome(
            LegOutcome(
                "setup",
                "error",
                blocking=True,
                detail=detail,
                exit_code=2,
                junit_suite=JUnitSuite(
                    name="setup", cases=[JUnitCase(name="setup.scene", failure=detail)]
                ),
            )
        )
        write_reports(junit_path, reports_dir, outcomes)

    cleanup_lock = threading.Lock()
    lifecycle_lock = threading.Lock()
    _watchdog_stop = threading.Event()
    _watchdog_expired = threading.Event()
    args._execution_expired = _watchdog_expired
    _cleanup_done = threading.Event()
    execution_finished = False
    acquisitions = 0
    resource_generation = 0
    # One absolute deadline is shared by every owner, waiter and hard timer.
    # Normal completion may shorten it to an earlier independent cleanup phase;
    # expiry and later handoffs never extend it.
    cleanup_deadline = deadline + args.cleanup_timeout
    cleanup_snapshot: tuple[int, tuple[int, ...]] | None = None
    cleanup_result: bool | None = None
    confirmed_stopped: list[Handle] = []
    published_receipts: set[str] = set()
    recovery_copies: list[Path] = []
    summary_exit_code: int | None = None

    def require_execution_locked() -> None:
        if _watchdog_expired.is_set() or time.monotonic() >= deadline:
            _watchdog_expired.set()
            raise SystemExit(2)
        if execution_finished:
            raise SystemExit(2)

    def require_execution() -> None:
        with lifecycle_lock:
            require_execution_locked()

    @contextmanager
    def acquiring_editor():
        nonlocal acquisitions, resource_generation
        # Admission is atomic with expiry; launch itself never holds this lock.
        with lifecycle_lock:
            require_execution_locked()
            acquisitions += 1
            resource_generation += 1
        try:
            yield
        finally:
            try:
                # A cleanup owner may be blocked writing a pre-launch receipt.
                # Publish the returned identity before handing off, with a
                # per-generation copy that an older writer cannot overwrite.
                # Keep admission in flight until publication finishes so cleanup
                # cannot delete the registry or receipt underneath this writer.
                if _watchdog_expired.is_set() and owns_status_dir:
                    with lifecycle_lock:
                        pending = getattr(launcher, "pending_handle", None)
                        primary = pending or getattr(args, "_warmup_handle", None) or handle
                        generation = resource_generation + 1
                    if primary is not None:
                        reports_dir.mkdir(parents=True, exist_ok=True)
                        receipt = (
                            json.dumps(
                                {
                                    "project_path": str(project_path),
                                    "status_dir": str(status_dir),
                                    "pid": primary.pid,
                                    "container": primary.container,
                                    "ownership_confirmed": primary is not pending,
                                    "acquisition_in_flight": True,
                                    "generation": generation,
                                    "cleanup_confirmed": False,
                                    "scene": getattr(args, "_harness_scene", None),
                                },
                                indent=2,
                            )
                            + "\n"
                        )
                        publication = reports_dir / f"reuse-{status_dir.name}-{generation}.json"
                        publication.write_text(receipt, encoding="utf-8")
                        recovery_copies.append(publication)
                        latest_receipt.write_text(receipt, encoding="utf-8")
                        published_receipts.add(receipt)
            finally:
                with lifecycle_lock:
                    acquisitions -= 1
                    resource_generation += 1

    def remaining_cleanup() -> float:
        return max(0.0, cleanup_deadline - time.monotonic())

    def do_teardown(*, wait_for_owner: bool = False) -> bool:
        nonlocal cleanup_result, cleanup_snapshot
        # The main owner hands off within the same absolute budget. Hard-exit
        # threads never acquire this lock or depend on this wait returning.
        if wait_for_owner:
            acquired = cleanup_lock.acquire(timeout=remaining_cleanup())
        else:
            acquired = cleanup_lock.acquire(blocking=False)
        if not acquired:
            return False
        try:
            while True:
                with lifecycle_lock:
                    generation = resource_generation
                    in_flight = acquisitions > 0
                    warmup_handle = getattr(args, "_warmup_handle", None)
                    pending_handle = getattr(launcher, "pending_handle", None)
                    resources = []
                    for candidate in (handle, warmup_handle, pending_handle):
                        if candidate is not None and all(
                            candidate is not item for item in resources
                        ):
                            resources.append(candidate)
                    snapshot = (generation, tuple(id(item) for item in resources))
                    if (
                        not in_flight
                        and cleanup_snapshot == snapshot
                        and cleanup_result is not None
                    ):
                        return cleanup_result
                # A pending replacement remains separate from an already-stopped
                # resident. It has recovery identity but no exact-ID kill authority.
                primary = pending_handle or warmup_handle or handle
                receipt_failed = False
                try:
                    if (resources or in_flight) and owns_status_dir:
                        reports_dir.mkdir(parents=True, exist_ok=True)
                        receipt = (
                            json.dumps(
                                {
                                    "project_path": str(project_path),
                                    "status_dir": str(status_dir),
                                    "pid": primary.pid if primary is not None else None,
                                    "container": primary.container if primary is not None else None,
                                    "ownership_confirmed": primary is not None
                                    and primary is not pending_handle,
                                    "acquisition_in_flight": in_flight,
                                    "resources": [
                                        {
                                            "pid": item.pid,
                                            "container": item.container,
                                            "ownership_confirmed": item is not pending_handle,
                                        }
                                        for item in resources
                                    ],
                                    "scene": getattr(args, "_harness_scene", None),
                                },
                                indent=2,
                            )
                            + "\n"
                        )
                        if primary is not None:
                            run_receipt.write_text(receipt, encoding="utf-8")
                        latest_receipt.write_text(receipt, encoding="utf-8")
                        published_receipts.add(receipt)
                except OSError as error:
                    # Evidence I/O must not strand an owned Editor.
                    _cleanup_warning(
                        f"::error:: Could not publish Editor recovery details: {error}"
                    )
                    receipt_failed = True
                stopped = not in_flight
                successful = not in_flight and not receipt_failed
                for candidate in resources:
                    if candidate is pending_handle:
                        stopped = successful = False
                        continue
                    should_stop = candidate is warmup_handle or (
                        owns_editor and not args.keep_alive
                    )
                    if should_stop and any(candidate is item for item in confirmed_stopped):
                        continue
                    # An admitted operation may already expose an exact owned
                    # process (notably warmup before its boot wait). Attempt it
                    # even while acquisition is unresolved; retain the existing
                    # no-success/no-deletion rule for the acquisition itself.
                    if should_stop and remaining_cleanup() <= 0:
                        stopped = successful = False
                        continue
                    if not should_stop:
                        # A keep-alive handoff is successful only for a live
                        # resident. Never stop it or discard uncertain evidence.
                        if not owns_status_dir or in_flight or remaining_cleanup() <= 0:
                            stopped = False
                            successful = successful and not owns_status_dir
                            continue
                        try:
                            running = getattr(launcher, "resident_running", launcher.is_alive)(
                                candidate
                            )
                        except Exception as error:
                            _cleanup_warning(
                                f"::error:: Could not confirm resident Editor: {error}"
                            )
                            running = None
                        stopped = stopped and running is False
                        successful = successful and running is True
                        continue
                    try:
                        launcher.teardown(candidate)
                        candidate_stopped = not launcher.is_alive(candidate)
                    except Exception as error:  # cleanup is a top-level failure boundary
                        _cleanup_warning(f"::error:: owned Editor cleanup failed: {error}")
                        candidate_stopped = False
                    if candidate_stopped:
                        confirmed_stopped.append(candidate)
                    stopped = stopped and candidate_stopped
                    successful = successful and candidate_stopped
                retry_latest = False
                with lifecycle_lock:
                    # An admitted acquisition can finish while this owner observes
                    # old resources. Never cache success or delete its registry.
                    if generation != resource_generation or acquisitions:
                        stopped = successful = False
                        retry_latest = generation != resource_generation and acquisitions == 0
                    else:
                        cleanup_snapshot = snapshot
                        cleanup_result = successful
                if retry_latest:
                    # Refresh identity even after budget exhaustion, but never start
                    # another termination then. The independent hard timer can exit
                    # during any blocked recovery write.
                    continue
                if not stopped:
                    if owns_status_dir:
                        print(
                            f"== retained Editor registry: {status_dir}; reuse handle: {run_receipt if primary is not None else latest_receipt} =="
                        )
                    return successful
                if owns_status_dir and (resources or published_receipts or recovery_copies):
                    try:
                        # No acquisition can still publish after this generation's
                        # confirmed stop. Retire only this run's known copies.
                        for owned_receipt in [run_receipt, *recovery_copies]:
                            owned_receipt.unlink(missing_ok=True)
                        if (
                            not receipt_failed
                            and latest_receipt.exists()
                            and latest_receipt.read_text(encoding="utf-8") in published_receipts
                        ):
                            latest_receipt.unlink(missing_ok=True)
                    except (OSError, UnicodeError) as error:
                        print(
                            f"::error:: Could not retire Editor recovery details: {error}",
                            flush=True,
                        )
                        successful = False
                try:
                    cleanup_ci_scene(args, project_path)
                except OSError:
                    print("::warning:: Could not remove the owned CI scene.")
                if owns_status_dir and not _has_linked_ancestor(status_dir):
                    shutil.rmtree(status_dir, ignore_errors=True)
                return successful
        finally:
            cleanup_lock.release()

    def _signal_handler(signum, frame):  # pragma: no cover - signal path
        # Unwind into the single cleanup owner, where the hard cleanup timer is active.
        raise SystemExit(2)

    for sig in (signal.SIGINT, signal.SIGTERM):
        try:
            signal.signal(sig, _signal_handler)
        except (ValueError, OSError):
            pass

    # Hard wall-clock watchdog: the polled deadlines inside the wait/poll loops do
    # not cover blocking subprocess/socket calls (smoke subprocess, compile probe),
    # so a background daemon enforces --overall-timeout across ALL phases.
    def _watchdog() -> None:  # pragma: no cover - timing/daemon path
        remaining = deadline - time.monotonic()
        if remaining > 0:
            _watchdog_stop.wait(remaining)
        with lifecycle_lock:
            if _watchdog_stop.is_set() or execution_finished:
                return
            _watchdog_expired.set()

        def expired_cleanup() -> None:
            print(
                f"::error:: overall watchdog timed out after {args.overall_timeout}s; attempting owned cleanup",
                flush=True,
            )
            do_teardown()

        threading.Thread(
            target=expired_cleanup, name="harness-expired-cleanup", daemon=True
        ).start()
        # Neither a cleanup lock, blocked daemon RPC nor blocked output can
        # prevent the hard exit. This is a separate budget from execution.
        _cleanup_done.wait(remaining_cleanup())
        os._exit(2)

    threading.Thread(target=_watchdog, name="harness-watchdog", daemon=True).start()

    try:
        # --- Reuse path: attach to a resident bridge via ~/.unity-mcp ---
        if args.reuse:
            # Read the user's default registry without our own STATUS_DIR override.
            prev = os.environ.pop("UNITY_MCP_STATUS_DIR", None)
            try:
                status_file = _find_reuse_status(status_dir, project_path)
            finally:
                if prev is not None:
                    os.environ["UNITY_MCP_STATUS_DIR"] = prev
            if not status_file:
                print(
                    f"::error:: --reuse: no resident bridge found for {project_path} under {status_dir}"
                )
                return 2
            data = _read_status(status_file)
            port = port_from_status(data)
            if not port or not _tcp_probe(port):
                print(f"::error:: --reuse: resident bridge for {project_path} is not reachable")
                return 2
            os.environ["UNITY_MCP_STATUS_DIR"] = str(status_dir)
            instance_id = instance_id_from_status(status_file, data)
            ready = ReadyInfo(port=port, instance_id=instance_id, status_file=status_file)
        else:
            # --- Boot path ---
            try:
                spec = launcher.resolve_editor(project_path)
            except EditorNotFound as e:
                searched = e.searched if e.searched else ["<no candidate paths>"]
                print("::error:: no matching Unity editor found")
                for s in searched:
                    print(f"  searched: {s}")
                want = args.unity_version or resolve_version(project_path) or "<unknown>"
                maj_min = ".".join(str(x) for x in parse_version(want)[:2])
                print(f"  install a matching {maj_min}.x editor or pass --editor (wanted {want})")
                return 5

            require_execution()
            os.environ["UNITY_MCP_STATUS_DIR"] = str(status_dir)

            # Phase 1 -- warm-up (skip with --no-warmup / --ci).
            if not args.no_warmup:
                warmup_log = status_dir / "warmup.log"
                with acquiring_editor():
                    rc = launcher.warmup(spec.binary, project_path, warmup_log, args.boot_timeout)
                require_execution()
                if rc not in (0,):
                    tail = launcher.tail_log(Handle(log_path=str(warmup_log)), 200)
                    kind = classify_log(
                        tail,
                        license_grace_elapsed=(time.monotonic() - boot_start) >= LICENSE_GRACE_S,
                    )
                    if kind == "license_fatal":
                        print(redact(tail))
                        return 4
                    if kind == "compile_fatal":
                        print(redact(tail))
                        return 3
                    # Non-zero warm-up without a clear signal: continue to resident boot.

            # Phase 2 -- resident (NO -quit).
            editor_log = status_dir / "editor.log"
            with acquiring_editor():
                handle = launcher.launch(
                    spec.binary, project_path, status_dir, editor_log, args.editor_args
                )
            require_execution()
            ready = wait_for_ready(
                launcher, handle, status_dir, args.bridge_wait, boot_start, deadline
            )
            instance_id = ready.instance_id

        # A blocked resolver/launch must not resume commands after expiry.
        require_execution()
        # Pin the instance so smoke + UTF target our own editor.
        os.environ["UNITY_MCP_DEFAULT_INSTANCE"] = instance_id
        print(f"== bridge ready: instance={instance_id} port={ready.port} ==")

        # --- Compile probe before any UTF leg (exit 3 on compile failure) ---
        wants_utf = ("editmode" in legs) or ("playmode" in legs)
        compile_ok = True
        if wants_utf:
            compile_ok = compile_probe(instance_id, args.max_retries, args.retry_ms)
            if not compile_ok:
                print("::error:: project does not compile -- skipping UTF legs")

        require_execution()
        # Creating and deleting smoke objects leaves an untitled scene dirty. UTF
        # cancels its save dialog in batch mode without firing test callbacks.
        if wants_utf and compile_ok and not prepare_ci_scene(args, instance_id):
            record_scene_setup_failure()
            return 2

        # --- Smoke leg ---
        require_execution()
        if "smoke" in legs:
            record_outcome(
                run_smoke_leg(
                    instance_id, junit_path, args.max_retries, args.retry_ms, deadline=deadline
                )
            )

        # --- EditMode leg ---
        if "editmode" in legs:
            if not compile_ok:
                outcomes.append(
                    LegOutcome(
                        "editmode",
                        "fail",
                        blocking=True,
                        detail="project does not compile",
                        exit_code=3,
                    )
                )
            else:
                record_outcome(
                    run_utf_leg(
                        "EditMode",
                        instance_id,
                        blocking=True,
                        deadline=deadline,
                        max_retries=args.max_retries,
                        retry_ms=args.retry_ms,
                    )
                )

        # --- PlayMode leg (default-ON, NON-BLOCKING unless --strict-playmode) ---
        if "playmode" in legs:
            if not compile_ok:
                outcomes.append(
                    LegOutcome(
                        "playmode",
                        "fail",
                        blocking=bool(args.strict_playmode),
                        detail="project does not compile",
                        exit_code=3,
                    )
                )
            else:

                def _relaunch() -> str:
                    nonlocal handle, ready, instance_id
                    require_execution()
                    if handle is not None and owns_editor:
                        launcher.teardown(handle)
                        if launcher.is_alive(handle):
                            raise CleanupUnconfirmed(
                                "previous owned Editor exit could not be confirmed"
                            )
                    time.sleep(SOCKET_RELEASE_MS / 1000.0)
                    editor_log = status_dir / "editor.log"
                    with acquiring_editor():
                        handle = launcher.launch(
                            spec.binary, project_path, status_dir, editor_log, args.editor_args
                        )
                    require_execution()
                    ready = wait_for_ready(
                        launcher, handle, status_dir, args.bridge_wait, time.monotonic(), deadline
                    )
                    instance_id = ready.instance_id
                    os.environ["UNITY_MCP_DEFAULT_INSTANCE"] = instance_id
                    if not prepare_ci_scene(args, instance_id):
                        record_scene_setup_failure()
                        raise SystemExit(2)
                    return instance_id

                relaunch = _relaunch if (owns_editor and not args.reuse) else None
                record_outcome(
                    run_playmode_with_retry(
                        instance_id,
                        deadline,
                        args.max_retries,
                        args.retry_ms,
                        args.playmode_init_timeout,
                        bool(args.strict_playmode),
                        relaunch=relaunch,
                        before_retry=lambda: capture_diagnostics("playmode-before-retry"),
                    )
                )

        # Aggregate + write reports.
        write_reports(junit_path, reports_dir, outcomes)
        exit_code = aggregate_exit(outcomes)
        # If a compile failure surfaced, it dominates (precedence keeps 3).
        summary_exit_code = exit_code
        return exit_code

    except SystemExit as e:
        return int(e.code) if isinstance(e.code, int) else 2
    finally:
        # Execution and cleanup have independent budgets. Preserve an expiry
        # already observed (including an unscheduled watchdog at the deadline).
        with lifecycle_lock:
            if time.monotonic() >= deadline:
                _watchdog_expired.set()
            if not _watchdog_expired.is_set():
                cleanup_deadline = min(cleanup_deadline, time.monotonic() + args.cleanup_timeout)
            execution_finished = True
            _watchdog_stop.set()
        cleanup_timer = threading.Timer(remaining_cleanup(), lambda: os._exit(2))
        cleanup_timer.daemon = True
        cleanup_timer.start()
        try:
            cleanup_report_failed = False
            cleanup_outcome = None
            if (
                (handle is not None and owns_status_dir)
                or getattr(args, "_warmup_handle", None)
                or getattr(launcher, "pending_handle", None)
            ):
                cleanup_detail = (
                    "Resident Editor handoff has not been confirmed"
                    if args.keep_alive
                    else "Owned Editor exit has not been confirmed"
                )
                cleanup_outcome = LegOutcome(
                    "cleanup",
                    "error",
                    blocking=True,
                    detail=cleanup_detail,
                    exit_code=2,
                    junit_suite=JUnitSuite(
                        name="cleanup",
                        cases=[
                            JUnitCase(
                                name="cleanup.editor_handoff"
                                if args.keep_alive
                                else "cleanup.editor_exit",
                                failure=cleanup_detail,
                            )
                        ],
                    ),
                )
                try:
                    write_reports(junit_path, reports_dir, [*outcomes, cleanup_outcome])
                except OSError as error:
                    _cleanup_warning(f"::error:: Could not publish pending cleanup: {error}")
                    cleanup_report_failed = True
            cleaned = do_teardown(wait_for_owner=True)
            cleaned = cleaned and not cleanup_report_failed
            _watchdog_stop.set()
            expired = _watchdog_expired.is_set()
            if cleanup_outcome is not None:
                if cleaned:
                    cleanup_outcome.status = "pass"
                    cleanup_outcome.detail = (
                        "Resident Editor handoff confirmed"
                        if args.keep_alive
                        else "Owned Editor exit confirmed"
                    )
                    cleanup_outcome.exit_code = 0
                    # Cleanup is a lifecycle gate, not another executed test.
                    cleanup_outcome.junit_suite.cases.clear()
                outcomes.append(cleanup_outcome)
            if expired:
                outcomes.append(
                    LegOutcome(
                        "watchdog",
                        "error",
                        blocking=True,
                        detail="Overall execution budget expired",
                        exit_code=2,
                        junit_suite=JUnitSuite(
                            name="watchdog",
                            cases=[
                                JUnitCase(
                                    name="watchdog.execution",
                                    failure="Overall execution budget expired",
                                )
                            ],
                        ),
                    )
                )
            if cleanup_outcome is not None or expired:
                write_reports(junit_path, reports_dir, outcomes)
            if not cleaned:
                _cleanup_warning("::error:: Editor cleanup or reporting was not confirmed")
            cleaned = cleaned and not expired
            if summary_exit_code is not None:
                _print_summary(outcomes, summary_exit_code if cleaned else 2)
            if not cleaned:
                raise CleanupUnconfirmed("owned Editor exit could not be confirmed")
        finally:
            cleanup_timer.cancel()
            _watchdog_stop.set()
            _cleanup_done.set()


def main(argv: list[str] | None = None) -> int:
    """Report unconfirmed cleanup as setup failure, including normal completion."""
    try:
        return _main(argv)
    except CleanupUnconfirmed:
        return 2


def _norm_project_root(p: str, *, strip_assets: bool = True) -> str:
    """Normalize an absolute root; only status paths may end in an Assets segment."""
    p = os.path.abspath(os.path.normpath(p.replace("\\", "/")))
    if strip_assets and os.path.basename(p).lower() == "assets":
        p = os.path.dirname(p)
    return os.path.normcase(p)


def _find_reuse_status(status_dir: Path, project_path: Path) -> str | None:
    """Find a status file under status_dir whose project root matches project_path.

    Matches on the full normalized project root (not just the leaf folder name) so
    two projects sharing a folder name never attach to the wrong resident editor.
    Refuses (returns None) rather than attach to a non-matching instance.
    """
    want = _norm_project_root(str(project_path), strip_assets=False)
    files = sorted(
        glob.glob(str(status_dir / "unity-mcp-status-*.json")),
        key=lambda p: os.path.getmtime(p) if os.path.exists(p) else 0,
        reverse=True,
    )
    for f in files:
        data = _read_status(f)
        if not data:
            continue
        pp = data.get("project_path") or ""
        if isinstance(pp, str) and pp and _norm_project_root(pp) == want:
            return f
    return None  # refuse rather than attach to a non-matching instance


if __name__ == "__main__":
    raise SystemExit(main())

"""Hermetic unit tests for tools/local_harness.py pure helpers.

These tests exercise the Unity-free, filesystem-free (or filesystem-injected)
helpers at the top of ``tools/local_harness.py`` WITHOUT booting Unity, opening
sockets, or shelling out. Every filesystem and platform dependency is either
monkeypatched or threaded through the module's injection seams
(``platform=``, ``environ=``, ``exists=``, ``is_exec=``, ``list_dir=``,
``read_text=``, ``glob_fn=``, ``mtime_fn=``), so the suite is pure and offline.

Covered surfaces (mapped to the harness task):
  * resolve_editor_binary (= discover_editor): per-OS editor path resolution,
    nearest-patch fallback, EditorNotFound search-path reporting.
  * resolve_unity_version (= resolve_version): ProjectVersion.txt vs
    unity-versions.json precedence.
  * classify_editor_log (= classify_log): license-fatal -> exit 4 mapping,
    compile-error -> exit 3 mapping, clean log -> ok.
  * aggregate_exit_code (= aggregate_exit): exit-code aggregation across legs
    (smoke bridge-unreachable=2, EditMode fail=1, PlayMode non-blocking fail).
  * merge_junit: well-formed merged <testsuites> XML.
  * build_arg_parser: defaults + flag parsing for the CLI surface.

Run from the repo root::

    python -m pytest tools/tests/test_local_harness.py -v
"""

from __future__ import annotations

import sys
import xml.etree.ElementTree as ET
from pathlib import Path

import pytest

# tools/local_harness.py lives one directory up from tools/tests/. It is a
# top-level (non-package) module, so put tools/ on sys.path before importing.
_TOOLS_DIR = Path(__file__).resolve().parents[1]
if str(_TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(_TOOLS_DIR))

import local_harness as lh  # noqa: E402
from local_harness import (  # noqa: E402
    EditorNotFound,
    EditorSpec,
    JUnitCase,
    JUnitSuite,
    LegOutcome,
    aggregate_exit_code,
    build_arg_parser,
    classify_editor_log,
    merge_junit,
    resolve_editor_binary,
    resolve_unity_version,
)


# ===========================================================================
# Helpers for hermetic filesystem injection into discover_editor
# ===========================================================================
@pytest.mark.parametrize("kill_signal", [None, 9])
def test_pid_only_teardown_uses_available_termination_signal(monkeypatch, kill_signal):
    # Given: a detached process and either Windows or POSIX signal availability.
    calls = []
    monkeypatch.setattr(lh.os, "kill", lambda pid, sig: calls.append((pid, sig)))
    if kill_signal is None:
        monkeypatch.delattr(lh.signal, "SIGKILL", raising=False)
    else:
        monkeypatch.setattr(lh.signal, "SIGKILL", kill_signal, raising=False)
    launcher = lh.LocalLauncher(build_arg_parser().parse_args([]))
    handle = lh.Handle(pid=12345)

    # When: the grace period has expired without a Popen handle.
    launcher.teardown(handle, grace_s=0)

    # Then: force termination uses a signal supported by the current platform.
    assert calls == [(12345, lh.signal.SIGTERM), (12345, kill_signal or lh.signal.SIGTERM)]


def _fake_fs(present_paths: set[str], dirs: dict[str, list[str]] | None = None):
    """Build (exists, is_exec, list_dir) callables over an in-memory file set.

    ``present_paths`` is the set of files that "exist" and are executable.
    ``dirs`` maps a directory path to the names it lists (for nearest-patch
    enumeration). All callables are pure and never touch the real disk.
    """
    dirs = dirs or {}

    def exists(p: str) -> bool:
        return p in present_paths

    def is_exec(p: str) -> bool:
        return p in present_paths

    def list_dir(d: str) -> list[str]:
        return list(dirs.get(d, []))

    return exists, is_exec, list_dir


def _no_secondary(_path: str) -> str:
    """read_text stub that reports no Hub secondaryInstallPath file."""
    raise OSError("no secondary install path file")


# ===========================================================================
# resolve_editor_binary (discover_editor): per-OS path resolution
# ===========================================================================
class TestEditorRelpath:
    def test_macos_relpath(self):
        assert lh.editor_relpath("darwin") == "Unity.app/Contents/MacOS/Unity"

    def test_windows_relpath(self):
        assert lh.editor_relpath("win32") == "Editor/Unity.exe"

    def test_linux_relpath(self):
        assert lh.editor_relpath("linux") == "Editor/Unity"

    def test_unknown_platform_defaults_to_linux_layout(self):
        assert lh.editor_relpath("freebsd13") == "Editor/Unity"


class TestHubRoots:
    def test_macos_hub_root(self):
        roots = lh.hub_roots("darwin", environ={})
        assert roots == ["/Applications/Unity/Hub/Editor"]

    def test_windows_hub_roots_use_program_files(self):
        env = {"ProgramFiles": r"C:\Program Files", "ProgramFiles(x86)": r"C:\Program Files (x86)"}
        roots = lh.hub_roots("win32", environ=env)
        assert any("Program Files" in r and r.endswith("Editor") for r in roots)
        # Both ProgramFiles roots are enumerated.
        assert len(roots) == 2

    def test_windows_hub_roots_fallback_when_no_env(self):
        roots = lh.hub_roots("win32", environ={})
        assert roots == [r"C:\Program Files\Unity\Hub\Editor"]

    def test_linux_hub_root_under_home(self):
        roots = lh.hub_roots("linux", environ={"HOME": "/home/dev"})
        assert roots == ["/home/dev/Unity/Hub/Editor"]


class TestDiscoverEditorPerOS:
    """First existing+executable candidate wins, per-OS layout."""

    def test_macos_resolves_hub_layout(self):
        version = "6000.0.75f1"
        binary = f"/Applications/Unity/Hub/Editor/{version}/Unity.app/Contents/MacOS/Unity"
        exists, is_exec, list_dir = _fake_fs({binary})
        spec = resolve_editor_binary(
            version,
            platform="darwin",
            environ={},
            exists=exists,
            is_exec=is_exec,
            list_dir=list_dir,
            read_text=_no_secondary,
        )
        assert isinstance(spec, EditorSpec)
        assert spec.binary == binary
        assert spec.version == version

    def test_windows_resolves_hub_layout(self):
        version = "2021.3.45f2"
        env = {"ProgramFiles": r"C:\Program Files"}
        binary = r"C:\Program Files\Unity\Hub\Editor" + f"\\{version}\\Editor\\Unity.exe"
        exists, is_exec, list_dir = _fake_fs({binary})
        spec = resolve_editor_binary(
            version,
            platform="win32",
            environ=env,
            exists=exists,
            is_exec=is_exec,
            list_dir=list_dir,
            read_text=_no_secondary,
        )
        assert spec.binary == binary
        assert spec.version == version

    def test_linux_resolves_hub_layout(self):
        version = "6000.0.75f1"
        env = {"HOME": "/home/dev"}
        binary = f"/home/dev/Unity/Hub/Editor/{version}/Editor/Unity"
        exists, is_exec, list_dir = _fake_fs({binary})
        spec = resolve_editor_binary(
            version,
            platform="linux",
            environ=env,
            exists=exists,
            is_exec=is_exec,
            list_dir=list_dir,
            read_text=_no_secondary,
        )
        assert spec.binary == binary

    def test_explicit_editor_takes_precedence(self):
        version = "6000.0.75f1"
        explicit = "/custom/path/Unity"
        hub = f"/Applications/Unity/Hub/Editor/{version}/Unity.app/Contents/MacOS/Unity"
        # Both exist; explicit (precedence 1) must win.
        exists, is_exec, list_dir = _fake_fs({explicit, hub})
        spec = resolve_editor_binary(
            version,
            explicit_editor=explicit,
            platform="darwin",
            environ={},
            exists=exists,
            is_exec=is_exec,
            list_dir=list_dir,
            read_text=_no_secondary,
        )
        assert spec.binary == explicit

    def test_unity_editor_env_override(self):
        version = "6000.0.75f1"
        env_editor = "/env/Unity"
        exists, is_exec, list_dir = _fake_fs({env_editor})
        spec = resolve_editor_binary(
            version,
            platform="darwin",
            environ={"UNITY_EDITOR": env_editor},
            exists=exists,
            is_exec=is_exec,
            list_dir=list_dir,
            read_text=_no_secondary,
        )
        assert spec.binary == env_editor

    def test_not_found_raises_with_searched_paths(self):
        version = "6000.0.75f1"
        exists, is_exec, list_dir = _fake_fs(set())  # nothing exists
        with pytest.raises(EditorNotFound) as ei:
            resolve_editor_binary(
                version,
                platform="darwin",
                environ={},
                exists=exists,
                is_exec=is_exec,
                list_dir=list_dir,
                read_text=_no_secondary,
            )
        searched = ei.value.searched
        assert searched, "EditorNotFound must carry the probed paths"
        # The Hub candidate path must appear in the search report.
        assert any(version in s and s.endswith("Unity") for s in searched)
        assert version in str(ei.value)

    def test_nearest_patch_fallback_same_major_minor(self):
        """When the exact version is absent, pick the highest installed patch
        within the SAME major.minor, never crossing major.minor."""
        want = "6000.0.75f1"
        root = "/Applications/Unity/Hub/Editor"
        # Installed: a lower patch (same major.minor), a higher patch (same
        # major.minor), and a different minor that must be ignored.
        v_lower = "6000.0.50f1"
        v_higher = "6000.0.80f1"
        v_other_minor = "6000.1.10f1"
        bin_lower = f"{root}/{v_lower}/Unity.app/Contents/MacOS/Unity"
        bin_higher = f"{root}/{v_higher}/Unity.app/Contents/MacOS/Unity"
        bin_other = f"{root}/{v_other_minor}/Unity.app/Contents/MacOS/Unity"
        exists, is_exec, list_dir = _fake_fs(
            {bin_lower, bin_higher, bin_other},
            dirs={root: [v_lower, v_higher, v_other_minor]},
        )
        spec = resolve_editor_binary(
            want,
            platform="darwin",
            environ={},
            exists=exists,
            is_exec=is_exec,
            list_dir=list_dir,
            read_text=_no_secondary,
        )
        # Highest patch within 6000.0.x wins; the 6000.1.x install is excluded.
        assert spec.binary == bin_higher
        assert spec.version == v_higher

    def test_nearest_patch_never_crosses_major_minor(self):
        """If only a different major.minor is installed, discovery must fail
        rather than silently substituting an incompatible editor."""
        want = "6000.0.75f1"
        root = "/Applications/Unity/Hub/Editor"
        v_wrong = "2021.3.45f2"
        bin_wrong = f"{root}/{v_wrong}/Unity.app/Contents/MacOS/Unity"
        exists, is_exec, list_dir = _fake_fs({bin_wrong}, dirs={root: [v_wrong]})
        with pytest.raises(EditorNotFound):
            resolve_editor_binary(
                want,
                platform="darwin",
                environ={},
                exists=exists,
                is_exec=is_exec,
                list_dir=list_dir,
                read_text=_no_secondary,
            )


class TestDiscoverEditorMonkeypatchedPlatform:
    """Same resolution, but driving sys.platform + os.path via monkeypatch to
    prove the default (non-injected) code paths honor the OS."""

    def test_default_platform_darwin(self, monkeypatch):
        version = "6000.0.75f1"
        binary = f"/Applications/Unity/Hub/Editor/{version}/Unity.app/Contents/MacOS/Unity"
        monkeypatch.setattr(lh.sys, "platform", "darwin")
        # Inject only the filesystem; let platform default from sys.platform.
        exists, is_exec, list_dir = _fake_fs({binary})
        spec = resolve_editor_binary(
            version,
            environ={},
            exists=exists,
            is_exec=is_exec,
            list_dir=list_dir,
            read_text=_no_secondary,
        )
        assert spec.binary == binary

    def test_default_platform_linux(self, monkeypatch):
        version = "6000.0.75f1"
        monkeypatch.setattr(lh.sys, "platform", "linux")
        env = {"HOME": "/home/ci"}
        binary = f"/home/ci/Unity/Hub/Editor/{version}/Editor/Unity"
        exists, is_exec, list_dir = _fake_fs({binary})
        spec = resolve_editor_binary(
            version,
            environ=env,
            exists=exists,
            is_exec=is_exec,
            list_dir=list_dir,
            read_text=_no_secondary,
        )
        assert spec.binary == binary


class TestSecondaryInstallPath:
    """Hub secondaryInstallPath is consulted as a candidate root."""

    def test_secondary_root_used_for_candidate(self):
        version = "6000.0.75f1"
        secondary = "/Volumes/Big/UnityEditors"
        binary = f"{secondary}/{version}/Unity.app/Contents/MacOS/Unity"
        exists, is_exec, list_dir = _fake_fs({binary})

        def read_text(_p: str) -> str:
            # Hub stores a JSON-encoded string path.
            return f'"{secondary}"'

        spec = resolve_editor_binary(
            version,
            platform="darwin",
            environ={},
            exists=exists,
            is_exec=is_exec,
            list_dir=list_dir,
            read_text=read_text,
        )
        assert spec.binary == binary


# ===========================================================================
# resolve_unity_version: ProjectVersion.txt vs unity-versions.json precedence
# ===========================================================================
class TestResolveUnityVersion:
    def test_project_version_takes_precedence(self, tmp_path):
        """ProjectVersion.txt wins over unity-versions.json defaultVersion."""
        proj = tmp_path / "MyProject"
        (proj / "ProjectSettings").mkdir(parents=True)
        (proj / "ProjectSettings" / "ProjectVersion.txt").write_text(
            "m_EditorVersion: 2021.3.45f2\nm_EditorVersionWithRevision: 2021.3.45f2 (abc123)\n",
            encoding="utf-8",
        )
        versions_json = tmp_path / "unity-versions.json"
        versions_json.write_text('{"defaultVersion": "6000.0.75f1"}', encoding="utf-8")

        resolved = resolve_unity_version(proj, versions_json=versions_json)
        assert resolved == "2021.3.45f2"

    def test_falls_back_to_default_version_when_no_project_file(self, tmp_path):
        proj = tmp_path / "EmptyProject"
        proj.mkdir()
        versions_json = tmp_path / "unity-versions.json"
        versions_json.write_text('{"defaultVersion": "6000.0.75f1"}', encoding="utf-8")

        resolved = resolve_unity_version(proj, versions_json=versions_json)
        assert resolved == "6000.0.75f1"

    def test_returns_none_when_neither_source_present(self, tmp_path):
        proj = tmp_path / "EmptyProject"
        proj.mkdir()
        missing_json = tmp_path / "does-not-exist.json"
        assert resolve_unity_version(proj, versions_json=missing_json) is None

    def test_project_version_tolerates_bom(self, tmp_path):
        proj = tmp_path / "BomProject"
        (proj / "ProjectSettings").mkdir(parents=True)
        # Write a UTF-8 BOM before the version line.
        (proj / "ProjectSettings" / "ProjectVersion.txt").write_bytes(
            b"\xef\xbb\xbfm_EditorVersion: 6000.0.75f1\n"
        )
        assert resolve_unity_version(proj, versions_json=tmp_path / "nope.json") == "6000.0.75f1"

    def test_malformed_default_version_json_returns_none(self, tmp_path):
        proj = tmp_path / "EmptyProject"
        proj.mkdir()
        versions_json = tmp_path / "unity-versions.json"
        versions_json.write_text("{ this is not json", encoding="utf-8")
        assert resolve_unity_version(proj, versions_json=versions_json) is None

    def test_real_repo_versions_json_default(self):
        """Sanity-check the precedence helper against the real (committed)
        tools/unity-versions.json defaultVersion, with an empty project so the
        json branch is exercised."""
        repo_json = lh.REPO_ROOT / "tools" / "unity-versions.json"
        default = lh.read_default_version(repo_json)
        assert isinstance(default, str) and default, (
            "unity-versions.json must have a defaultVersion"
        )


# ===========================================================================
# classify_editor_log: license-fatal -> 4, compile-error -> 3, clean -> ok
# ===========================================================================
class TestClassifyEditorLog:
    def test_license_fatal_log(self):
        log = (
            "[Licensing::Client] Successfully resolved entitlement\n"
            "No valid Unity Editor license found. License is not active.\n"
        )
        assert classify_editor_log(log, license_grace_elapsed=True) == "license_fatal"

    def test_license_fatal_maps_to_exit_4_via_wait_for_ready_branching(self):
        """The harness wait loop maps a license_fatal classification to exit 4.

        We assert the classification AND the mapping the live code uses
        (license_fatal -> 4) so the fixture documents the exit contract without
        booting Unity. Mapping mirrors wait_for_ready() / the warm-up branch.
        """
        log = "cannot load ULF license file; Entitlement check failed"
        kind = classify_editor_log(log, license_grace_elapsed=True)
        assert kind == "license_fatal"
        exit_code = {"license_fatal": 4, "compile_fatal": 3}.get(kind, 2)
        assert exit_code == 4

    def test_license_suppressed_during_grace(self):
        """Transient Licensing chatter before the grace window must NOT be
        classified license_fatal."""
        log = "No valid Unity Editor license found"
        assert classify_editor_log(log, license_grace_elapsed=False) == "none"

    def test_compile_error_log_maps_to_exit_3(self):
        log = (
            "Assets/Foo.cs(12,5): error CS0103: The name 'Bar' does not exist\n"
            "Scripts have compiler errors.\n"
        )
        kind = classify_editor_log(log, license_grace_elapsed=True)
        assert kind == "compile_fatal"
        exit_code = {"license_fatal": 4, "compile_fatal": 3}.get(kind, 2)
        assert exit_code == 3

    def test_clean_ready_log_is_ok(self):
        log = (
            "[MCPForUnity] Bridge listening on port 6400\nAutoConnect started; bound to loopback\n"
        )
        assert classify_editor_log(log, license_grace_elapsed=True) == "ready_ok"

    def test_empty_log_is_none(self):
        assert classify_editor_log("", license_grace_elapsed=True) == "none"
        assert classify_editor_log(None, license_grace_elapsed=True) == "none"

    def test_precedence_license_over_compile(self):
        """When both signals appear, license dominates (it is the more
        actionable setup failure, exit 4 > 3)."""
        log = "error CS0103: missing symbol\nLicense activation failed\n"
        assert classify_editor_log(log, license_grace_elapsed=True) == "license_fatal"

    def test_compile_when_license_in_grace(self):
        """Within the license grace window, a real compile error still
        classifies as compile_fatal (compile gate is not grace-suppressed)."""
        log = "License is not active\nerror CS1002: ; expected\n"
        assert classify_editor_log(log, license_grace_elapsed=False) == "compile_fatal"


# ===========================================================================
# aggregate_exit_code: exit aggregation across leg results
# ===========================================================================
def _leg(name, status, blocking, exit_code):
    return LegOutcome(name=name, status=status, blocking=blocking, exit_code=exit_code)


class TestAggregateExitCode:
    def test_all_pass_is_zero(self):
        outcomes = [
            _leg("smoke", "pass", True, 0),
            _leg("editmode", "pass", True, 0),
            _leg("playmode", "pass", False, 0),
        ]
        assert aggregate_exit_code(outcomes) == 0

    def test_editmode_fail_yields_1(self):
        outcomes = [
            _leg("smoke", "pass", True, 0),
            _leg("editmode", "fail", True, 1),
        ]
        assert aggregate_exit_code(outcomes) == 1

    def test_smoke_bridge_unreachable_is_2(self):
        outcomes = [
            _leg("smoke", "error", True, 2),
        ]
        assert aggregate_exit_code(outcomes) == 2

    def test_smoke_2_dominates_editmode_1(self):
        """Setup/infra severity (2) dominates a real test regression (1)."""
        outcomes = [
            _leg("smoke", "error", True, 2),
            _leg("editmode", "fail", True, 1),
        ]
        assert aggregate_exit_code(outcomes) == 2

    def test_playmode_nonblocking_fail_does_not_raise_code(self):
        """The composite scenario from the task: smoke bridge-unreachable=2,
        editmode fail=1, playmode non-blocking fail. The non-blocking PlayMode
        leg must never raise the top-level code; severity ordering keeps 2."""
        outcomes = [
            _leg("smoke", "error", True, 2),
            _leg("editmode", "fail", True, 1),
            _leg("playmode", "fail", False, 1),  # non-blocking
        ]
        assert aggregate_exit_code(outcomes) == 2

    def test_playmode_nonblocking_fail_alone_is_zero(self):
        outcomes = [
            _leg("smoke", "pass", True, 0),
            _leg("editmode", "pass", True, 0),
            _leg("playmode", "fail", False, 1),  # non-blocking -> swallowed
        ]
        assert aggregate_exit_code(outcomes) == 0

    def test_strict_playmode_blocking_fail_yields_1(self):
        """Under --strict-playmode the leg is blocking and a failure raises 1."""
        outcomes = [
            _leg("smoke", "pass", True, 0),
            _leg("editmode", "pass", True, 0),
            _leg("playmode", "fail", True, 1),  # blocking via --strict-playmode
        ]
        assert aggregate_exit_code(outcomes) == 1

    def test_compile_fatal_3_dominates_test_fail_1(self):
        outcomes = [
            _leg("editmode", "fail", True, 3),  # compile fatal
            _leg("playmode", "fail", False, 1),
        ]
        assert aggregate_exit_code(outcomes) == 3

    def test_license_4_dominates_compile_3(self):
        outcomes = [
            _leg("editmode", "fail", True, 3),
            _leg("smoke", "error", True, 4),
        ]
        assert aggregate_exit_code(outcomes) == 4

    def test_failing_leg_without_explicit_code_defaults_to_1(self):
        outcomes = [_leg("editmode", "fail", True, 0)]
        assert aggregate_exit_code(outcomes) == 1


# ===========================================================================
# merge_junit: well-formed merged <testsuites>
# ===========================================================================
class TestMergeJUnit:
    def test_merge_produces_wellformed_testsuites(self):
        suites = [
            JUnitSuite(
                name="smoke",
                cases=[JUnitCase(name="ping", time_s=0.1)],
            ),
            JUnitSuite(
                name="editmode",
                cases=[
                    JUnitCase(name="t_pass", time_s=0.5),
                    JUnitCase(name="t_fail", time_s=0.2, failure="AssertionError: boom"),
                    JUnitCase(name="t_skip", time_s=0.0, skipped=True),
                ],
            ),
        ]
        tree = merge_junit(suites)
        root = tree.getroot()
        assert root.tag == "testsuites"

        # Roundtrip through serialization to prove it is well-formed XML.
        serialized = ET.tostring(root, encoding="unicode")
        reparsed = ET.fromstring(serialized)
        assert reparsed.tag == "testsuites"

        # Aggregate counts on the root.
        assert root.get("tests") == "4"
        assert root.get("failures") == "1"
        assert root.get("skipped") == "1"

        testsuite_els = root.findall("testsuite")
        assert len(testsuite_els) == 2
        names = {ts.get("name") for ts in testsuite_els}
        assert names == {"smoke", "editmode"}

        editmode = next(ts for ts in testsuite_els if ts.get("name") == "editmode")
        assert editmode.get("tests") == "3"
        assert editmode.get("failures") == "1"
        assert editmode.get("skipped") == "1"

        # The failing case carries a <failure> element with the message text.
        fail_case = next(tc for tc in editmode.findall("testcase") if tc.get("name") == "t_fail")
        fail_el = fail_case.find("failure")
        assert fail_el is not None
        assert "boom" in (fail_el.text or "")

        # The skipped case carries a <skipped/> element.
        skip_case = next(tc for tc in editmode.findall("testcase") if tc.get("name") == "t_skip")
        assert skip_case.find("skipped") is not None

    def test_merge_empty_suite_list_is_wellformed(self):
        tree = merge_junit([])
        root = tree.getroot()
        assert root.tag == "testsuites"
        assert root.get("tests") == "0"
        assert root.get("failures") == "0"
        # Roundtrips cleanly.
        ET.fromstring(ET.tostring(root, encoding="unicode"))

    def test_merge_skips_none_suites(self):
        tree = merge_junit([None, JUnitSuite(name="only", cases=[JUnitCase(name="t")])])
        root = tree.getroot()
        assert root.get("tests") == "1"
        assert len(root.findall("testsuite")) == 1

    def test_failure_message_attribute_is_capped(self):
        long_msg = "x" * 500
        tree = merge_junit([JUnitSuite(name="s", cases=[JUnitCase(name="big", failure=long_msg)])])
        fail_el = tree.getroot().find("testsuite").find("testcase").find("failure")
        # Attribute is truncated to 200 chars; full text preserved in body.
        assert len(fail_el.get("message")) == 200
        assert fail_el.text == long_msg

    def test_time_attributes_are_formatted(self):
        tree = merge_junit([JUnitSuite(name="s", cases=[JUnitCase(name="t", time_s=1.2345)])])
        ts = tree.getroot().find("testsuite")
        # Three-decimal formatting on suite + case time.
        assert ts.get("time") == "1.234" or ts.get("time") == "1.235"
        tc = ts.find("testcase")
        assert tc.get("time").count(".") == 1


# ===========================================================================
# build_arg_parser: defaults + flag parsing
# ===========================================================================
class TestBuildArgParser:
    def test_defaults(self):
        parser = build_arg_parser()
        ns = parser.parse_args([])
        assert ns.legs == "smoke,editmode,playmode"
        assert ns.project_path == lh.DEFAULT_PROJECT_PATH
        assert ns.editor is None
        assert ns.ci is False
        assert ns.reuse is False
        assert ns.keep_alive is False
        assert ns.no_warmup is False
        assert ns.strict_playmode is False
        assert ns.playmode_init_timeout == lh.DEFAULT_PLAYMODE_INIT_TIMEOUT_MS
        assert ns.editor_args == []

    def test_legs_and_project_override(self):
        parser = build_arg_parser()
        ns = parser.parse_args(["--legs", "smoke", "--project-path", "/tmp/MyProj"])
        assert ns.legs == "smoke"
        assert ns.project_path == "/tmp/MyProj"

    def test_boolean_flags(self):
        parser = build_arg_parser()
        ns = parser.parse_args(
            ["--ci", "--reuse", "--strict-playmode", "--no-warmup", "--keep-alive"]
        )
        assert ns.ci is True
        assert ns.reuse is True
        assert ns.strict_playmode is True
        assert ns.no_warmup is True
        assert ns.keep_alive is True

    def test_editor_arg_is_repeatable(self):
        parser = build_arg_parser()
        # Dash-prefixed editor args must use the --opt=value form so argparse
        # does not mistake the value for another option (this is how the
        # harness docstring's -manualLicenseFile example must be passed).
        ns = parser.parse_args(
            ["--editor-arg=-manualLicenseFile", "--editor-arg", "/root/Unity_lic.ulf"]
        )
        assert ns.editor_args == ["-manualLicenseFile", "/root/Unity_lic.ulf"]

    def test_numeric_args_are_typed(self):
        parser = build_arg_parser()
        ns = parser.parse_args(
            ["--boot-timeout", "1200", "--bridge-wait", "300", "--playmode-init-timeout", "60000"]
        )
        assert ns.boot_timeout == 1200
        assert isinstance(ns.boot_timeout, int)
        assert ns.bridge_wait == 300
        assert ns.playmode_init_timeout == 60000


# ===========================================================================
# parse_legs: ordered, de-duplicated, allow-listed (supporting helper)
# ===========================================================================
class TestParseLegs:
    def test_normalizes_and_dedupes(self):
        assert lh.parse_legs("smoke, EditMode ,smoke,playmode") == ["smoke", "editmode", "playmode"]

    def test_drops_unknown_legs(self):
        assert lh.parse_legs("smoke,bogus,editmode") == ["smoke", "editmode"]

    def test_empty_string_is_empty_list(self):
        assert lh.parse_legs("") == []


# ===========================================================================
# compile_probe: must read read_console entries from the bare-list "data"
# envelope. Regression: the exit-3 compile gate was dead because it only looked
# under "items"/"result", so a real `error CS0103` slipped through as ok.
# ===========================================================================
class TestConsoleEntriesAndCompileProbe:
    def test_console_entries_bare_list_under_data(self):
        resp = {
            "success": True,
            "message": "1 entry",
            "data": [{"type": "Error", "message": "Assets/X.cs(1,1): error CS0103: bad"}],
        }
        entries = lh._console_entries(resp)
        assert isinstance(entries, list) and len(entries) == 1

    def test_console_entries_paging_items_under_data(self):
        resp = {"success": True, "data": {"items": [{"message": "info"}], "next_cursor": 5}}
        assert lh._console_entries(resp) == [{"message": "info"}]

    def test_console_entries_result_wrapped(self):
        resp = {"result": {"success": True, "data": [{"message": "x"}]}}
        assert lh._console_entries(resp) == [{"message": "x"}]

    def test_compile_probe_detects_cs_error(self):
        def fake_send(cmd, params, **kw):
            assert cmd == "read_console"
            return {
                "success": True,
                "message": "1 error",
                "data": [
                    {"type": "Error", "message": "Assets/Foo.cs(10,5): error CS0103: 'X' not found"}
                ],
            }

        assert lh.compile_probe("inst@hash", 1, 50, send=fake_send) is False

    def test_compile_probe_clean_project(self):
        def fake_send(cmd, params, **kw):
            return {"success": True, "message": "0 errors", "data": []}

        assert lh.compile_probe("inst@hash", 1, 50, send=fake_send) is True

    def test_compile_probe_inconclusive_does_not_block(self):
        # An errored probe is inconclusive -> treated as compiles-OK (do not block).
        def fake_send(cmd, params, **kw):
            return {"success": False, "error": "boom"}

        assert lh.compile_probe("inst@hash", 1, 50, send=fake_send) is True


# ===========================================================================
# _start_utf: the tests_running back-off must fire BEFORE the _ok() gate.
# Regression: the success:false ErrorResponse was rejected by _ok() first, so a
# transient "tests already running" was misreported as a hard start failure.
# ===========================================================================
class TestStartUtfTestsRunning:
    def test_retries_on_tests_running_then_succeeds(self, monkeypatch):
        monkeypatch.setattr(lh.time, "sleep", lambda *_a, **_k: None)
        calls = {"n": 0}

        def fake_send(cmd, params, **kw):
            if cmd == "get_compile_job":
                return {"success": True, "data": {}}
            calls["n"] += 1
            if calls["n"] == 1:
                return {
                    "success": False,
                    "error": "tests_running",
                    "data": {"retry_after_ms": 10, "test_job_created": False},
                }
            return {"success": True, "data": {"job_id": "J42"}}

        job_id, _ = lh._start_utf(fake_send, "EditMode", "inst@hash", 120000, 1, 50)
        assert job_id == "J42"
        assert calls["n"] == 2  # retried exactly once

    def test_exhausts_after_persistent_tests_running(self, monkeypatch):
        monkeypatch.setattr(lh.time, "sleep", lambda *_a, **_k: None)
        calls = {"n": 0}

        def fake_send(cmd, params, **kw):
            if cmd == "get_compile_job":
                return {"success": True, "data": {}}
            calls["n"] += 1
            return {
                "success": False,
                "error": "tests_running",
                "data": {"retry_after_ms": 1, "test_job_created": False},
            }

        job_id, marker = lh._start_utf(fake_send, "EditMode", "inst@hash", None, 1, 50)
        assert job_id is None
        assert calls["n"] == 5  # bounded retry budget
        assert "exhausted" in str(marker)

    def test_hard_start_failure_returns_immediately(self):
        def fake_send(cmd, params, **kw):
            return {"success": False, "error": "bridge_down"}

        job_id, _ = lh._start_utf(fake_send, "EditMode", "inst@hash", None, 1, 50)
        assert job_id is None

    def test_success_returns_job_id(self):
        def fake_send(cmd, params, **kw):
            if cmd == "get_compile_job":
                return {"success": True, "data": {}}
            assert params.get("initTimeout") == 120000
            return {"success": True, "data": {"job_id": 7}}

        job_id, _ = lh._start_utf(fake_send, "PlayMode", "inst@hash", 120000, 1, 50)
        assert job_id == "7"


# ===========================================================================
# UTF poll/start transport resilience. Regression: a live EditMode run blocks
# Unity's main thread, so get_test_job times out mid-run; the poll/start loops
# must treat a raised transport error as non-terminal, not crash the harness.
# ===========================================================================
@pytest.mark.parametrize("now", [0.8, 1.0, 1.5])
def test_smoke_admission_uses_only_remaining_budget(monkeypatch, tmp_path, now):
    calls = []
    monkeypatch.setattr(lh.time, "monotonic", lambda: now)

    def run(*args, **kwargs):
        calls.append(kwargs["timeout"])
        raise lh.subprocess.TimeoutExpired("smoke", kwargs["timeout"])

    monkeypatch.setattr(lh.subprocess, "run", run)
    result = lh.run_smoke_leg("A", tmp_path / "smoke.xml", 1, 0, deadline=1.0)
    assert result.exit_code != 0
    assert calls == ([pytest.approx(0.2)] if now < 1 else [])


@pytest.mark.parametrize("command", [None, "get_test_job", "run_tests"])
def test_pinned_legacy_bridge_poll_retries_only_its_read(monkeypatch, command):
    seen = []
    monkeypatch.setattr(lh.time, "sleep", lambda *_: None)

    def legacy(cmd, params, *, instance_id, max_retries, retry_ms, retry_on_reload):
        seen.append((cmd, params.get("job_id")))
        if len(seen) == 1:
            return {
                "success": False,
                "data": {
                    "reason": "outcome_unknown",
                    "cause": "timeout",
                    **({"command": command} if command else {}),
                },
            }
        return {
            "success": True,
            "data": {"job_id": "A", "status": "cancelled", "result": {"hint": "retry"}},
        }

    result = lh._poll_utf(legacy, "A", "Editor", lh.time.monotonic() + 5, 0, 0)
    assert seen == [("get_test_job", "A")] * (1 if command == "run_tests" else 2)
    assert result.get("success") is (command != "run_tests")


def test_legacy_start_never_uses_diagnostic_job_id(monkeypatch):
    monkeypatch.setattr(lh, "_utf_source", lambda *args: None)

    def legacy(cmd, params, *, instance_id, max_retries, retry_ms, retry_on_reload):
        return {"success": True, "data": {"status": "running"}, "diagnostics": {"job_id": "B"}}

    assert lh._start_utf(legacy, "EditMode", "Editor", None, 0, 0)[0] is None


@pytest.mark.parametrize("success", [True, False])
def test_diagnostic_refusal_never_replays_a_start(monkeypatch, success):
    calls = []
    monkeypatch.setattr(lh, "_utf_source", lambda *args: None)

    def send(cmd, params, **kwargs):
        calls.append(cmd)
        return {
            "success": success,
            "data": {"job_id": "A"} if success else {"reason": "outcome_unknown"},
            "diagnostics": {"error": "tests_running", "test_job_created": False},
        }

    job, _ = lh._start_utf(send, "EditMode", "Editor", None, 1, 50)
    assert job == ("A" if success else None)
    assert calls == ["run_tests"]


class TestUtfTransportResilience:
    def test_poll_tolerates_timeout_then_returns_terminal(self, monkeypatch):
        monkeypatch.setattr(lh.time, "sleep", lambda *_a, **_k: None)
        calls = {"n": 0}

        def fake_send(cmd, params, **kw):
            calls["n"] += 1
            if calls["n"] <= 3:
                raise TimeoutError("Timeout receiving Unity response")
            return {
                "success": True,
                "data": {
                    "job_id": "J1",
                    "status": "succeeded",
                    "result": {"summary": {"total": 2, "passed": 2}},
                },
            }

        terminal = lh._poll_utf(fake_send, "J1", "inst@hash", lh.time.monotonic() + 1000, 8, 50)
        assert lh._dig(terminal, "status") == "succeeded"
        assert calls["n"] == 4  # 3 timeouts tolerated, then terminal

    def test_poll_wedges_after_deadline_without_crashing(self, monkeypatch):
        monkeypatch.setattr(lh.time, "sleep", lambda *_a, **_k: None)

        def fake_send(cmd, params, **kw):
            raise TimeoutError("editor unresponsive")

        terminal = lh._poll_utf(fake_send, "J1", "inst@hash", lh.time.monotonic() + 0.3, 8, 50)
        assert isinstance(terminal, dict) and terminal.get("_wedge") is True
        outcome = lh._outcome_from_terminal("editmode", "EditMode", terminal, True)
        assert "J1" in outcome.detail and "J1" in outcome.junit_suite.cases[0].failure

    def test_start_recovers_bound_id_without_resubmitting_after_transport_exception(
        self, monkeypatch
    ):
        monkeypatch.setattr(lh.time, "sleep", lambda *_a, **_k: None)
        calls = {"n": 0}

        def fake_send(cmd, params, **kw):
            if cmd == "get_compile_job":
                return {
                    "success": True,
                    "source_freshness": {
                        "status": "observed_current",
                        "source_token": "a" * 64,
                        "test_job_identity": True,
                        "session_id": "owned",
                    },
                }
            calls["n"] += 1
            calls["job_id"] = params["mode"]["job_id"]
            raise TimeoutError("transient")

        job_id, _ = lh._start_utf(fake_send, "EditMode", "inst@hash", None, 8, 50)
        assert job_id == calls["job_id"]
        assert calls["n"] == 1


class TestEditorDiagnostics:
    def test_docker_reads_editor_file_instead_of_stdout(self, monkeypatch):
        from types import SimpleNamespace

        calls = []

        def run(argv, **kwargs):
            calls.append(argv)
            assert kwargs["timeout"] == 10
            return SimpleNamespace(returncode=0, stdout="Scene(s) Have Been Modified\n", stderr="")

        monkeypatch.setattr(lh, "_run_docker", run)
        launcher = lh.DockerLauncher(SimpleNamespace())
        handle = lh.Handle(container="owned-editor", log_path="/root/.config/unity3d/Editor.log")
        assert "Scene(s)" in launcher.tail_log(handle, 30)
        assert calls == [["docker", "exec", "owned-editor", "tail", "-n", "30", handle.log_path]]

    def test_docker_falls_back_to_startup_stdout_when_file_is_missing(self, monkeypatch):
        from types import SimpleNamespace

        calls = []

        def run(argv, **kwargs):
            calls.append(argv)
            if argv[1] == "exec":
                return SimpleNamespace(returncode=1, stdout="", stderr="file missing")
            return SimpleNamespace(returncode=0, stdout="Editor startup failed", stderr="")

        monkeypatch.setattr(lh, "_run_docker", run)
        launcher = lh.DockerLauncher(SimpleNamespace())
        handle = lh.Handle(container="owned-editor", log_path="/root/Editor.log")
        assert launcher.tail_log(handle, 30) == "Editor startup failed"
        assert calls[-1] == ["docker", "logs", "--tail", "30", "owned-editor"]

    def test_snapshot_keeps_diagnostics_but_omits_credentials(self, tmp_path, capsys):
        from types import SimpleNamespace

        raw = (
            "Scene(s) Have Been Modified\n"
            "Serial number assigned to: 'private-serial'\n"
            "password = private-password\n"
            "Connected account developer@example.com\n"
        )
        launcher = SimpleNamespace(tail_log=lambda *_args: raw)
        lh.preserve_editor_diagnostics(launcher, lh.Handle(), tmp_path, "editmode")
        saved = (tmp_path / "unity-editor-editmode.log").read_text(encoding="utf-8")
        output = capsys.readouterr().out
        for text in (saved, output):
            assert "Scene(s) Have Been Modified" in text
            assert "[REDACTED]" in text
            assert "private-serial" not in text
            assert "private-password" not in text
            assert "developer@example.com" not in text

    def test_first_failure_is_captured_before_relaunch_and_retry(self, monkeypatch):
        from types import SimpleNamespace

        monkeypatch.setitem(
            sys.modules,
            "transport.legacy.unity_connection",
            SimpleNamespace(send_command_with_retry=lambda *_a, **_k: None),
        )
        monkeypatch.setattr(lh, "_ensure_src_on_path", lambda: None)
        monkeypatch.setattr(lh, "_ensure_clean_editmode", lambda *_a: True)
        monkeypatch.setattr(lh, "_start_utf", lambda *_a: ("job", {}))
        monkeypatch.setattr(lh.time, "sleep", lambda *_a: None)
        events = []
        attempts = iter(
            [
                lh.LegOutcome("playmode", "fail", False, "wedge", 1),
                lh.LegOutcome("playmode", "pass", False, "completed", 0),
            ]
        )
        monkeypatch.setattr(lh, "_outcome_from_terminal", lambda *_a: next(attempts))
        monkeypatch.setattr(lh, "_poll_utf", lambda *_a: events.append("poll"))

        def relaunch():
            events.append("teardown-and-relaunch")
            return "new-instance"

        outcome = lh.run_playmode_with_retry(
            "instance",
            lh.time.monotonic() + 100,
            1,
            10,
            1000,
            False,
            relaunch=relaunch,
            before_retry=lambda: events.append("snapshot"),
        )
        assert outcome.status == "pass"
        assert events == ["poll", "snapshot", "teardown-and-relaunch", "poll"]


class TestTerminalJUnit:
    def test_mixed_inconclusive_job_finishes_wait_and_preserves_junit_rows(self):
        rows = [{"fullName": "A", "state": "Passed"}, {"fullName": "B", "state": "Inconclusive"}]
        response = self.terminal(rows, 1, status="inconclusive")
        response["data"]["result"]["summary"].update(total=2, inconclusive=1)
        terminal = lh._poll_utf(
            lambda *_a, **_kw: response, "job", "editor", lh.time.monotonic() + 1, 0, 0
        )
        outcome = lh._outcome_from_terminal("editmode", "EditMode", terminal, True)
        assert outcome.exit_code == 1
        assert "1/2 EditMode tests inconclusive" == outcome.detail
        root = lh.merge_junit([outcome.junit_suite]).getroot()
        assert root.get("tests") == "2" and root.get("skipped") == "1"

    @staticmethod
    def terminal(rows, passed, failed=0, skipped=0, status="succeeded"):
        return {
            "success": True,
            "data": {
                "job_id": "job",
                "status": status,
                "result": {
                    "summary": {
                        "total": passed + failed + skipped,
                        "passed": passed,
                        "failed": failed,
                        "skipped": skipped,
                    },
                    "results": rows,
                },
            },
        }

    @pytest.mark.parametrize(
        "evidence",
        [
            {"status": "inconclusive"},
            {"progress": {"failures_capped": True}},
            {"progress": {"completed": 1, "total": 2}},
            {"completion_kind": "interrupted_by_reload"},
            {"resultState": "Failed(Child)"},
            {"resultState": "Inconclusive"},
        ],
    )
    def test_legacy_green_rows_do_not_mask_run_evidence(self, evidence):
        terminal = self.terminal([{"state": "Passed"}], 1)
        if "resultState" in evidence:
            terminal["data"]["result"]["summary"].update(evidence)
        else:
            terminal["data"].update(evidence)
        outcome = lh._outcome_from_terminal("editmode", "EditMode", terminal, True)
        assert outcome.exit_code == 1 and outcome.status == "fail"
        root = lh.merge_junit([outcome.junit_suite]).getroot()
        assert root.get("failures") == "1" and root.find(".//failure") is not None

    def test_unity_output_with_xml_control_bytes_round_trips(self):
        text = "실패\x1b[31m value \x01 & <> 😀"
        terminal = self.terminal(
            [{"state": "Failed", "fullName": text, "message": text}], 0, failed=1, status="failed"
        )
        failed = lh._outcome_from_terminal("editmode", "EditMode", terminal, True)
        suite = lh.JUnitSuite(name=text)
        suite.cases.append(lh.JUnitCase(name=text, classname=text, error=text))
        for suites in ([failed.junit_suite], [failed.junit_suite, suite]):
            root = ET.fromstring(ET.tostring(lh.merge_junit(suites).getroot(), encoding="utf-8"))
            assert root.get("failures") == "1"
            assert root.find(".//failure").text == "실패\ufffd[31m value \ufffd & <> 😀"

    def test_complete_ci_result_keeps_passes_and_qualified_ignored_tests(self):
        rows = [
            {"fullName": f"Suite.Pass{i}", "state": "Passed", "durationSeconds": 0.01}
            for i in range(1244)
        ]
        rows += [{"fullName": f"Suite.Ignore{i}", "state": "Skipped:Ignored"} for i in range(73)]
        outcome = lh._outcome_from_terminal(
            "editmode", "EditMode", self.terminal(rows, 1244, skipped=73), True
        )
        root = lh.merge_junit([outcome.junit_suite]).getroot()
        assert outcome.status == "pass"
        assert root.get("tests") == "1317"
        assert root.get("skipped") == "73"
        assert root.get("failures") == "0"
        assert len(root.findall(".//testcase/skipped")) == 73
        assert root.find(".//testcase[@name='Suite.Pass1243']") is not None

    def test_compact_nonpassing_rows_cannot_claim_complete_results(self):
        rows = [{"state": "Skipped:Ignored"} for _ in range(73)]
        outcome = lh._outcome_from_terminal(
            "editmode", "EditMode", self.terminal(rows, 1244, skipped=73), True
        )
        assert outcome.status == "fail"
        assert "do not match" in outcome.detail

    def test_failed_job_with_results_preserves_individual_failure_details(self):
        rows = [
            {"fullName": "Suite.Passed", "state": "Passed"},
            {
                "fullName": "Suite.Failed",
                "state": "Failed:Error",
                "message": "assertion",
                "stackTrace": "fixture.cs:42",
            },
            {"fullName": "Suite.Ignored", "state": "Skipped:Ignored"},
        ]
        outcome = lh._outcome_from_terminal(
            "editmode",
            "EditMode",
            self.terminal(rows, 1, failed=1, skipped=1, status="failed"),
            True,
        )
        root = lh.merge_junit([outcome.junit_suite]).getroot()
        assert outcome.status == "fail"
        assert root.get("tests") == "3"
        assert root.get("failures") == "1"
        failure = root.find(".//testcase[@name='Suite.Failed']/failure")
        assert "assertion" in failure.text and "fixture.cs:42" in failure.text

    @pytest.mark.parametrize(
        "rows,passed,skipped", [([], 0, 0), ([{"state": "Skipped:Ignored"}], 0, 1)]
    )
    def test_no_passing_test_cannot_report_success(self, rows, passed, skipped):
        outcome = lh._outcome_from_terminal(
            "editmode", "EditMode", self.terminal(rows, passed, skipped=skipped), True
        )
        assert outcome.status == "fail"
        assert "did not execute" in outcome.detail

    @pytest.mark.parametrize(
        "state, reason",
        [("Unknown", "unsupported"), ("", "unsupported"), ("Inconclusive", "disagree")],
    )
    def test_unrecognized_or_inconclusive_leaf_is_not_counted_as_a_pass(self, state, reason):
        outcome = lh._outcome_from_terminal(
            "editmode", "EditMode", self.terminal([{"state": state}], 1), True
        )
        assert outcome.status == "fail"
        assert reason in outcome.detail

    def test_row_buckets_must_match_summary(self):
        outcome = lh._outcome_from_terminal(
            "editmode", "EditMode", self.terminal([{"state": "Passed"}], 0, skipped=1), True
        )
        assert outcome.status == "fail"
        assert "disagree" in outcome.detail

    def test_initialization_failure_without_results_retains_progress_errors(self):
        response = {
            "status": "failed",
            "result": None,
            "error": "initialization timed out",
            "progress": {
                "failures_so_far": [{"full_name": "Suite.Start", "message": "callback error"}]
            },
        }
        outcome = lh._outcome_from_terminal(
            "editmode", "EditMode", {"success": True, "data": response}, True
        )
        assert outcome.status == "fail"
        assert "callback error" in outcome.junit_suite.cases[0].failure

    def test_poll_requests_complete_terminal_details(self):
        def send(command, params, **kwargs):
            assert command == "get_test_job"
            assert params["includeDetails"] is True
            return self.terminal([{"state": "Passed"}], 1)

        result = lh._poll_utf(send, "job", "instance", lh.time.monotonic() + 10, 1, 10)
        assert lh._dig(result, "status") == "succeeded"


def test_editmode_settling_uses_elapsed_budget_beyond_thirty_seconds(monkeypatch):
    from types import SimpleNamespace

    now = [0.0]
    calls = []

    def sleep(seconds):
        now[0] += seconds

    monkeypatch.setattr(
        lh, "time", SimpleNamespace(monotonic=lambda: now[0], time=lambda: 999999, sleep=sleep)
    )

    def send(*args, **kwargs):
        calls.append(now[0])
        assert args[0] == "get_editor_state"
        return {
            "success": True,
            "data": {
                "activity": {"phase": "idle"},
                "editor": {"play_mode": {"is_playing": False, "is_changing": False}},
                "tests": {"is_running": now[0] < 50},
            },
        }

    lh._ensure_clean_editmode(send, "owned", 1, 50, 90)
    assert calls and calls[-1] == 50
    assert now[0] == 50


def test_utf_poll_ignores_wall_clock_adjustment(monkeypatch):
    from types import SimpleNamespace

    monkeypatch.setattr(
        lh, "time", SimpleNamespace(monotonic=lambda: 5, time=lambda: 999999, sleep=lambda _: None)
    )
    expected = {
        "success": True,
        "data": {
            "job_id": "job",
            "status": "succeeded",
            "result": {"summary": {"total": 1, "passed": 1}},
        },
    }
    result = lh._poll_utf(lambda *args, **kwargs: expected, "job", "owned", 60, 1, 50)
    assert result == expected


def test_expired_editmode_settling_does_not_probe_or_claim_ready(monkeypatch):
    from types import SimpleNamespace

    monkeypatch.setattr(lh, "time", SimpleNamespace(monotonic=lambda: 60))

    def send(*args, **kwargs):
        raise AssertionError("No post-deadline probe")

    assert lh._ensure_clean_editmode(send, "owned", 1, 50, 60) is False


def test_expired_playmode_attempt_never_starts_or_relaunches(monkeypatch):
    from types import SimpleNamespace

    def unexpected(*args, **kwargs):
        raise AssertionError("No work may start after the overall deadline")

    monkeypatch.setitem(
        sys.modules,
        "transport.legacy.unity_connection",
        SimpleNamespace(send_command_with_retry=unexpected),
    )
    monkeypatch.setattr(lh, "_ensure_src_on_path", lambda: None)
    monkeypatch.setattr(lh, "_start_utf", unexpected)
    monkeypatch.setattr(lh, "time", SimpleNamespace(monotonic=lambda: 60))
    result = lh.run_playmode_with_retry("owned", 60, 1, 50, 120000, True, relaunch=unexpected)
    assert result.status == "fail" and "Deadline exhausted" in result.detail


@pytest.mark.parametrize("mode", ["EditMode", "PlayMode"])
@pytest.mark.parametrize("case", ["matched", "foreign", "legacy", "replacement", "conflict_marker"])
def test_utf_source_requires_the_original_editor_before_start(mode, case):
    instance = "Fixture@" + "a" * 16
    target = {"instance": instance, "generation": "3" * 32}
    calls = []

    def send(command, params, **options):
        calls.append(command)
        if command == "run_tests":
            return {"success": True, "data": {"job_id": "owned"}}
        if command == "refresh_unity":
            return {"success": True, "data": {"editor_target": {**target, "generation": "4" * 32}}}
        proof = {
            "status": "changed"
            if case == "replacement" and len(calls) == 1
            else "observed_current",
            "project_id": "project",
            "session_id": "editor",
            "source_token": "a" * 64,
            "coverage": {"complete": True},
        }
        if case == "conflict_marker":
            return {"success": True, "editor_target": None, "source_freshness": proof}
        result = {"success": True, "source_freshness": proof}
        if case == "legacy":
            result = {"success": True, "data": {}}
        if case in {"foreign", "legacy"}:
            return {"status": "success", "unity_instance": "Other@" + "b" * 16, "result": result}
        return {**result, "editor_target": target}

    job, _ = lh._start_utf(send, mode, instance, None, 0, 1)
    assert job == ("owned" if case == "matched" else None)
    assert calls == ["get_compile_job"] + {
        "matched": ["run_tests"],
        "replacement": ["refresh_unity"],
    }.get(case, [])


@pytest.mark.parametrize("mode", ["EditMode", "PlayMode"])
@pytest.mark.parametrize(
    "position", ["outer", "outer_data", "handler", "handler_data", "flat", "flat_data"]
)
@pytest.mark.parametrize(
    "marker",
    [
        {"dispatch": "unknown"},
        {"dispatch": "not_dispatched"},
        {"reason": "outcome_unknown"},
        {"execution": "not_started"},
        {},
    ],
)
def test_utf_source_checks_dispatch_before_admission(mode, position, marker):
    calls = []

    def send(command, params, **options):
        calls.append(command)
        if command == "run_tests":
            return {"success": True, "data": {"job_id": "owned"}}
        assert command == "get_compile_job"
        handler = {
            "success": True,
            "source_freshness": {
                "status": "observed_current",
                "source_token": "a" * 64,
                "project_id": "project",
                "session_id": "editor",
            },
        }
        outer = {"status": "success", "result": handler}
        frame = outer if position.startswith("outer") else handler
        if position.endswith("_data"):
            frame = frame.setdefault("data", {})
        frame.update(marker)
        # Older bridges may have already discarded the outer envelope.
        return handler if position.startswith("flat") else outer

    job, reply = lh._start_utf(send, mode, "owned", None, 0, 1)
    assert calls == ["get_compile_job"] + ([] if marker else ["run_tests"])
    assert job == (None if marker else "owned")
    if marker:
        assert reply["source_freshness"]["reason"] == "test_job_capability_unavailable"


@pytest.mark.parametrize("stage", ["initial", "import", "compile", "late", "clean"])
def test_utf_source_dispatch_preserves_only_the_previous_observation(stage):
    calls = []
    observed = "a" * 32
    requested = []

    def send(command, params, **options):
        calls.append(command)
        if command == "run_tests":
            return {"success": True, "data": {"job_id": "owned"}}
        if command == "refresh_unity":
            if params["compile"] == "request":
                requested.append(params["compile_id"])
                return {
                    "success": True,
                    "dispatch": "unknown" if stage == "compile" else "dispatched",
                }
            if stage == "import":
                return {"success": True, "data": {"dispatch": "not_dispatched"}}
            return {"success": True}
        assert command == "get_compile_job"
        data = {
            "schema_version": "unity-mcp/compile_job@1",
            "compile_id": params["compile_id"],
            "state": "finished",
            "outcome": "unknown",
            "reason": "result_unavailable",
        }
        if stage in ("initial", "clean"):
            if stage == "initial":
                data["dispatch"] = "unknown"
            return {"success": True, "data": data}
        reply = {
            "success": True,
            "source_freshness": {
                "status": "observed_current" if requested else "changed",
                "project_id": "project",
                "session_id": "editor",
                "compile_id": "d" * 32 if requested else observed,
                "coverage": {"complete": True},
                "source_token": "c" * 64,
            },
        }
        if requested and stage == "late":
            reply["data"] = {"reason": "outcome_unknown"}
        return reply

    job, reply = lh._start_utf(send, "EditMode", "owned", None, 0, 1)
    if stage == "clean":
        assert calls == ["get_compile_job", "run_tests"] and job == "owned"
        return
    assert job is None
    expected = ["get_compile_job", "refresh_unity"] * 2 + ["get_compile_job"]
    assert calls == expected[: {"initial": 1, "import": 2, "compile": 4, "late": 5}[stage]]
    evidence = reply["source_freshness"]
    assert evidence.get("compile_id") == (None if stage == "initial" else observed)
    assert evidence.get("requested_compile_id") == (requested[0] if stage == "late" else None)
    assert evidence.get("unconfirmed_compile_id") == (requested[0] if stage == "compile" else None)


def test_cold_utf_source_imports_and_compiles_once_before_observing_lost_job():
    from types import SimpleNamespace

    calls = []
    observed = []
    states = ["incomplete", "incomplete", "observed_current"]

    def send(command, params, **options):
        calls.append(command)
        if command == "get_compile_job":
            observed.append(params["compile_id"])
            return {
                "success": True,
                "source_freshness": {
                    "status": states.pop(0),
                    "coverage": {"complete": True},
                    "session_id": "editor",
                    "project_id": "project",
                    "source_token": "a" * 64,
                    "test_job_identity": True,
                },
            }
        if command == "refresh_unity":
            assert options["max_retries"] == 0
            if params["compile"] == "request":
                assert params["compile_id"] == observed[0]
            return {"success": True}
        assert options["max_retries"] == 0 and params["mode"]["job_session"] == "editor"
        return SimpleNamespace(
            model_dump=lambda: {
                "success": False,
                "data": {"reason": "outcome_unknown", "command": "run_tests"},
            }
        )

    job_id, _ = lh._start_utf(send, "EditMode", "owned", None, 0, 1)
    assert isinstance(job_id, str) and len(job_id) == 32
    assert len(set(observed)) == 1
    assert calls == [
        "get_compile_job",
        "refresh_unity",
        "get_compile_job",
        "refresh_unity",
        "get_compile_job",
        "run_tests",
    ]


@pytest.mark.parametrize("refreshes", [0, 1, 2])
@pytest.mark.parametrize("previous_gaps", [[], ["metadata_limit"]])
def test_utf_reobserves_capture_interrupted_by_compilation(monkeypatch, refreshes, previous_gaps):
    monkeypatch.setattr(lh.time, "sleep", lambda _seconds: None)
    calls = []
    source = {
        "project_id": "project",
        "session_id": "editor",
        "source_token": "a" * 64,
        "test_job_identity": True,
    }
    observations = iter(
        [{"status": "changed", "coverage": {"complete": True}}] * refreshes
        + [
            {
                "status": "incomplete",
                "reason": "compilation_started",
                "coverage": {"complete": False, "reasons": previous_gaps},
            },
            {"status": "observed_current"},
        ]
    )
    deadline = lh.time.monotonic() + 4

    def send(command, params, **options):
        assert options["deadline"] == deadline and options["instance_id"] == "owned"
        calls.append((command, params))
        if command == "get_compile_job":
            return {"success": True, "source_freshness": {**source, **next(observations)}}
        assert options["max_retries"] == 0
        if command == "refresh_unity":
            return {"success": True}
        assert params["mode"]["job_session"] == "editor"
        assert params["source_token"] == source["source_token"]
        return {"success": True, "data": {"job_id": params["mode"]["job_id"]}}

    job_id, _ = lh._start_utf(send, "EditMode", "owned", None, 0, 1, deadline)

    assert job_id is not None
    assert [command for command, _ in calls] == ["get_compile_job", "refresh_unity"] * refreshes + [
        "get_compile_job",
        "get_compile_job",
        "run_tests",
    ]
    assert len({params["compile_id"] for _, params in calls if "compile_id" in params}) == 1


@pytest.mark.parametrize(
    "next_observation",
    ["fresh_limit", "replacement", "legacy_replacement", "deadline", "read_timeout"],
)
def test_utf_compilation_reobservation_refuses_without_another_write(monkeypatch, next_observation):
    from types import SimpleNamespace

    clock = [0.0]
    monkeypatch.setattr(
        lh,
        "time",
        SimpleNamespace(
            monotonic=lambda: clock[0],
            sleep=lambda seconds: clock.__setitem__(0, clock[0] + seconds),
        ),
    )
    calls = []
    observed_compile = "a" * 32
    source = {"project_id": "project", "session_id": "editor", "compile_id": observed_compile}
    deadline = 0.15

    def send(command, params, **options):
        assert options["deadline"] == deadline and command == "get_compile_job"
        calls.append(params["compile_id"])
        state = {
            **source,
            "status": "incomplete",
            "reason": "compilation_started",
            "coverage": {"complete": False, "reasons": ["metadata_limit"]},
        }
        if len(calls) == 2 and next_observation == "fresh_limit":
            state["reason"] = "coverage_incomplete"
        if len(calls) == 2 and next_observation == "replacement":
            state["session_id"] = "another-editor"
        if len(calls) == 2 and next_observation == "legacy_replacement":
            return {"success": True, "data": {}}
        if len(calls) == 2 and next_observation == "read_timeout":
            clock[0] = deadline
            raise TimeoutError()
        return {"success": True, "source_freshness": state}

    job_id, response = lh._start_utf(send, "EditMode", "owned", None, 0, 1, deadline)

    assert job_id is None
    assert len(calls) == 2 and len(set(calls)) == 1
    evidence = response["source_freshness"]
    if next_observation in ("deadline", "read_timeout"):
        assert clock[0] == deadline
        assert evidence["reason"] == "source_admission_deadline"
        assert evidence["last_observed_reason"] == "compilation_started"
        assert evidence["compile_id"] == observed_compile
        assert "requested_compile_id" not in evidence
    elif next_observation == "fresh_limit":
        assert evidence["reason"] == "coverage_incomplete"
    else:
        assert evidence["reason"] == "editor_identity_changed"


@pytest.mark.parametrize(
    "finish",
    [
        "read_timeout",
        "lost_ack",
        "connection_lost",
        "response_unknown",
        "native_unknown",
        "refused",
        "not_queued",
        "accepted_goal",
        "expired_before_send",
    ],
)
def test_utf_leg_reports_timed_out_compilation_without_losing_issued_id(monkeypatch, finish):
    from types import SimpleNamespace
    from uuid import UUID

    clock = [0.0]
    monkeypatch.setattr(
        lh,
        "time",
        SimpleNamespace(
            monotonic=lambda: clock[0],
            sleep=lambda seconds: clock.__setitem__(0, clock[0] + seconds),
        ),
    )
    requested, observed = "b" * 32, "a" * 32
    monkeypatch.setattr(lh.uuid, "uuid4", lambda: UUID(requested))
    calls = []

    def send(command, params, **options):
        assert options["deadline"] == 0.1 and options["max_retries"] == 0
        calls.append(command)
        if command == "refresh_unity":
            if params["compile"] == "request":
                assert params["compile_id"] == requested
                if finish == "lost_ack":
                    clock[0] = 0.1
                    raise TimeoutError()
                if finish == "connection_lost":
                    raise ConnectionError("compile reply was lost")
                if finish == "response_unknown":
                    clock[0] = 0.1
                    return {
                        "success": False,
                        "hint": "inspect_state_before_retry",
                        "data": {"reason": "outcome_unknown"},
                    }
                if finish == "native_unknown":
                    return {
                        "success": False,
                        "data": {
                            "compilation": {
                                "compile_id": requested,
                                "reason": "compilation_trigger_outcome_unknown",
                            }
                        },
                    }
                if finish == "refused":
                    return {
                        "status": "success",
                        "result": {"success": False, "data": {"dispatch": "not_dispatched"}},
                    }
                if finish == "not_queued":
                    return {"success": True, "data": {"compile_requested": False}}
                if finish == "accepted_goal":
                    return {
                        "success": True,
                        "data": {"compile_requested": False, "compilation_goal_satisfied": True},
                    }
            return {"success": True}
        assert command == "get_compile_job" and params["compile_id"] == requested
        complete = len(calls) < 5
        return {
            "success": True,
            "source_freshness": {
                "project_id": "project",
                "session_id": "editor",
                "status": "changed" if complete else "pending",
                "reason": "pending_compilation" if not complete else "inputs_changed",
                "compile_id": observed,
                "requested_compile_id": "d" * 32,
                "unconfirmed_compile_id": "d" * 32,
                "last_observed_reason": "forged_reason",
                "coverage": {"complete": complete},
            },
        }

    bridge = SimpleNamespace(send_command_with_retry=send)
    monkeypatch.setitem(sys.modules, "transport.legacy.unity_connection", bridge)
    if finish == "expired_before_send":
        bounded_send = lh._bounded_send

        def expires_at_dispatch(sender, command, params, **options):
            if command == "refresh_unity" and params["compile"] == "request":
                clock[0] = 0.1
            return bounded_send(sender, command, params, **options)

        monkeypatch.setattr(lh, "_bounded_send", expires_at_dispatch)
    result = lh.run_utf_leg("EditMode", "owned", True, 0.1, 0, 1)

    expected = ["get_compile_job", "refresh_unity", "get_compile_job"]
    if finish != "expired_before_send":
        expected.append("refresh_unity")
    if finish in ("read_timeout", "accepted_goal"):
        expected.append("get_compile_job")
    assert calls == expected
    assert result.status == "fail"
    assert result.junit_suite.cases[0].failure == result.detail
    assert "forged_reason" not in result.detail and "d" * 32 not in result.detail
    assert f"[compile_id={observed}]" in result.detail
    if finish in ("read_timeout", "accepted_goal"):
        for marker in (
            "source_admission_deadline",
            "last_observed_reason=pending_compilation",
            f"[requested_compile_id={requested}]",
        ):
            assert marker in result.detail
    elif finish in ("refused", "not_queued", "expired_before_send"):
        reason = (
            "source_admission_deadline"
            if finish == "expired_before_send"
            else "refresh_not_confirmed"
        )
        assert reason in result.detail
        assert requested not in result.detail
    else:
        assert "refresh_outcome_unknown" in result.detail
        assert f"[unconfirmed_compile_id={requested}]" in result.detail
        assert "requested_compile_id" not in result.detail


@pytest.mark.parametrize(
    ("terminal", "issue_compile"),
    [
        ("compile_failed", True),
        ("compile_failed", False),
        ("changed", True),
        ("incomplete", True),
        ("unavailable", True),
        ("connection_lost", True),
        ("connection_lost_after_initial_read", False),
        ("observed_current", True),
    ],
)
def test_utf_source_keeps_owned_and_observed_ids_separate(monkeypatch, terminal, issue_compile):
    from uuid import UUID

    requested, observed, forged = "b" * 32, "a" * 32, "d" * 32
    monkeypatch.setattr(lh.uuid, "uuid4", lambda: UUID(requested))
    calls = []
    changed = {
        "project_id": "project",
        "session_id": "editor",
        "compile_id": observed,
        "status": "changed",
        "reason": "inputs_changed",
        "coverage": {"complete": True},
    }
    last = {
        **changed,
        "status": terminal,
        "reason": "terminal_source_observation",
        "requested_compile_id": forged,
        "last_observed_reason": "forged_reason",
    }
    if terminal == "incomplete":
        last.pop("compile_id")  # Retain the previous identified observation.
    if terminal == "observed_current":
        last["source_token"] = "c" * 64

    def send(command, params, **options):
        calls.append(command)
        if command == "refresh_unity":
            assert options["max_retries"] == 0
            if params["compile"] == "request":
                assert params["compile_id"] == requested
            return {"success": True}
        assert command == "get_compile_job" and params["compile_id"] == requested
        if terminal == "connection_lost_after_initial_read" and len(calls) > 2:
            raise ConnectionError("editor disconnected")
        if issue_compile and len(calls) < 5 or terminal == "connection_lost_after_initial_read":
            return {"success": True, "source_freshness": changed}
        if terminal == "connection_lost":
            raise ConnectionError("editor disconnected")
        return {"success": True, "source_freshness": last}

    if terminal == "observed_current":
        freshness = lh._utf_source(send, "owned", 0, 1, lh.time.monotonic() + 10)
        assert freshness["source_token"] == "c" * 64
    else:
        job, response = lh._start_utf(send, "EditMode", "owned", None, 0, 1)
        assert job is None and response["error"] == "source_freshness_required"
        freshness = response["source_freshness"]
    assert calls == ["get_compile_job"] + ["refresh_unity", "get_compile_job"] * (
        2 if issue_compile else int(terminal == "connection_lost_after_initial_read")
    )
    assert freshness["compile_id"] == observed
    assert freshness.get("requested_compile_id") == (requested if issue_compile else None)
    assert "unconfirmed_compile_id" not in freshness
    assert freshness.get("last_observed_reason") != "forged_reason"
    assert (
        last["requested_compile_id"] == forged and last["last_observed_reason"] == "forged_reason"
    )
    if terminal.startswith("connection_lost"):
        assert freshness["reason"] == "source_observation_unavailable"
        assert freshness["last_observed_reason"] == "inputs_changed"


@pytest.mark.parametrize(
    "marker",
    [
        {"test_job_created": False},
        {"dispatch": "not_dispatched"},
        {"reason": "command_not_dispatched"},
    ],
)
@pytest.mark.parametrize("owned", [False, True])
@pytest.mark.parametrize("wrapped", [False, True])
def test_contradictory_start_cannot_grant_harness_ownership(monkeypatch, marker, owned, wrapped):
    source = {"status": "observed_current", "source_token": "token", "session_id": "owned"}
    monkeypatch.setattr(lh, "_utf_source", lambda *args: {**source, "test_job_identity": owned})
    sent = []

    def send(command, params, **kwargs):
        assert command == "run_tests"
        sent.append(params["mode"]["job_id"] if owned else None)
        data = {"job_id": sent[0] or "foreign"}
        if wrapped:
            return {"status": "success", "data": marker, "result": {"success": True, "data": data}}
        return {"success": True, "data": {**data, **marker}}

    actual, reply = lh._start_utf(send, "EditMode", "owned", None, 0, 0)
    assert len(sent) == 1 and actual is None  # The leg must not automatically poll.
    assert reply["error"] == "test_start_not_confirmed"
    assert "foreign" not in str(reply)
    if owned:
        assert reply["data"]["next_read"]["job_id"] == sent[0]
        assert sent[0] in lh._message(reply)


@pytest.mark.parametrize("mode", ["EditMode", "PlayMode"])
@pytest.mark.parametrize("owned", [True, False])
@pytest.mark.parametrize(
    "outer",
    [
        {},
        {"status": "error"},
        {"error": "rejected"},
        {"isError": True},
        {"_mcp_status": "pending"},
        {"success": False},
        {"success": True},
        {"success": False, "error": "rejected"},
        {"data": {"reason": "outcome_unknown", "command": "run_tests"}},
        {"data": {"dispatch": "dispatched", "phase": "result_delivery", "outcome": "unknown"}},
        {"data": {"test_job_created": True}},
        {"test_job_created": True},
        {"job_id": "foreign"},
        {"data": {"job_id": "foreign"}},
        {"dispatch": "unknown"},
        {"data": {"dispatch": "unknown"}},
        *(
            {layer: marker}
            for layer in ("data", "handler", "handler_data")
            for marker in (
                {"started": True},
                {"retry_safe": False},
                {"execution_receipt": {"status": "not_dispatched"}},
                {"execution": "unknown"},
                {"execution": "completed", "native_resume_state": "completed", "retry_safe": False},
            )
        ),
    ],
)
def test_only_clean_busy_allows_second_harness_start(monkeypatch, mode, owned, outer):
    source = {"status": "observed_current", "source_token": "token", "session_id": "owned"}
    monkeypatch.setattr(lh, "_utf_source", lambda *args: {**source, "test_job_identity": owned})
    waits = []
    monkeypatch.setattr(lh.time, "sleep", waits.append)
    sent = []

    def send(command, params, **kwargs):
        assert command == "run_tests" and kwargs["max_retries"] == 0
        sent.append(params["mode"]["job_id"] if owned else None)
        if len(sent) > 1:
            return {"success": True, "data": {"job_id": sent[0] or "legacy"}}
        busy = {
            "success": False,
            "error": "tests_running",
            "data": {"test_job_created": False, "retry_after_ms": 1},
        }
        if "handler" in outer:
            busy.update(outer["handler"])
        if "handler_data" in outer:
            busy["data"].update(outer["handler_data"])
        return {
            "status": "success",
            "result": busy,
            **{k: v for k, v in outer.items() if not k.startswith("handler")},
        }

    job, reply = lh._start_utf(send, mode, "editor", None, 2, 50)
    if not outer:
        assert sent == [sent[0], sent[0]] and waits == [0.001]
        assert job == (sent[0] or "legacy")
        return
    assert len(sent) == 1 and job is None and not waits
    assert reply["error"] == "test_start_not_confirmed"
    if owned:
        assert reply["data"]["job_id"] == reply["data"]["next_read"]["job_id"] == sent[0]
        assert sent[0] in lh._message(reply)
    else:
        assert reply["data"] == {"ownership": "unavailable", "unity_instance": "editor"}


@pytest.mark.parametrize("mode", ["EditMode", "PlayMode"])
@pytest.mark.parametrize("owned", [True, False])
@pytest.mark.parametrize("wrapped", [True, False])
def test_addressed_busy_diagnostic_is_never_retry_permission(monkeypatch, mode, owned, wrapped):
    source = {"status": "observed_current", "source_token": "token", "session_id": "owned"}
    monkeypatch.setattr(lh, "_utf_source", lambda *args: {**source, "test_job_identity": owned})
    waits = []
    monkeypatch.setattr(lh.time, "sleep", waits.append)
    sent = []
    busy = {
        "success": False,
        "error": "tests_running",
        "data": {"test_job_created": False, "job_id": "occupied"},
    }

    def send(command, params, **kwargs):
        sent.append(command)
        return {"status": "success", "result": busy} if wrapped else busy

    job, reply = lh._start_utf(send, mode, "editor", None, 2, 50)
    assert sent == ["run_tests"] and job is None and not waits and reply == busy


@pytest.mark.parametrize("mode", ["EditMode", "PlayMode"])
@pytest.mark.parametrize("owned", [True, False])
@pytest.mark.parametrize("wrapped", [True, False])
@pytest.mark.parametrize("error", ["unsupported_native_test_control", "tests_running"])
@pytest.mark.parametrize("conflict", ["created", "unknown_dispatch", "unknown_dispatch_data"])
def test_conflicting_handler_refusal_never_authorizes_another_start(
    monkeypatch, mode, owned, wrapped, error, conflict
):
    source = {"status": "observed_current", "source_token": "token", "session_id": "owned"}
    monkeypatch.setattr(lh, "_utf_source", lambda *args: {**source, "test_job_identity": owned})
    waits = []
    monkeypatch.setattr(lh.time, "sleep", waits.append)
    sent = []

    def send(command, params, **kwargs):
        assert command == "run_tests" and kwargs["max_retries"] == 0
        sent.append(params["mode"]["job_id"] if owned else None)
        failure = {"success": False, "error": error}
        if error == "tests_running":
            failure["data"] = {"test_job_created": False, "retry_after_ms": 1}
        if conflict == "created":
            failure["test_job_created"] = True
        elif conflict == "unknown_dispatch":
            failure["dispatch"] = "unknown"
        else:
            failure.setdefault("data", {})["dispatch"] = "unknown"
        return {"status": "success", "result": failure} if wrapped else failure

    job, reply = lh._start_utf(send, mode, "editor", None, 2, 50)
    assert len(sent) == 1 and job is None and not waits
    assert reply["error"] == "test_start_not_confirmed"
    if owned:
        assert reply["data"]["job_id"] == reply["data"]["next_read"]["job_id"] == sent[0]
    else:
        assert reply["data"] == {"ownership": "unavailable", "unity_instance": "editor"}


@pytest.mark.parametrize(
    "outer",
    [{"error": "rejected"}, {"status": "error"}, {"isError": True}, {"_mcp_status": "pending"}],
)
def test_harness_keeps_manual_recovery_on_failed_transport(monkeypatch, outer):
    source = {
        "status": "observed_current",
        "source_token": "token",
        "session_id": "owned",
        "test_job_identity": True,
    }
    monkeypatch.setattr(lh, "_utf_source", lambda *args: source)
    sent = []

    def send(command, params, **kwargs):
        assert command == "run_tests"
        sent.append(params["mode"]["job_id"])
        return {
            "status": "success",
            **outer,
            "result": {"success": True, "data": {"job_id": sent[0]}},
        }

    job, reply = lh._start_utf(send, "EditMode", "owned", None, 0, 0)
    assert len(sent) == 1 and job is None
    assert reply["data"]["job_id"] == reply["data"]["next_read"]["job_id"] == sent[0]
    assert reply["data"]["unity_instance"] == "owned"


@pytest.mark.parametrize("mode", ["EditMode", "PlayMode"])
@pytest.mark.parametrize(
    "layer", [None, "handler", "data", "bare", "status_error", "status_success"]
)
def test_unknown_dispatch_prevents_polling_a_synchronous_start_error(monkeypatch, mode, layer):
    from types import SimpleNamespace

    source = {"status": "observed_current", "session_id": "owned", "test_job_identity": True}
    monkeypatch.setattr(lh, "_utf_source", lambda *args: {**source, "source_token": "token"})
    calls = []
    submitted = []

    def send(command, params, **kwargs):
        calls.append(command)
        if command == "get_test_job":
            result = TestTerminalJUnit.terminal([{"state": "Passed"}], 1)
            result["data"]["job_id"] = params["job_id"]
            return result
        assert command == "run_tests"
        submitted.append(params["mode"]["job_id"])
        reply = {"error": "Failed to start test job: synchronous native error", "data": {}}
        if layer in {"bare", "status_error", "status_success"}:
            if layer != "bare":
                reply["status"] = layer.removeprefix("status_")
            return {**reply, "dispatch": "unknown"}
        reply["success"] = False
        if layer:
            target = reply["data"] if layer == "data" else reply
            target["dispatch"] = "unknown"
        return {"status": "success", "result": reply}

    bridge = SimpleNamespace(send_command_with_retry=send)
    monkeypatch.setitem(sys.modules, "transport.legacy.unity_connection", bridge)
    result = lh.run_utf_leg(mode, "owned", True, lh.time.monotonic() + 5, 0, 1)
    if layer is None:
        assert calls == ["run_tests", "get_test_job"] and result.status == "pass"
    else:
        assert calls == ["run_tests"] and result.status == "fail"
        assert submitted[0] in result.junit_suite.cases[0].failure


@pytest.mark.parametrize("wrapped", [False, True])
@pytest.mark.parametrize(
    "refused", [{}, {"test_job_created": False}, {"started": False}, {"execution": "not_started"}]
)
def test_synchronous_native_start_error_keeps_only_reserved_job(monkeypatch, wrapped, refused):
    monkeypatch.setattr(
        lh,
        "_utf_source",
        lambda *args: {
            "status": "observed_current",
            "source_token": "token",
            "session_id": "owned",
            "test_job_identity": True,
        },
    )
    sent = []

    def send(command, params, **kwargs):
        assert command == "run_tests" and kwargs["max_retries"] == 0
        sent.append(params["mode"]["job_id"])
        native = {
            "success": False,
            "error": "Failed to start test job: synchronous native error",
            "data": {"job_id": "foreign"},
        }
        native["data"].update(refused)
        return {"status": "success", "result": native} if wrapped else native

    actual, _ = lh._start_utf(send, "EditMode", "owned", None, 0, 0)
    assert len(sent) == 1 and actual == (None if refused else sent[0])


@pytest.mark.parametrize(
    "reply",
    [
        {"success": True, "data": {"reason": "busy"}},
        {"success": True, "data": {"status": "pending"}},
        {
            "success": True,
            "data": {"schema_version": "unity-mcp/compile_job@1", "state": "running"},
        },
        {"success": True, "source_freshness": "invalid", "data": {}},
        {"status": "error", "result": {"success": True, "data": {}}},
        {"status": "success", "result": {"error": "probe refused", "data": {}}},
        {"status": "success", "result": {"success": False, "status": "success", "data": {}}},
        {"success": True, "_mcp_status": [], "data": {}},
        {"success": True, "source_freshness": {"status": ["bad"]}},
        {
            "success": True,
            "source_freshness": {
                "status": "observed_current",
                "source_token": "t",
                "test_job_identity": True,
                "session_id": [],
            },
        },
        {"status": "success", "result": {"success": False, "data": {}}},
        {"success": True, "_mcp_status": "pending", "data": {}},
        {"status": "success", "result": {"_mcp_status": "pending"}},
    ],
)
def test_ambiguous_harness_capability_never_starts_utf(reply):
    calls = []

    def send(command, params, **kwargs):
        calls.append(command)
        return reply

    job, _ = lh._start_utf(send, "EditMode", "project", None, 1, 1)
    assert job is None and calls == ["get_compile_job"]


@pytest.mark.parametrize("observed", [None, "B", "A"])
def test_bound_harness_cancellation_is_terminal_and_foreign_success_is_discarded(observed):
    calls = []

    def send(*args, **kwargs):
        calls.append(args)
        return {
            "success": True,
            "data": {
                "job_id": observed,
                "status": "cancelled" if observed == "A" else "succeeded",
                "error": "wedge in callback",
            },
        }

    terminal = lh._poll_utf(send, "A", "editor", lh.time.monotonic() + 10, 0, 1)
    outcome = lh._outcome_from_terminal("playmode", "PlayMode", terminal, True)
    assert len(calls) == 1 and outcome.status == "fail"
    if observed == "A":
        assert outcome.terminal_status == "cancelled"
    else:
        assert (
            terminal["code"] == "job_observation_identity_mismatch"
            and terminal["data"]["job_id"] == "A"
        )


@pytest.mark.parametrize("busy", [False, True])
def test_overall_deadline_stops_first_or_retry_start(monkeypatch, busy):
    from types import SimpleNamespace

    now = [0.0]
    calls = []
    monkeypatch.setattr(
        lh,
        "time",
        SimpleNamespace(
            monotonic=lambda: now[0], sleep=lambda sec: now.__setitem__(0, now[0] + sec)
        ),
    )

    def send(command, params, **kwargs):
        calls.append(command)
        assert kwargs["deadline"] == 1.0
        if command == "get_compile_job":
            if not busy:
                now[0] = 1.5
            return {"success": True, "data": {}}
        return {
            "success": False,
            "error": "tests_running",
            "data": {"test_job_created": False, "retry_after_ms": 1500},
        }

    job, _ = lh._start_utf(send, "EditMode", "editor", None, 2, 100, 1.0)
    assert job is None
    assert calls == ["get_compile_job"] + (["run_tests"] if busy else [])


@pytest.mark.parametrize("shape", ["rejected_outer", "pending", "rejected_inner"])
def test_readiness_requires_completed_success_at_every_envelope(monkeypatch, shape):
    from types import SimpleNamespace

    now = [0.0]
    monkeypatch.setattr(
        lh,
        "time",
        SimpleNamespace(monotonic=lambda: now[0], sleep=lambda n: now.__setitem__(0, now[0] + n)),
    )
    ready = {
        "success": True,
        "data": {
            "activity": {"phase": "idle"},
            "editor": {"play_mode": {"is_playing": False, "is_changing": False}},
            "tests": {"is_running": False},
        },
    }
    reply = {"status": "success", "result": ready}
    if shape == "rejected_outer":
        reply["success"] = False
    elif shape == "pending":
        reply["_mcp_status"] = "pending"
    else:
        ready["success"] = False
    assert not lh._ensure_clean_editmode(lambda *a, **kw: reply, "editor", 0, 0, 1.0)


def test_rejected_observation_cannot_publish_foreign_junit():
    foreign = {
        "success": False,
        "data": {
            "job_id": "B",
            "status": "succeeded",
            "result": {
                "summary": {"total": 1, "passed": 1},
                "results": [{"fullName": "Foreign", "state": "Passed"}],
            },
        },
    }
    response = lh._poll_utf(lambda *a, **kw: foreign, "A", "editor", lh.time.monotonic() + 1, 0, 0)
    for value in (response, foreign):
        outcome = lh._outcome_from_terminal("leg", "EditMode", value, True)
        assert outcome.status == "fail" and all(
            case.name != "Foreign" for case in outcome.junit_suite.cases
        )


def test_harness_recovers_lost_observation_without_restarting_the_owned_job(monkeypatch):
    from types import SimpleNamespace

    now = [0.0]
    monkeypatch.setattr(
        lh,
        "time",
        SimpleNamespace(monotonic=lambda: now[0], sleep=lambda n: now.__setitem__(0, now[0] + n)),
    )
    replies = iter(
        [
            {
                "success": False,
                "hint": "inspect_state_before_retry",
                "data": {"reason": "outcome_unknown", "command": "get_test_job"},
            },
            {"success": True, "data": {"job_id": "A", "status": "succeeded"}},
        ]
    )
    calls = []

    def send(command, params, **opts):
        calls.append((command, params["job_id"]))
        return next(replies)

    terminal = lh._poll_utf(send, "A", "editor", 5, 0, 0)
    assert terminal["data"]["status"] == "succeeded"
    assert calls == [("get_test_job", "A")] * 2


def test_cancelled_bound_job_ignores_supplementary_result_from_another_job():
    reply = {
        "success": True,
        "data": {"job_id": "A", "status": "cancelled"},
        "result": {
            "job_id": "B",
            "status": "succeeded",
            "summary": {"total": 1, "passed": 1},
            "results": [{"fullName": "Foreign", "state": "Passed"}],
        },
    }
    terminal = lh._poll_utf(
        lambda *_args, **_kwargs: reply, "A", "editor", lh.time.monotonic() + 1, 0, 0
    )
    outcome = lh._outcome_from_terminal("leg", "EditMode", terminal, True)
    assert outcome.exit_code == 1 and "cancelled" in outcome.detail
    assert [case.name for case in outcome.junit_suite.cases] == ["EditMode.job"]


@pytest.mark.parametrize("layer", ["outer", "handler", "outer_data", "data"])
@pytest.mark.parametrize(
    "marker",
    [
        {"dispatch": "unknown"},
        {"dispatch": "not_dispatched"},
        {"outcome": "unknown"},
        {"execution": "not_started"},
        {"started": False},
        {"retry_safe": False},
        {"execution_receipt": {"status": "not_dispatched"}},
        {"execution": "completed", "native_resume_state": "completed"},
        {},
    ],
)
def test_utf_poll_requires_consistent_delivery(layer, marker):
    data = {"job_id": "A", "status": "succeeded"}
    handler = {"success": True, "data": data}
    outer = {"status": "success", "result": handler, "data": {}}
    {"outer": outer, "handler": handler, "outer_data": outer["data"], "data": data}[layer].update(
        marker
    )
    result = lh._poll_utf(lambda *a, **kw: outer, "A", "editor", lh.time.monotonic() + 1, 0, 1)
    assert result["success"] is (not marker)
    assert result["data"]["job_id"] == "A"


@pytest.mark.parametrize("mode", ["EditMode", "PlayMode"])
@pytest.mark.parametrize("next_owner", ["A", "B"])
def test_utf_poll_waits_for_matching_native_release(monkeypatch, mode, next_owner):
    calls = []
    monkeypatch.setattr(lh.time, "sleep", lambda _: None)

    def send(command, params, **kwargs):
        calls.append((command, params["job_id"]))
        terminal = TestTerminalJUnit.terminal([{"state": "Passed"}], 1)
        terminal["data"].update(
            job_id="A",
            native_control={
                "job_id": "A" if len(calls) == 1 else next_owner,
                "released": len(calls) > 1,
            },
        )
        return terminal

    terminal = lh._poll_utf(send, "A", "editor", lh.time.monotonic() + 5, 0, 1)
    outcome = lh._outcome_from_terminal(mode.lower(), mode, terminal, True)
    assert calls == [("get_test_job", "A")] * 2
    assert outcome.exit_code == int(next_owner != "A")


@pytest.mark.parametrize("mode", ["EditMode", "PlayMode"])
@pytest.mark.parametrize(
    "outer,inner,valid",
    [
        ({}, {}, True),
        ({"job_id": "A"}, {}, True),
        ({"job_id": "B"}, {}, False),
        ({}, {"native_control": {"job_id": "A", "released": True}}, True),
        ({}, {"native_control": {"job_id": "B", "released": True}}, False),
        ({}, {"native_control": {"released": True, "ambiguous": True}}, False),
        ({}, {"native_control": {"released": False, "ambiguous": True}}, False),
        ({}, {"native_control": {"released": False, "observation_lost": True}}, False),
        ({"native_control": {"job_id": "B", "released": True}}, {}, False),
    ],
)
def test_utf_poll_requires_one_job_identity_before_reporting_passes(mode, outer, inner, valid):
    payload = {
        "job_id": "A",
        "status": "succeeded",
        "result": {
            "summary": {"passed": 1, "total": 1},
            "results": [{"name": "Only", "state": "Passed"}],
        },
    }
    raw = {
        "status": "success",
        "data": outer,
        "result": {"success": True, "data": {**payload, **inner}},
    }
    terminal = lh._poll_utf(lambda *a, **kw: raw, "A", "editor", lh.time.monotonic() + 5, 0, 1)
    outcome = lh._outcome_from_terminal(mode.lower(), mode, terminal, True)
    assert terminal["data"]["job_id"] == "A"
    assert outcome.exit_code == int(not valid)
    assert [case.name for case in outcome.junit_suite.cases] == [
        f"{mode}.observation" if outcome.exit_code else "Only"
    ]

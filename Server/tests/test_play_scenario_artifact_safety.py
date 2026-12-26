"""Exports never follow links or leave a failed overwrite as mixed evidence."""

import json
import os
from pathlib import Path
import subprocess
import sys
import time

import pytest
from cli.main import cli
from cli.utils.play_scenario_artifact_io import (
    COMPLETION_MANIFEST,
    preflight_report_output,
    publish_reports,
    read_completed_reports,
)
from cli.utils.play_scenario_reports import write_suite_artifacts, write_player_artifacts
from click.testing import CliRunner

REPORT = {"suite": {"name": "new"}, "status": "succeeded", "scenarios": []}


def test_failed_preflight_close_cleans_probe_and_keeps_existing_report(tmp_path, monkeypatch):
    report = tmp_path / "report.json"
    report.write_bytes(b"previous")
    close = os.close

    def fail_close(fd):
        close(fd)
        raise OSError("probe close")

    with monkeypatch.context() as patch:
        patch.setattr(os, "close", fail_close)
        with pytest.raises(OSError, match="probe close"):
            preflight_report_output(tmp_path, (report.name,))
    assert list(tmp_path.iterdir()) == [report]
    assert preflight_report_output(tmp_path, (report.name,)) == tmp_path
    assert list(tmp_path.iterdir()) == [report]
    assert report.read_bytes() == b"previous"


_CRASHING_WRITER = """
import os
from pathlib import Path
import sys
from cli.utils import play_scenario_artifact_io as artifact_io

directory, phase = Path(sys.argv[1]), sys.argv[2]
def crash():
    if phase == "holding":
        Path(sys.argv[3]).touch()
        sys.stdin.readline()
    os._exit(23)

if phase == "replacing":
    replace = os.replace
    def interrupt(source, target):
        replace(source, target)
        if Path(target) == directory / "suite.json":
            crash()
    os.replace = interrupt
else:
    artifact_io.tempfile.mkdtemp = lambda **kwargs: crash()

artifact_io.publish_reports(directory, {"suite.json": b"child", "junit.xml": b"child"})
"""


def test_second_write_failure_preserves_previous_complete_pair(tmp_path, monkeypatch):
    json_path, xml_path = tmp_path / "suite.json", tmp_path / "junit.xml"
    json_path.write_bytes(b"previous JSON")
    xml_path.write_bytes(b"previous XML")
    write = Path.write_bytes

    def fail_xml(path, data):
        if path.name == "junit.xml":
            raise OSError("disk full")
        return write(path, data)

    monkeypatch.setattr(Path, "write_bytes", fail_xml)
    with pytest.raises(OSError, match="disk full"):
        write_suite_artifacts(REPORT, tmp_path)
    assert json_path.read_bytes() == b"previous JSON"
    assert xml_path.read_bytes() == b"previous XML"


def test_nonregular_final_entry_refused_before_changing_previous_report(tmp_path):
    json_path = tmp_path / "suite.json"
    json_path.write_bytes(b"previous JSON")
    (tmp_path / "junit.xml").mkdir()
    with pytest.raises((OSError, ValueError)):
        write_suite_artifacts(REPORT, tmp_path)
    assert json_path.read_bytes() == b"previous JSON"


def test_linked_final_entry_cannot_overwrite_external_file(tmp_path):
    external = tmp_path / "outside.xml"
    external.write_bytes(b"external")
    output = tmp_path / "output"
    output.mkdir()
    try:
        (output / "junit.xml").symlink_to(external)
    except OSError as exc:
        pytest.skip(f"symlink creation unavailable: {exc}")
    with pytest.raises((OSError, ValueError)):
        write_suite_artifacts(REPORT, output)
    assert external.read_bytes() == b"external"
    assert not (output / "suite.json").exists()


def test_second_publish_failure_rolls_back_first_file(tmp_path, monkeypatch):
    (tmp_path / "suite.json").write_bytes(b"old JSON")
    (tmp_path / "junit.xml").write_bytes(b"old XML")
    replace = os.replace
    failed = False

    def fail_second(source, target):
        nonlocal failed
        if Path(target) == tmp_path / "junit.xml" and not failed:
            failed = True
            raise OSError("publish failed")
        return replace(source, target)

    monkeypatch.setattr(os, "replace", fail_second)
    with pytest.raises(OSError, match="publish failed"):
        write_suite_artifacts(REPORT, tmp_path)
    assert (tmp_path / "suite.json").read_bytes() == b"old JSON"
    assert (tmp_path / "junit.xml").read_bytes() == b"old XML"


def test_suite_output_is_preflighted_before_native_execution(tmp_path, monkeypatch):
    import cli.commands.play_scenario as commands

    (tmp_path / "junit.xml").mkdir()
    calls = []
    monkeypatch.setattr(commands, "wait_for_suite", lambda *a, **kw: calls.append(a) or REPORT)
    result = CliRunner().invoke(
        cli,
        [
            "--instance",
            "Owned@fixture",
            "play-scenario",
            "suite-run",
            "smoke",
            "--output-dir",
            str(tmp_path),
        ],
    )
    assert result.exit_code != 0
    assert calls == []


def test_player_export_preserves_exact_native_bytes(tmp_path):
    original = b'{"job_id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","status":"succeeded", "native":"exact bytes"}\n'
    (tmp_path / "run.json").write_bytes(original)
    json_path, xml_path = write_player_artifacts(
        {"status": "succeeded", "job_id": "a" * 32}, tmp_path
    )
    assert json_path.read_bytes() == original
    assert xml_path.read_bytes().startswith(b"<?xml")


@pytest.mark.parametrize(
    "change", [{"job_id": "foreign"}, {"status": "failed"}, {"error": "different cause"}]
)
def test_player_export_refuses_native_report_that_disagrees_with_admitted_outcome(tmp_path, change):
    admitted = {"job_id": "original", "status": "failed", "error": "original cause"}
    if change.get("status") == "failed":
        admitted["status"] = "succeeded"
    native = json.dumps({**admitted, **change}).encode()
    (tmp_path / "run.json").write_bytes(native)
    with pytest.raises(ValueError, match="native report"):
        write_player_artifacts(admitted, tmp_path)
    assert (tmp_path / "run.json").read_bytes() == native
    assert not (tmp_path / "junit.xml").exists()
    assert not (tmp_path / COMPLETION_MANIFEST).exists()


@pytest.mark.parametrize("change", ["job_id", "exit_code", "nested", "injected"])
def test_player_export_requires_saved_identity_and_typed_outcome(tmp_path, change):
    admitted = {
        "job_id": "a" * 32,
        "status": "succeeded",
        "exit_code": 0,
        "metadata": {"value": [1]},
    }
    native = dict(admitted)
    if change == "job_id":
        del admitted["job_id"], native["job_id"]
    elif change == "exit_code":
        native["exit_code"] = False
    elif change == "nested":
        native["metadata"] = {"value": [True]}
    else:
        native["report_error"] = "changed"
    (tmp_path / "run.json").write_text(json.dumps(native), encoding="utf-8")
    with pytest.raises(ValueError, match="native report"):
        write_player_artifacts(admitted, tmp_path)
    assert not (tmp_path / COMPLETION_MANIFEST).exists()


def test_publication_never_exposes_a_complete_mixed_pair(tmp_path, monkeypatch):
    publish_reports(tmp_path, {"suite.json": b"old", "junit.xml": b"old"})
    replace = os.replace
    observed = []

    def observe(source, target):
        result = replace(source, target)
        json_path, xml_path = tmp_path / "suite.json", tmp_path / "junit.xml"
        if json_path.exists() and xml_path.exists():
            observed.append((json_path.read_bytes(), xml_path.read_bytes()))
        return result

    monkeypatch.setattr(os, "replace", observe)
    publish_reports(tmp_path, {"suite.json": b"new", "junit.xml": b"new"})
    assert all(first == second for first, second in observed)


def test_player_export_preserves_a_native_report_created_during_preparation(tmp_path, monkeypatch):
    from cli.utils import play_scenario_reports

    native = b'{"status":"failed","job_id":"other"}'

    def publish_after_native_write(directory, reports, **options):
        (directory / "run.json").write_bytes(native)
        publish_reports(directory, reports, **options)

    monkeypatch.setattr(play_scenario_reports, "publish_reports", publish_after_native_write)
    with pytest.raises(OSError, match="appeared"):
        write_player_artifacts({"status": "succeeded", "job_id": "admitted"}, tmp_path)
    assert (tmp_path / "run.json").read_bytes() == native
    assert not (tmp_path / COMPLETION_MANIFEST).exists()


def test_manifest_is_last_and_restored_after_failed_commit(tmp_path, monkeypatch):
    old = {"suite.json": b"old", "junit.xml": b"old"}
    publish_reports(tmp_path, old)
    marker = (tmp_path / COMPLETION_MANIFEST).read_bytes()
    replace = os.replace
    observed_busy = []
    failed = False

    def interrupt(source, target):
        nonlocal failed
        with pytest.raises(OSError):
            read_completed_reports(tmp_path)
        observed_busy.append(True)
        if Path(source).name == COMPLETION_MANIFEST and not failed:
            failed = True
            raise OSError("completion interrupted")
        return replace(source, target)

    monkeypatch.setattr(os, "replace", interrupt)
    with pytest.raises(OSError, match="completion interrupted"):
        publish_reports(tmp_path, {"suite.json": b"new", "junit.xml": b"new"})
    assert observed_busy
    assert read_completed_reports(tmp_path) == old
    assert (tmp_path / COMPLETION_MANIFEST).read_bytes() == marker


def test_completed_reader_rejects_modified_member_and_player_includes_native_bytes(tmp_path):
    native = b'{"job_id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","status":"succeeded", "evidence":"native bytes"}\n'
    (tmp_path / "run.json").write_bytes(native)
    write_player_artifacts({"status": "succeeded", "job_id": "a" * 32}, tmp_path)
    assert read_completed_reports(tmp_path)["run.json"] == native
    (tmp_path / "junit.xml").write_bytes(b"modified")
    with pytest.raises(OSError, match="differs"):
        read_completed_reports(tmp_path)


@pytest.mark.parametrize("phase", ["staging", "replacing"])
def test_crashed_export_can_be_republished(tmp_path, monkeypatch, phase):
    previous = {"suite.json": b"old", "junit.xml": b"old"}
    publish_reports(tmp_path, previous)
    result = subprocess.run(
        [sys.executable, "-c", _CRASHING_WRITER, str(tmp_path), phase],
        env={**os.environ, "PYTHONPATH": str(Path(__file__).resolve().parents[1] / "src")},
        capture_output=True,
        check=False,
        timeout=20,
    )
    assert result.returncode == 23, result.stderr.decode(errors="replace")

    if phase == "staging":
        open_file = os.open

        def open_read_only(path, flags, *args, **kwargs):
            assert not flags & (os.O_WRONLY | os.O_RDWR | os.O_CREAT)
            return open_file(path, flags, *args, **kwargs)

        with monkeypatch.context() as read_only:
            read_only.setattr(os, "open", open_read_only)
            assert read_completed_reports(tmp_path) == previous
    else:
        assert (tmp_path / "suite.json").read_bytes() == b"child"
        with pytest.raises(OSError):
            read_completed_reports(tmp_path)

    reports = {"suite.json": b"retry", "junit.xml": b"retry"}
    publish_reports(tmp_path, reports)
    assert read_completed_reports(tmp_path) == reports


def test_active_exporter_keeps_ownership_until_process_exit(tmp_path):
    directory = tmp_path / "export"
    ready = tmp_path / "ready"
    previous = {"suite.json": b"old", "junit.xml": b"old"}
    publish_reports(directory, previous)
    child = subprocess.Popen(
        [sys.executable, "-c", _CRASHING_WRITER, str(directory), "holding", str(ready)],
        env={**os.environ, "PYTHONPATH": str(Path(__file__).resolve().parents[1] / "src")},
        stdin=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    try:
        deadline = time.monotonic() + 10
        while not ready.exists() and child.poll() is None and time.monotonic() < deadline:
            time.sleep(0.01)
        assert ready.exists(), "Child did not acquire the publication lock"
        with pytest.raises(OSError):
            publish_reports(directory, {"suite.json": b"competing", "junit.xml": b"competing"})
        with pytest.raises(OSError), (directory / ".mcp-report-export.lock").open("xb"):
            pytest.fail("A legacy writer acquired the live publication marker")
        with pytest.raises(OSError, match="in progress"):
            read_completed_reports(directory)
    finally:
        try:
            _, stderr = child.communicate("exit\n", timeout=10)
        except subprocess.TimeoutExpired:
            child.kill()
            child.communicate()
            raise
    assert child.returncode == 23, stderr
    assert read_completed_reports(directory) == previous


def test_legacy_regular_lock_is_preserved_until_verified_by_operator(tmp_path):
    previous = {"suite.json": b"old", "junit.xml": b"old"}
    publish_reports(tmp_path, previous)
    legacy = tmp_path / ".mcp-report-export.lock"
    legacy.write_bytes(b"")
    with pytest.raises(OSError, match="Legacy report publication lock"):
        read_completed_reports(tmp_path)
    with pytest.raises(OSError, match="Legacy report publication lock"):
        publish_reports(tmp_path, {"suite.json": b"new", "junit.xml": b"new"})
    assert legacy.is_file()
    assert (tmp_path / "suite.json").read_bytes() == previous["suite.json"]


@pytest.mark.parametrize("name", [".mcp-report-export.guard", ".MCP-REPORT-EXPORT.GUARD."])
def test_report_cannot_replace_stable_guard(tmp_path, name):
    reports = {"suite.json": b"old", "junit.xml": b"old"}
    publish_reports(tmp_path, reports)
    guard = tmp_path / ".mcp-report-export.guard"
    before = guard.stat()
    with pytest.raises(ValueError, match="unreserved"):
        publish_reports(tmp_path, {name: b"replacement"})
    assert read_completed_reports(tmp_path) == reports
    publish_reports(tmp_path, reports)
    assert os.path.samestat(before, guard.stat())

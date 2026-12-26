"""CLI and offline readers agree on whether a suite has fully succeeded."""

import json
import os
from pathlib import Path
from xml.etree import ElementTree

import pytest
from click.testing import CliRunner

from cli.commands import play_scenario as commands
from cli.main import cli
from cli.utils import play_scenario_html
from cli.utils.play_scenario_reports import junit_xml, write_player_artifacts, write_suite_artifacts
from cli.utils.play_scenario_suite_json import encode_suite

SUITE_ID = "a" * 32
JOB_ID = "b" * 32
DEFINITION_HASH = "c" * 64
NATIVE_DIAGNOSTICS = {
    "runtime-persistence": {"persistence_error": {"stage": "final", "error": "save failed"}},
    "legacy-persistence": {"persistence_error": "save failed"},
    "progress-error": {"progress_error": "heartbeat write failed"},
    "embedded-client-error": {"client_error": "client observation failed"},
    "nonzero-exit": {"exit_code": 2},
}
DIAGNOSTIC_TEXT = {
    "runtime-persistence": "save failed",
    "legacy-persistence": "save failed",
    "progress-error": "heartbeat write failed",
    "embedded-client-error": "client observation failed",
    "nonzero-exit": "Player exit code",
}


def _report(case, *, status="succeeded", parent_status="succeeded", evidence="embedded", **extra):
    row = {
        "name": "menu",
        "job_id": JOB_ID,
        "status": status,
        "definition_hash": DEFINITION_HASH,
    }
    child = {
        "job_id": JOB_ID,
        "scenario": {"name": "menu"},
        "status": status,
        "reproduction": {"definition_hash": DEFINITION_HASH},
    }
    if case == "child-persistence":
        child["report_error"] = "Could not retain the child"
    child.update(NATIVE_DIAGNOSTICS.get(case, {}))
    if evidence == "embedded":
        row["report"] = child
    else:
        row["report_summary"] = child
        row["report_ref"] = f"Library/MCPForUnity/PlayScenarioSuiteRuns/{SUITE_ID}/{JOB_ID}.json"
    raw = {
        "suite_id": SUITE_ID,
        "suite": {"name": "smoke", "scenarios": ["menu"]},
        "status": parent_status,
        "repeat_count": 1,
        "timeout_seconds": 300,
        "source_revision": None,
        "scenarios": [row],
        **extra,
    }
    if case == "child":
        return raw
    if case == "missing-status":
        row.pop("status")
        child.pop("status")
    elif case == "missing-evidence":
        row.pop("report")
    elif case == "empty-evidence":
        row["report"] = {}
    elif case == "identity-only-evidence":
        child.pop("status")
    elif case == "legacy-evidence":
        row["report"] = {"started_unix_ms": 100, "finished_unix_ms": 200}
    elif case == "legacy-compact":
        row["report"] = {"job_id": JOB_ID, "error": None}
    elif case == "missing-child":
        raw["suite"]["scenarios"].append("required")
    elif case == "empty":
        raw["scenarios"] = []
    elif case == "missing-list":
        raw.pop("scenarios")
    elif case == "suite-persistence":
        raw["report_error"] = "Could not retain the suite"
    elif case == "client-error":
        row["client_error"] = "Child output could not be published"
    elif case == "artifact-error":
        raw["artifact_error"] = "Suite output could not be published"
    return raw


def _invoke(*arguments):
    return CliRunner().invoke(
        cli, ["--instance", "Selected@owned", "--format", "json", "play-scenario", *arguments]
    )


def _assert_html_status(path, outcome):
    html = path.read_text(encoding="utf-8")
    badge = "good" if outcome == "succeeded" else "bad"
    assert f'<h2>Suite outcome</h2><span class="status {badge}">{outcome}</span>' in html


@pytest.mark.parametrize(
    "case,status,evidence,failures,errors,skipped",
    [
        ("child", "succeeded", "embedded", 0, 0, 0),
        ("child", "failed", "embedded", 1, 0, 0),
        ("child", "timed_out", "retained", 0, 1, 0),
        ("child", "skipped", "embedded", 0, 1, 1),
        ("child", "unknown", "embedded", 0, 1, 0),
        ("missing-status", "succeeded", "embedded", 0, 1, 0),
        ("missing-evidence", "succeeded", "embedded", 0, 1, 0),
        ("missing-child", "succeeded", "embedded", 0, 1, 0),
        ("empty", "succeeded", "embedded", 0, 1, 0),
        ("missing-list", "succeeded", "embedded", 0, 1, 0),
        ("child-persistence", "succeeded", "embedded", 0, 1, 0),
        ("child-persistence", "succeeded", "retained", 0, 1, 0),
        ("suite-persistence", "succeeded", "embedded", 0, 1, 0),
        ("client-error", "succeeded", "embedded", 0, 1, 0),
        ("artifact-error", "succeeded", "embedded", 0, 1, 0),
        ("empty-evidence", "succeeded", "embedded", 0, 1, 0),
        ("identity-only-evidence", "succeeded", "embedded", 0, 1, 0),
        ("legacy-evidence", "succeeded", "embedded", 0, 0, 0),
        ("legacy-compact", "succeeded", "embedded", 0, 0, 0),
        *((case, "succeeded", "embedded", 0, 1, 0) for case in NATIVE_DIAGNOSTICS),
    ],
)
def test_suite_run_status_saved_json_junit_and_html_agree(
    tmp_path, monkeypatch, case, status, evidence, failures, errors, skipped
):
    raw = _report(case, status=status, evidence=evidence)
    calls = []

    def request(_command, parameters, _config, **_options):
        calls.append(parameters["action"])
        reopened = json.loads((tmp_path / "suite.json").read_bytes()) if len(calls) == 3 else raw
        return {"success": True, "data": reopened}

    monkeypatch.setattr(commands, "run_command", request)
    failed = bool(failures or errors or skipped)
    expected_status = "failed" if failed else "succeeded"
    direct = _invoke("suite-status", SUITE_ID)
    completed = _invoke("suite-run", "smoke", "--suite-id", SUITE_ID, "--output-dir", str(tmp_path))
    reopened = _invoke("suite-status", SUITE_ID)
    for result in (direct, completed, reopened):
        assert result.exit_code == int(failed), result.output
        assert json.loads(result.output)["data"]["status"] == expected_status
    assert calls == ["suite_status", "suite_run", "suite_status"]

    source = tmp_path / "suite.json"
    saved = json.loads(source.read_bytes())
    assert saved["status"] == expected_status
    assert saved["scenarios"] == raw.get("scenarios", [])
    xml_path = tmp_path / "junit.xml"
    assert xml_path.read_bytes() == junit_xml(saved)
    root = ElementTree.parse(xml_path).getroot()
    assert [int(root.get(key)) for key in ("failures", "errors", "skipped")] == [
        failures,
        errors,
        skipped,
    ]
    output = tmp_path / "view.html"
    play_scenario_html.export_html(source, output)
    _assert_html_status(output, expected_status)
    if case in NATIVE_DIAGNOSTICS:
        diagnostic = DIAGNOSTIC_TEXT[case]
        assert diagnostic in output.read_text(encoding="utf-8")
        assert diagnostic in root.find("testcase/error").text


@pytest.mark.parametrize("layout", ["ordinary", "framed", "legacy"])
@pytest.mark.parametrize(
    "case", ["success", "child", "child-persistence", "missing-child", *NATIVE_DIAGNOSTICS]
)
def test_offline_suite_readers_handle_original_claim_and_legacy_formats(
    tmp_path, monkeypatch, layout, case
):
    raw = _report(case, status="failed" if case == "child" else "succeeded", evidence="retained")
    if case == "child":
        earlier = _report("child")["scenarios"][0]
        earlier["name"] = earlier["report"]["scenario"]["name"] = "earlier"
        earlier["job_id"] = earlier["report"]["job_id"] = "d" * 32
        raw["scenarios"].insert(0, earlier)
    source = tmp_path / "old.json"
    if layout != "ordinary":
        monkeypatch.setattr(play_scenario_html, "INPUT_LIMIT", 16)
    payload = (
        encode_suite(raw)
        if layout == "framed"
        else (json.dumps(raw, indent=2) + "\n").encode("utf-8")
    )
    source.write_bytes(payload)
    output = tmp_path / "view.html"
    play_scenario_html.export_html(source, output)
    _assert_html_status(output, "succeeded" if case == "success" else "failed")
    assert source.read_bytes() == payload
    junit = ElementTree.fromstring(junit_xml(json.loads(source.read_bytes())))
    assert [int(junit.get(key)) for key in ("failures", "errors")] == [
        int(case == "child"),
        int(case in {"child-persistence", "missing-child", *NATIVE_DIAGNOSTICS}),
    ]


@pytest.mark.parametrize("case", ["success", *NATIVE_DIAGNOSTICS])
def test_single_player_export_keeps_its_report_and_uses_child_diagnostics(tmp_path, case):
    raw = _report(case)["scenarios"][0]["report"]
    # The single-Player JUnit adapter has no suite status and preserves the admitted run JSON.
    source, xml = write_player_artifacts(raw, tmp_path)
    assert json.loads(source.read_bytes()) == raw
    root = ElementTree.parse(xml).getroot()
    assert root.get("tests") == "1"
    assert int(root.get("errors")) == int(case != "success")
    output = tmp_path / "run.html"
    play_scenario_html.export_html(source, output)
    html = output.read_text(encoding="utf-8")
    if case == "success":
        assert '<span class="status good">succeeded</span>' in html
    else:
        assert '<span class="status bad">failed</span>' in html
        assert DIAGNOSTIC_TEXT[case] in root.find("testcase/error").text


def test_writer_preserves_an_independently_failed_parent_and_valid_child(tmp_path):
    raw = _report("success")
    raw.update(status="timed_out", error="The suite deadline expired after the child completed")
    source, xml = write_suite_artifacts(raw, tmp_path)
    assert json.loads(source.read_bytes()) == raw
    outcome = ElementTree.parse(xml).find("./testcase[@name='suite-outcome']/error")
    assert outcome.get("type") == "suite_timed_out"
    assert outcome.text == raw["error"]
    output = tmp_path / "view.html"
    play_scenario_html.export_html(source, output)
    _assert_html_status(output, "timed_out")


@pytest.mark.parametrize(
    "action,raw,extra,exit_code",
    [
        ("suite-status", _report("child", status="pending", parent_status="running"), (), 0),
        ("suite-cancel", _report("child", status="failed"), (), 0),
        ("suite-status", {"job_id": JOB_ID, "status": "succeeded"}, ("--job-id", JOB_ID), 0),
        ("suite-status", {"job_id": JOB_ID, "status": "failed"}, ("--job-id", JOB_ID), 1),
    ],
)
def test_suite_status_in_progress_and_child_or_cancel_actions_follow_their_contracts(
    monkeypatch, action, raw, extra, exit_code
):
    monkeypatch.setattr(commands, "run_command", lambda *_args: {"success": True, "data": raw})
    result = _invoke(action, SUITE_ID, *extra)
    assert result.exit_code == exit_code, result.output
    assert json.loads(result.output)["data"] == raw


def test_suite_run_persistence_failure_keeps_the_previous_pair_and_exits_nonzero(
    tmp_path, monkeypatch
):
    old = _report("success", finished_unix_ms=1000)
    source, xml = write_suite_artifacts(old, tmp_path)
    previous = {file: file.read_bytes() for file in (source, xml)}
    raw = _report("success", finished_unix_ms=2000)
    monkeypatch.setattr(
        commands, "run_command", lambda *_args, **_options: {"success": True, "data": raw}
    )
    replace = os.replace
    failed = False

    def fail_one_replace(path, target):
        nonlocal failed
        if Path(target) == xml and not failed:
            failed = True
            raise OSError("Cannot publish the new JUnit report")
        return replace(path, target)

    monkeypatch.setattr(os, "replace", fail_one_replace)
    result = _invoke("suite-run", "smoke", "--suite-id", SUITE_ID, "--output-dir", str(tmp_path))
    assert result.exit_code == 1, result.output
    reply = json.loads(result.output)
    assert reply["error"] == "report_persist_failed"
    assert reply["data"]["status"] == "failed"
    assert "Cannot publish the new JUnit report" in reply["data"]["artifact_error"]
    assert raw["status"] == "succeeded"
    assert failed and {file: file.read_bytes() for file in (source, xml)} == previous

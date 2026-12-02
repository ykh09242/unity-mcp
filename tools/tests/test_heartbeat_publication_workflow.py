"""Exercise hosted-runner routing and the native heartbeat evidence gate."""

import json
from pathlib import Path

import pytest
import yaml

from tools import heartbeat_runner_evidence as gate

WORKFLOW = Path(__file__).resolve().parents[2] / ".github/workflows/heartbeat-publication.yml"
SHA = "a" * 40


@pytest.fixture
def summary(monkeypatch, tmp_path):
    monkeypatch.setenv("GITHUB_SHA", SHA)
    monkeypatch.setenv("GITHUB_STEP_SUMMARY", str(tmp_path / "summary"))
    monkeypatch.setenv("GITHUB_OUTPUT", str(tmp_path / "outputs"))
    return tmp_path / "summary"


def native_result(**changes):
    return {
        "result": "success",
        "outputs": {
            "admitted": "true",
            "checked_sha": SHA,
            "coreclr": "success",
            "mono": "success",
            **changes,
        },
    }


def set_results(monkeypatch, primary, fallback, records=None):
    monkeypatch.setenv(
        "JOB_RESULTS", json.dumps({"macos_primary": primary, "macos_fallback": fallback})
    )
    monkeypatch.setattr(gate, "workflow_jobs", lambda: records or {})


@pytest.mark.parametrize(
    ("primary", "fallback"),
    [
        ({"status": "in_progress", "runner_id": 7}, False),
        ({"status": "completed", "runner_name": "mac-host", "conclusion": "failure"}, False),
        ({"status": "completed", "runner_id": 0, "conclusion": "cancelled"}, True),
        ({"status": "queued", "runner_id": None}, True),
    ],
)
def test_route_by_admission_instead_of_native_test_outcome(monkeypatch, summary, primary, fallback):
    ticks = iter([0, 0, 120])
    monkeypatch.setattr(gate.time, "monotonic", lambda: next(ticks))
    monkeypatch.setattr(gate.time, "sleep", lambda _: None)
    monkeypatch.setattr(
        gate, "workflow_jobs", lambda: {"Heartbeat on macos-26": {"id": 9, **primary}}
    )
    gate.observe()
    assert summary.with_name("outputs").read_text().strip() == f"fallback={str(fallback).lower()}"
    assert ("Requesting macos-15" in summary.read_text()) == fallback


def test_mac_steps_pin_checkout_and_test_both_runtimes_on_either_pool():
    jobs = yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))["jobs"]
    assert jobs["native"]["strategy"]["matrix"]["os"] == ["ubuntu-26.04", "windows-2025"]
    assert "needs" not in jobs["admission"]
    assert jobs["macos_fallback"]["needs"] == "admission"
    assert jobs["macos_fallback"]["if"] == "needs.admission.outputs.fallback == 'true'"
    assert jobs["macos_result"]["if"] == "always()"
    for job_id, pool in gate.POOLS.items():
        job = jobs[job_id]
        assert job["name"] == f"Heartbeat on {pool}"
        assert job["runs-on"] == pool
        steps = job["steps"]
        assert steps[0]["id"] == "admission"
        assert 'test "$(uname -m)" = arm64' in steps[0]["run"]
        assert steps[1]["with"] == {"ref": "${{ github.sha }}", "persist-credentials": False}
        assert 'test "$checked_sha" = "$GITHUB_SHA"' in steps[2]["run"]
        assert steps[3]["run"].endswith("/run.py --coreclr")
        assert "shasum -a 256 --check" in steps[4]["run"]
        assert steps[5]["run"].endswith("/run.py")
    assert (
        jobs["macos_fallback"]["env"]["BOTTLE_SHA256"]
        != jobs["macos_primary"]["env"]["BOTTLE_SHA256"]
    )


def test_admitted_primary_passes_without_fallback(monkeypatch, summary):
    set_results(monkeypatch, native_result(), {"result": "skipped"})
    gate.report()
    assert SHA in summary.read_text()
    assert "CoreCLR and Mono passed" in summary.read_text()


@pytest.mark.parametrize("missing_result", ["failure", "cancelled"])
def test_only_unassigned_primary_may_be_replaced(monkeypatch, summary, missing_result):
    record = {"id": 5, "status": "completed", "steps": [], "runner_id": None}
    set_results(
        monkeypatch, {"result": missing_result}, native_result(), {"Heartbeat on macos-26": record}
    )
    gate.report()
    assert "macos-26: completed without runner admission evidence" in summary.read_text()
    assert "CoreCLR and Mono passed" in summary.read_text()


@pytest.mark.parametrize(
    "primary",
    [
        native_result(checked_sha="wrong-sha"),
        native_result(coreclr="failure"),
        native_result(mono="skipped"),
        {**native_result(), "result": "failure"},
        {"result": "cancelled", "outputs": {}},
    ],
)
def test_successful_fallback_cannot_hide_an_admitted_failure(monkeypatch, summary, primary):
    set_results(monkeypatch, primary, native_result(), {"Heartbeat on macos-26": {"runner_id": 21}})
    with pytest.raises(SystemExit, match="failed or its evidence"):
        gate.report()
    assert "CoreCLR and Mono passed" not in summary.read_text()


def test_both_unassigned_pools_report_unavailability(monkeypatch, summary):
    records = {
        f"Heartbeat on {pool}": {"status": "completed", "runner_id": 0}
        for pool in gate.POOLS.values()
    }
    set_results(monkeypatch, {"result": "cancelled"}, {"result": "failure"}, records)
    with pytest.raises(SystemExit, match="No Apple Silicon runner"):
        gate.report()
    assert summary.read_text().count("completed without runner admission evidence") == 2


def test_unobservable_primary_cannot_qualify_on_fallback_alone(monkeypatch, summary):
    set_results(monkeypatch, {"result": "failure"}, native_result())
    with pytest.raises(SystemExit, match="could not be verified"):
        gate.report()
    assert "missing native evidence" in summary.read_text()

"""Exercise the heartbeat job DAG and both directions of native runner recovery."""

import json
from pathlib import Path
import subprocess

import pytest
import yaml

from tools import heartbeat_runner_evidence as gate

ROOT = Path(__file__).resolve().parents[2]
MAIN = ".github/workflows/heartbeat-publication.yml"
SHA = "a" * 40
RUN = "123/attempts/2"


@pytest.fixture
def summary(monkeypatch, tmp_path):
    for key, value in {
        "GITHUB_SHA": SHA,
        "EVENT_HEAD": "b" * 40,
        "GITHUB_EVENT_NAME": "pull_request",
        "GITHUB_RUN_ID": "123",
        "GITHUB_RUN_ATTEMPT": "2",
        "GITHUB_REPOSITORY": "owner/repo",
        "GITHUB_SERVER_URL": "https://github.com",
        "GITHUB_STEP_SUMMARY": str(tmp_path / "summary"),
        "GITHUB_OUTPUT": str(tmp_path / "outputs"),
    }.items():
        monkeypatch.setenv(key, value)
    # A third observation will either terminate on the evidence deadline or fail the test.
    clock = iter([0, 120, 1200])
    monkeypatch.setattr(gate.time, "monotonic", lambda: next(clock))
    monkeypatch.setattr(gate.time, "sleep", lambda _: None)
    monkeypatch.setattr(gate, "find_run", lambda: RUN)
    return tmp_path / "summary"


def native(pool, **changes):
    keys = ["Record runner admission", f"Verify checkout {SHA}", gate.CORECLR, gate.MONO]
    return {
        "name": f"Heartbeat on {pool}",
        "status": "completed",
        "conclusion": "success",
        "runner_id": 7,
        "steps": [{"name": name, "conclusion": "success"} for name in keys],
        **changes,
    }


def pending(pool, status="queued"):
    return native(pool, status=status, runner_id=None, steps=[], conclusion=None)


def records(monkeypatch, *snapshots):
    samples = iter(snapshots)

    def api(endpoint):
        assert endpoint == f"runs/{RUN}/jobs"
        return {"jobs": next(samples)}

    monkeypatch.setattr(gate, "api", api)


def test_main_gate_can_finish_with_all_automatic_arm_jobs_still_queued():
    main = yaml.safe_load((ROOT / MAIN).read_text(encoding="utf-8"))
    companion = yaml.safe_load((ROOT / gate.ARM_WORKFLOW).read_text(encoding="utf-8"))
    jobs = main["jobs"]
    # Run the push/PR dependency graph with only Linux and Windows runners available.
    complete = set()
    for _ in range(len(jobs)):
        for name, job in jobs.items():
            if job.get("if") == "github.event_name == 'workflow_dispatch'":
                complete.add(name)  # false for either automatic event
                continue
            if "uses" in job or job.get("runs-on") not in {"ubuntu-26.04", "${{ matrix.os }}"}:
                continue
            required = job.get("needs", [])
            if isinstance(required, str):
                required = [required]
            if set(required) <= complete:
                complete.add(name)
    assert complete == set(jobs)
    assert jobs["macos_result"]["if"] == "always()"
    assert jobs["native"]["strategy"]["matrix"]["os"] == ["ubuntu-26.04", "windows-2025"]
    assert jobs["manual_arm"]["uses"] == "./" + gate.ARM_WORKFLOW
    assert jobs["manual_arm"]["with"] == {"manual_fallback": True}
    for event in ["push", "pull_request"]:
        assert main[True][event] == companion[True][event]
    assert "workflow_dispatch" in main[True]
    assert companion["run-name"] == "Native heartbeat ${{ github.sha }}"
    assert set(companion["jobs"]) == {"macos_primary", "admission", "macos_fallback"}
    assert "needs" not in companion["jobs"]["admission"]
    fallback = companion["jobs"]["macos_fallback"]
    assert fallback["needs"] == "admission"
    assert "needs.admission.outputs.fallback == 'true'" in fallback["if"]
    for name, pool in zip(("macos_primary", "macos_fallback"), gate.POOLS, strict=True):
        arm = companion["jobs"][name]
        assert arm["runs-on"] == pool
        assert arm["name"] == f"Heartbeat on {pool}"
        steps = {step.get("id"): step for step in arm["steps"]}
        assert steps["admission"]["name"] == "Record runner admission"
        assert 'test "$(uname -m)" = arm64' in steps["admission"]["run"]
        assert steps["identity"]["name"] == "Verify checkout ${{ github.sha }}"
        assert 'test "$checked_sha" = "$GITHUB_SHA"' in steps["identity"]["run"]
        assert steps["coreclr"]["name"] == gate.CORECLR and steps["coreclr"]["run"].endswith(
            "run.py --coreclr"
        )
        assert steps["mono"]["name"] == gate.MONO and steps["mono"]["run"].endswith("run.py")
        checkout = next(step for step in arm["steps"] if "uses" in step)
        assert checkout["with"] == {"ref": "${{ github.sha }}", "persist-credentials": False}
        assert "shasum -a 256 --check" in steps["install"]["run"]


def test_discovery_selects_the_exact_merge_checkout_on_the_right_workflow(monkeypatch):
    monkeypatch.setenv("EVENT_HEAD", "b" * 40)
    monkeypatch.setenv("GITHUB_SHA", SHA)
    monkeypatch.setenv("GITHUB_EVENT_NAME", "pull_request")
    sibling = {
        "path": gate.ARM_WORKFLOW,
        "display_title": f"Native heartbeat {SHA}",
        "id": 123,
        "run_attempt": 2,
    }

    def api(endpoint):
        assert endpoint.startswith(f"runs?event=pull_request&head_sha={'b' * 40}&")
        return {
            "workflow_runs": [
                {**sibling, "path": MAIN},
                {**sibling, "display_title": "Native heartbeat old"},
                sibling,
            ]
        }

    monkeypatch.setattr(gate, "api", api)
    assert gate.find_run() == RUN


@pytest.mark.parametrize(
    ("job", "fallback"),
    [
        (native("macos-26", status="in_progress"), False),
        (native("macos-26", conclusion="failure"), False),
        (pending("macos-26"), True),
        (pending("macos-26", "completed"), True),
    ],
)
def test_route_by_admission(monkeypatch, summary, job, fallback):
    records(monkeypatch, [job])
    gate.observe()
    assert f"fallback={str(fallback).lower()}" == summary.with_name("outputs").read_text().strip()


@pytest.mark.parametrize(("winner", "peer"), [gate.POOLS, gate.POOLS[::-1]])
@pytest.mark.parametrize("peer_status", ["queued", "completed"])
def test_any_verified_native_pass_can_settle_with_an_unassigned_peer(
    monkeypatch, summary, winner, peer, peer_status
):
    # No second snapshot exists: an unavailable peer must not delay the decision.
    records(monkeypatch, [native(winner), pending(peer, peer_status)])
    gate.report()
    assert (
        f"{winner}: job success, checkout success, CoreCLR success, Mono success"
        in summary.read_text()
    )
    assert "CoreCLR and Mono passed" in summary.read_text()


@pytest.mark.parametrize(("winner", "peer"), [gate.POOLS, gate.POOLS[::-1]])
@pytest.mark.parametrize(
    "change", ["job_failed", "coreclr_failed", "mono_skipped", "wrong_sha", "missing_arm"]
)
def test_real_failure_of_either_admitted_pool_is_not_hidden(
    monkeypatch, summary, winner, peer, change
):
    failed = native(peer)
    if change == "job_failed":
        failed["conclusion"] = "failure"
    elif change == "coreclr_failed":
        failed["steps"][2]["conclusion"] = "failure"
    elif change == "mono_skipped":
        failed["steps"][3]["conclusion"] = "skipped"
    elif change == "wrong_sha":
        failed["steps"][1]["name"] = "Verify checkout a-different-sha"
    else:
        failed["steps"][0]["conclusion"] = "skipped"
    records(
        monkeypatch, [native(winner), native(peer, status="in_progress")], [native(winner), failed]
    )
    with pytest.raises(SystemExit, match="No successful exact-SHA"):
        gate.report()
    assert "CoreCLR and Mono passed" not in summary.read_text()


def test_a_disappearing_admitted_pool_remains_unverified(monkeypatch, summary):
    records(
        monkeypatch,
        [native("macos-15"), native("macos-26", status="in_progress")],
        [native("macos-15")],
    )
    with pytest.raises(SystemExit):
        gate.report()


def test_unassigned_pools_finish_at_the_decision_deadline(monkeypatch, summary):
    queued = [pending(pool) for pool in gate.POOLS]
    records(monkeypatch, queued, queued)
    with pytest.raises(SystemExit):
        gate.report()
    assert "No verified Apple Silicon runner admission" in summary.read_text()


@pytest.mark.parametrize("conclusion", ["cancelled", "skipped", "failure"])
def test_unassigned_jobs_report_their_conclusion_without_qualifying(
    monkeypatch, summary, conclusion
):
    jobs = [
        {
            **pending(pool),
            "status": "completed",
            "conclusion": conclusion,
            "steps": None,
            "id": index,
        }
        for index, pool in enumerate(gate.POOLS, 123)
    ]
    records(monkeypatch, jobs)
    with pytest.raises(SystemExit, match="No successful exact-SHA"):
        gate.report()
    report = summary.read_text()
    for job in jobs:
        assert f"completed, {conclusion}, job {job['id']}" in report
    assert "No verified Apple Silicon runner admission" in report


def test_unreadable_primary_and_fallback_do_not_qualify(monkeypatch, summary):
    def unreadable(_):
        raise subprocess.TimeoutExpired("gh", 12)

    monkeypatch.setattr(gate, "api", unreadable)
    with pytest.raises(SystemExit):
        gate.report()
    assert "could not read runner evidence" in summary.read_text()


@pytest.mark.parametrize(
    ("changes", "ok"),
    [
        ({}, True),
        ({"checked_sha": "wrong"}, False),
        ({"mono": "skipped"}, False),
        ({"coreclr": "failure"}, False),
        ({"admitted": ""}, False),
    ],
)
def test_manual_dispatch_validates_native_evidence(monkeypatch, summary, changes, ok):
    monkeypatch.setenv("GITHUB_EVENT_NAME", "workflow_dispatch")
    monkeypatch.setattr(gate, "api", lambda _: pytest.fail("manual dispatch has no sibling"))
    outputs = {
        "admitted": "true",
        "checked_sha": SHA,
        "coreclr": "success",
        "mono": "success",
        **changes,
    }
    monkeypatch.setenv("MANUAL_JOB", json.dumps({"result": "success", "outputs": outputs}))
    if ok:
        gate.report()
        assert "CoreCLR and Mono passed" in summary.read_text()
    else:
        with pytest.raises(SystemExit):
            gate.report()

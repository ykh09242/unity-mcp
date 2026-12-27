"""Public verification evidence cannot borrow results from another build or execution."""

import json
import re
from pathlib import Path

import pytest
from cli.main import cli
from cli.utils.verification_change import compare_runs, read_run
from click.testing import CliRunner
from tests.verification_artifact_fixtures import make_capture, write_player_identity


def test_raw_and_projected_player_evidence_consumer_inventory():
    root = Path(__file__).resolve().parents[2]
    tools_dir = root / "tools"
    scripts = (
        source
        for source in tools_dir.rglob("*.py")
        if source.relative_to(tools_dir).parts[0] not in {"tests", "experiments"}
    )
    calls = re.compile(
        r"\b(captured_run|read_run|project_run|compare_runs|CapturedRun|restore_run)\("
    )
    observed = {}
    for source in (*root.joinpath("Server/src").rglob("*.py"), *scripts):
        if matches := calls.findall(source.read_text(encoding="utf-8")):
            observed[source.relative_to(root).as_posix()] = len(matches)
    assert observed == {
        # Raw capture admission is shared by compare, history, reuse and causal trials.
        "Server/src/unity_mcp_evidence/verification_change.py": 5,
        "Server/src/unity_mcp_evidence/commands.py": 3,
        "Server/src/unity_mcp_evidence/verification_history.py": 1,
        "Server/src/services/verification/evidence_reuse.py": 1,
        "Server/src/cli/utils/verification_causal.py": 1,
        # Team pack admits raw captures. Replay receives only the checked projection.
        "Server/src/unity_mcp_evidence/team_bundle.py": 4,
        "Server/src/unity_mcp_evidence/team_projection.py": 3,
    }


def with_editor_check(capture, kind="test", *, state="passed", digest="b" * 64):
    path, _ = capture
    report = json.loads(path.read_text())["data"]
    name = {"test": "Doors.Opens", "profile": "broader", "scenario": "fallback"}[kind]
    job = f"{kind}-{report['run_id']}"
    status = "succeeded" if state == "passed" else "failed"
    identity = {"kind": kind, "id": name}
    report["comparison"]["selected_checks"]["checks"].append(identity)
    child = {
        "check_kind": kind,
        "check_id": name,
        "kind": "editor_scenario" if kind == "scenario" else "tests",
        "definition_hash": digest,
        "job_id": job,
        "settled": True,
        "dispatch": "acknowledged",
    }
    data = {
        "target": "editor",
        "definition_hash": digest,
        "candidate_source_revision": report["source_token"],
        "source_token": f"editor-{report['run_id']}",
        "status": status,
    }
    witness = {**identity, "definition_hash": digest, "job_id": job, "status": status}
    if kind == "scenario":
        child.update(name=name, status=status)
        data["runner_resources_released"] = True
    else:
        data.update(mode="EditMode", child_job_ids=[job], summary={"total": 1, state: 1})
        if kind == "profile":
            witness["child_job_ids"] = [job]
        else:
            data["test_result"] = {"job_id": job, "full_name": name, "state": state.title()}
    row = {**identity, "state": state, "definition_hash": digest, "job_id": job, "evidence": data}
    report["children"].append(child)
    report["executed_checks"].append(witness)
    report["selected_check_results"] = [row]
    if state == "failed":
        report["state"] = state
    path.write_text(json.dumps(report))
    return report


@pytest.mark.parametrize("kind", ["test", "profile", "scenario"])
def test_editor_check_requires_its_own_witness(tmp_path, kind):
    capture = make_capture(tmp_path, 1)
    report = with_editor_check(capture, kind)
    row = report["selected_check_results"][0]
    key = (kind, row["id"])
    assert read_run(*capture).checks[key]["state"] == "passed"
    report["executed_checks"].pop()
    capture[0].write_text(json.dumps(report))
    assert read_run(*capture).checks[key]["state"] == "incomplete"


@pytest.mark.parametrize(
    "mutation",
    [
        "player_job",
        "wrong_owner",
        "wrong_kind",
        "refused",
        "unsettled",
        "wrong_source",
        "wrong_definition",
        "other_leaf",
        "missing_leaf",
        "console_failure",
    ],
)
def test_unwitnessed_named_test_cannot_claim_the_native_result(tmp_path, mutation):
    capture = make_capture(tmp_path, 1)
    report = with_editor_check(capture)
    row = report["selected_check_results"][0]
    child = report["children"][-1]
    evidence = row["evidence"]
    if mutation == "player_job":
        report["children"].pop()
        job = report["children"][0]["job_id"]
        row["job_id"] = report["executed_checks"][-1]["job_id"] = job
        evidence["child_job_ids"] = [job]
        evidence["test_result"]["job_id"] = job
    elif mutation == "wrong_owner":
        child["check_id"] = "Other.Test"
    elif mutation == "wrong_kind":
        child["kind"] = "analysis"
    elif mutation == "refused":
        child["dispatch"] = "refused"
    elif mutation == "unsettled":
        child["settled"] = False
    elif mutation == "wrong_source":
        evidence["candidate_source_revision"] = "0" * 64
    elif mutation == "wrong_definition":
        report["executed_checks"][-1]["definition_hash"] = "f" * 64
    elif mutation == "other_leaf":
        evidence["test_result"]["full_name"] = "Doors.Closes"
    elif mutation == "missing_leaf":
        del evidence["test_result"]
    else:
        row["state"] = "failed"
    capture[0].write_text(json.dumps(report))
    assert read_run(*capture).checks[("test", "Doors.Opens")]["state"] == "incomplete"


def test_unmapped_change_is_visible_even_without_selected_execution(tmp_path):
    before = read_run(*make_capture(tmp_path, 1))
    capture = make_capture(tmp_path, 2, base_manifest=before.manifest, base_source=before.source)
    report = json.loads(capture[0].read_text())["data"]
    report["comparison"]["selected_checks"]["outstanding"] = ["unmapped_affected_paths"]
    capture[0].write_text(json.dumps(report))
    result = compare_runs(before, read_run(*capture))
    assert result["coverage_complete"] is False
    assert result["outstanding_selection_reasons"] == ["unmapped_affected_paths"]
    assert result["state"] == "incomplete"


def test_incomplete_editor_coverage_preserves_independent_player_regression(tmp_path):
    a = make_capture(tmp_path, 1)
    report = with_editor_check(a)
    report["state"] = "incomplete"
    report["selected_check_results"][0]["state"] = "incomplete"
    a[0].write_text(json.dumps(report))
    before = read_run(*a)
    b = make_capture(
        tmp_path, 2, "failed", base_manifest=before.manifest, base_source=before.source
    )
    result = CliRunner().invoke(
        cli,
        [
            "--no-project-context",
            "--format",
            "json",
            "verification-evidence",
            "compare",
            "--baseline",
            *(str(p) for p in a),
            "--candidate",
            *(str(p) for p in b),
        ],
    )
    assert result.exit_code == 1, result.output
    data = json.loads(result.output)
    assert data["state"] == "regressed"
    assert data["coverage_complete"] is False
    assert next(r for r in data["checks"] if r["id"] == "doors")["classification"] == "new_failure"


def test_distinct_player_failure_components_are_classified_as_changed(tmp_path):
    a = make_capture(tmp_path, 1, "failed")
    before = read_run(*a)
    b = make_capture(
        tmp_path, 2, "failed", base_manifest=before.manifest, base_source=before.source
    )
    for capture, component in zip((a, b), ("Gate", "Latch"), strict=True):
        native = json.loads(capture[1].read_text())
        native["failure"]["component"] = component
        capture[1].write_text(json.dumps(native))
    result = compare_runs(read_run(*a), read_run(*b))
    assert (
        next(r for r in result["checks"] if r["kind"] == "scenario")["classification"]
        == "changed_failure"
    )


@pytest.mark.parametrize(
    "blocked",
    [
        "stale",
        "missing_final",
        "current_mismatch",
        "partial_chunk",
        "progress_error",
        "persistence_error",
    ],
)
def test_stale_or_impaired_run_cannot_establish_change(tmp_path, blocked):
    before = read_run(*make_capture(tmp_path, 1))
    capture = make_capture(
        tmp_path, 2, "failed", base_manifest=before.manifest, base_source=before.source
    )
    report = json.loads(capture[0].read_text())["data"]
    if blocked == "stale":
        report["state"] = "stale"
    elif blocked == "missing_final":
        report["stages"].pop()
    elif blocked == "current_mismatch":
        report["comparison"]["live_matches_candidate"] = False
    elif blocked == "partial_chunk":
        report["latest_input_inventory"] = {"candidate": {"complete": False}}
    else:
        native = json.loads(capture[1].read_text())
        native[blocked] = "artifact_write_failed"
        capture[1].write_text(json.dumps(native))
    capture[0].write_text(json.dumps(report))
    assert compare_runs(before, read_run(*capture))["state"] == "incomplete"


def test_failed_step_cannot_establish_a_passing_repair(tmp_path):
    before = read_run(*make_capture(tmp_path, 1, "failed"))
    capture = make_capture(tmp_path, 2, base_manifest=before.manifest, base_source=before.source)
    native = json.loads(capture[1].read_text())
    native["steps"] = [{"stage": "cleanup", "status": "failed"}]
    capture[1].write_text(json.dumps(native))
    assert compare_runs(before, read_run(*capture))["state"] == "incomplete"


def _repair_captures(tmp_path):
    baseline = make_capture(tmp_path, 1, "failed")
    before = read_run(*baseline)
    capture = make_capture(tmp_path, 2, base_manifest=before.manifest, base_source=before.source)
    return baseline, capture, make_capture(tmp_path, 3, "failed")


def _set_replay(controls, *, effective_only):
    controls.update(replay_seed=42, start_delay_frames=3)
    if not effective_only:
        controls.update(
            requested_replay_seed=42, requested_start_delay_frames=3, replay_seed_applied=True
        )


@pytest.mark.parametrize(
    "change",
    [
        "legacy",
        "passed",
        "failed",
        "skipped",
        "partial",
        "version",
        "id",
        "time",
        "failure",
        "cleanup_failures",
        "replay_valid",
        "replay_legacy",
        "replay_seed",
        "replay_delay",
        "replay_unapplied",
        "replay_partial",
        "replay_bool",
    ],
)
def test_player_contradiction_cannot_establish_repair_or_history_baseline(tmp_path, change):
    baseline, capture, failed = _repair_captures(tmp_path)
    native = json.loads(capture[1].read_bytes())
    if change.startswith("replay_"):
        for path in (baseline[1], capture[1], failed[1]):
            record = json.loads(path.read_bytes())
            _set_replay(record["reproduction"], effective_only=change == "replay_legacy")
            path.write_text(json.dumps(record))
        native = json.loads(capture[1].read_bytes())
        controls = native["reproduction"]
        if change == "replay_seed":
            controls["requested_replay_seed"] = 43
        if change == "replay_delay":
            controls["requested_start_delay_frames"] = 2
        if change == "replay_unapplied":
            controls["replay_seed_applied"] = False
        if change == "replay_partial":
            del controls["requested_replay_seed"]
        if change == "replay_bool":
            controls["replay_seed_applied"] = 1
    native["steps"] = [{"stage": "cleanup", "iteration": 1, "status": "passed"}]
    row = {"iteration": 1, "status": "passed", "started_unix_ms": 1, "finished_unix_ms": 2}
    if change != "legacy":
        native.update(iteration_results_version=1, iteration_results=[row])
    if change == "failed":
        row["status"] = "failed"
    elif change == "skipped":
        row.update(status="skipped", started_unix_ms=None)
    elif change == "partial":
        del native["iteration_results_version"]
    elif change == "version":
        native["iteration_results_version"] = True
    elif change == "id":
        row["iteration"] = 2
    elif change == "time":
        row["finished_unix_ms"] = 0
    elif change in ("failure", "cleanup_failures"):
        failure = {"code": "condition_unmet", "message": "gate missing"}
        native[change] = failure if change == "failure" else [failure]
    capture[1].write_text(json.dumps(native))
    valid = change in ("legacy", "passed", "replay_valid", "replay_legacy")
    _assert_repair_and_history(tmp_path, baseline, capture, failed, valid)


@pytest.mark.parametrize("effective_only", [False, True], ids=["requested", "effective-only"])
@pytest.mark.parametrize(
    ("mode", "valid"),
    [
        pytest.param({}, True, id="v2"),
        pytest.param({"player_schema_version": 1}, False, id="v1"),
        pytest.param({"player_schema_version": 2.0}, False, id="float-schema"),
        pytest.param({"player_schema_version": None}, False, id="null-schema"),
        pytest.param({"soak": {"requested_iterations": 100, "status": "failed"}}, False, id="soak"),
        pytest.param({"soak": {}}, False, id="empty-soak"),
        pytest.param({"repeat_count": 2}, False, id="repeated"),
    ],
)
def test_controlled_replay_requires_one_compatible_player_run(
    tmp_path, effective_only, mode, valid
):
    baseline, capture, failed = _repair_captures(tmp_path)
    # Keep the effective conditions identical even for the unsupported multi-run mode.
    repeats = mode.get("repeat_count", 1)
    for path in (baseline[1], capture[1], failed[1]):
        native = json.loads(path.read_bytes())
        native.update(player_schema_version=2, repeat_count=repeats)
        _set_replay(native["reproduction"], effective_only=effective_only)
        if path == capture[1]:
            native.update(mode)
            native["steps"] = [
                {"stage": "cleanup", "iteration": i, "status": "passed"}
                for i in range(1, repeats + 1)
            ]
            native["iteration_results_version"] = 1
            native["iteration_results"] = [
                {
                    "iteration": i,
                    "status": "passed",
                    "started_unix_ms": 2 * i - 1,
                    "finished_unix_ms": 2 * i,
                }
                for i in range(1, repeats + 1)
            ]
        path.write_text(json.dumps(native))
    _assert_repair_and_history(
        tmp_path, baseline, capture, failed, valid, failed_valid=repeats == 1
    )


@pytest.mark.parametrize(
    ("schema", "repeats", "mode"),
    [
        pytest.param(False, 1, {}, id="legacy"),
        pytest.param(True, 2, {}, id="unseeded-repeat"),
        pytest.param(
            True, 1, {"soak": {"requested_iterations": 100, "status": "failed"}}, id="soak"
        ),
        pytest.param(True, 1, {"soak": {}}, id="empty-soak"),
        pytest.param(False, 1, {"soak": {}}, id="legacy-with-soak"),
        pytest.param(True, 1, {"player_suite": {"isolation": "fresh-process"}}, id="suite-child"),
        pytest.param(True, 1, {"player_schema_version": 1}, id="v1"),
        pytest.param(True, 1, {"player_schema_version": True}, id="boolean-schema"),
        pytest.param(True, 1, {"player_schema_version": 2.0}, id="float-schema"),
        pytest.param(True, 1, {"player_schema_version": None}, id="null-schema"),
    ],
)
def test_unseeded_verification_requires_standalone_mode(tmp_path, schema, repeats, mode):
    baseline, capture, failed = _repair_captures(tmp_path)
    for path in (baseline[1], capture[1], failed[1]):
        native = json.loads(path.read_bytes())
        native["repeat_count"] = repeats
        if schema:
            native["player_schema_version"] = 2
            native["reproduction"].update(replay_seed=None, start_delay_frames=0)
        if path == capture[1]:
            native.update(mode)
            native.update(
                steps=[
                    {"stage": "cleanup", "iteration": i, "status": "passed"}
                    for i in range(1, repeats + 1)
                ],
                iteration_results_version=1,
                iteration_results=[
                    {
                        "iteration": i,
                        "status": "passed",
                        "started_unix_ms": 2 * i - 1,
                        "finished_unix_ms": 2 * i,
                    }
                    for i in range(1, repeats + 1)
                ],
            )
        path.write_text(json.dumps(native))
    _assert_repair_and_history(tmp_path, baseline, capture, failed, not mode)


@pytest.mark.parametrize(
    ("selected", "conflict"),
    [
        (selected, conflict)
        for selected in (False, True)
        for conflict in (
            None,
            ("child", "check_kind", "test"),
            ("child", "check_id", "other"),
            ("child", "definition_hash", "b" * 64),
            ("witness", "definition_hash", "b" * 64),
            ("reproduction", "source_revision", "b" * 64),
            ("reproduction", "source_revision", None),
        )
    ]
    + [
        (True, ("result", "id", "other")),
        (True, ("result", "kind", "test")),
        (True, ("result", "definition_hash", "b" * 64)),
        (True, ("evidence", "definition_hash", "b" * 64)),
        (True, ("evidence", "candidate_source_revision", "b" * 64)),
    ],
)
def test_supplied_player_identity_agrees_even_without_selection(tmp_path, selected, conflict):
    from unity_mcp_evidence.commands import offline_main

    baseline, capture, failed = _repair_captures(tmp_path)
    write_player_identity(capture, selected=selected, conflict=conflict)
    if conflict is None:
        _assert_repair_and_history(tmp_path, baseline, capture, failed, True)
        return

    arguments = ["compare", "--baseline", *map(str, baseline), "--candidate", *map(str, capture)]
    runner = CliRunner()
    offline = runner.invoke(offline_main, ["--format", "json", *arguments])
    online = runner.invoke(
        cli, ["--no-project-context", "--format", "json", "verification-evidence", *arguments]
    )
    message = (
        "identities or outcomes disagree"
        if conflict[0] == "reproduction"
        else "contradicts native evidence"
    )
    assert offline.exit_code == online.exit_code == 2, (offline.output, online.output)
    verdict = json.loads(offline.output)
    assert json.loads(online.output) == verdict
    assert verdict["state"] == "incomplete" and message in verdict["error"]

    history = tmp_path / "history.json"
    history.write_text(
        json.dumps(
            {
                "schema": "verification_build_history@1",
                "builds": [
                    {
                        "build_id": f"build-{i}",
                        "source_revision": f"{i:064x}",
                        "runs": [{"verification": pair[0].name, "native": pair[1].name}],
                    }
                    for i, pair in enumerate((capture, failed), 2)
                ],
            }
        )
    )
    result = runner.invoke(
        offline_main,
        ["--format", "json", "first-failure", str(history), "--kind", "scenario", "--id", "doors"],
    )
    assert result.exit_code == 2, result.output
    assert json.loads(result.output) == verdict

    target = tmp_path / "team.json"
    packing = runner.invoke(
        offline_main,
        ["--format", "json", "team", "pack-change", *arguments[1:], "--bundle", str(target)],
    )
    assert packing.exit_code == 2, packing.output
    assert json.loads(packing.output) == verdict
    assert not target.exists()


def _assert_repair_and_history(tmp_path, baseline, capture, failed, valid, *, failed_valid=True):
    from unity_mcp_evidence.commands import offline_main

    original = capture[1].read_bytes()
    compare = ["compare", "--baseline", *map(str, baseline), "--candidate", *map(str, capture)]
    runner = CliRunner()
    result = runner.invoke(
        cli, ["--no-project-context", "--format", "json", "verification-evidence", *compare]
    )
    assert result.exit_code == (0 if valid else 2), result.output
    data = json.loads(result.output)
    offline = runner.invoke(offline_main, ["--format", "json", *compare])
    assert offline.exit_code == result.exit_code and json.loads(offline.output) == data
    assert data["coverage_complete"] is valid
    assert data["state"] == ("no_new_failures" if valid else "incomplete")
    scenario = next(r for r in data["checks"] if r["id"] == "doors")
    assert scenario["classification"] == ("repaired" if valid else "incomplete")

    builds = []
    for pair in (capture, failed):
        run = read_run(*pair)
        builds.append(
            {
                "build_id": run.build_id,
                "source_revision": run.source,
                "runs": [{"verification": pair[0].name, "native": pair[1].name}],
            }
        )
    history = tmp_path / "history.json"
    history.write_text(json.dumps({"schema": "verification_build_history@1", "builds": builds}))
    history_args = ["first-failure", str(history), "--kind", "scenario", "--id", "doors"]
    observed = runner.invoke(
        offline_main,
        ["--format", "json", *history_args],
    )
    assert observed.exit_code == (1 if valid else 2), observed.output
    window = json.loads(observed.output)
    online_history = runner.invoke(
        cli, ["--no-project-context", "--format", "json", "verification-evidence", *history_args]
    )
    assert online_history.exit_code == observed.exit_code
    assert json.loads(online_history.output) == window
    expected = "first_failure" if valid else "missing_passing_baseline"
    assert window["state"] == (expected if failed_valid else "incomplete")
    assert window["last_observed_passing_build"] == (builds[0]["build_id"] if valid else None)
    assert window["first_observed_failing_build"] == (
        builds[1]["build_id"] if failed_valid else None
    )

    bundle = tmp_path / "team.json"
    exported = runner.invoke(
        offline_main,
        ["--format", "json", "team", "pack-change", *compare[1:], "--bundle", str(bundle)],
    )
    assert exported.exit_code == 0, exported.output
    receipt = json.loads(exported.output)
    assert receipt["state"] == data["state"]
    projection = json.loads(bundle.read_bytes())["roles"]["candidate"]["projection"]
    assert projection["inputs_confirmed"] is valid
    replayed = runner.invoke(
        offline_main,
        ["--format", "json", "team", "replay", str(bundle), "--sha256", receipt["bundle_sha256"]],
    )
    assert replayed.exit_code == result.exit_code
    assert json.loads(replayed.output)["state"] == data["state"]
    assert capture[1].read_bytes() == original


def test_mismatched_observation_types_do_not_compare_equal(tmp_path):
    captures = [make_capture(tmp_path, 1)]
    before = read_run(*captures[0])
    captures.append(
        make_capture(tmp_path, 2, base_manifest=before.manifest, base_source=before.source)
    )
    for capture, value in zip(captures, [True, 1], strict=True):
        report = json.loads(capture[0].read_text())["data"]
        report["stages"].append(
            {
                "name": "observed_state",
                "state": "passed",
                "evidence": {
                    "expected": {"open": value},
                    "observed": {"open": value},
                    "log_marker": "STATE ",
                },
            }
        )
        capture[0].write_text(json.dumps(report))
    assert compare_runs(*(read_run(*pair) for pair in captures))["different_conditions"] == [
        "expected_state"
    ]
    report["stages"][-1]["evidence"]["observed"] = {"open": True}
    captures[-1][0].write_text(json.dumps(report))
    with pytest.raises(ValueError, match="contradicts"):
        read_run(*captures[-1])


@pytest.mark.parametrize("legacy", [False, True])
def test_missing_marker_preserves_independent_native_regression(tmp_path, legacy):
    from cli.utils.verification_history import inspect_history
    from services.verification.player_candidate import StateCheck
    from services.verification.player_runner import _state_result

    baseline = make_capture(tmp_path, 1)
    before = read_run(*baseline)
    candidate = make_capture(
        tmp_path, 2, "failed", base_manifest=before.manifest, base_source=before.source
    )
    check = StateCheck(log_marker="STATE ", expected={"open": True})
    builds = []
    for pair, log in ((baseline, 'STATE {"open":true}'), (candidate, "no marker")):
        (tmp_path / "player.log").write_text(log, encoding="utf-8")
        state, evidence = _state_result(tmp_path, check)
        assert evidence["expected"] == check.expected
        if legacy and state == "incomplete":
            del evidence["expected"]
        report = json.loads(pair[0].read_text())["data"]
        report["stages"].append({"name": "observed_state", "state": state, "evidence": evidence})
        pair[0].write_text(json.dumps(report))
        builds.append(
            {
                "build_id": report["stages"][0]["evidence"]["build_id"],
                "source_revision": report["source_token"],
                "runs": [{"verification": pair[0].name, "native": pair[1].name}],
            }
        )
    result = compare_runs(read_run(*baseline), read_run(*candidate))
    assert result["state"] == "regressed" and result["coverage_complete"] is False
    assert {row["kind"]: row["classification"] for row in result["checks"]} == {
        "observation": "incomplete",
        "scenario": "new_failure",
        "stage": "unchanged_pass",
    }
    history = tmp_path / "history.json"
    history.write_text(json.dumps({"schema": "verification_build_history@1", "builds": builds}))
    assert inspect_history(history, "scenario", "doors")["state"] == "first_failure"
    assert inspect_history(history, "observation", "doors")["state"] == "incomplete"


@pytest.mark.parametrize(
    ("old", "new", "label", "code"),
    [
        ("passed", "failed", "new_failure", 1),
        ("failed", "failed", "existing_failure", 0),
        ("failed", "passed", "repaired", 0),
        ("passed", "passed", "unchanged_pass", 0),
    ],
)
def test_pr_classifies_bound_native_results_through_cli(tmp_path, old, new, label, code):
    a = make_capture(tmp_path, 1, old)
    left = read_run(*a)
    b = make_capture(tmp_path, 2, new, base_manifest=left.manifest, base_source=left.source)
    result = CliRunner().invoke(
        cli,
        [
            "--no-project-context",
            "--format",
            "json",
            "verification-evidence",
            "compare",
            "--baseline",
            *(str(p) for p in a),
            "--candidate",
            *(str(p) for p in b),
        ],
    )
    assert result.exit_code == code, result.output
    data = json.loads(result.output)
    assert next(r for r in data["checks"] if r["kind"] == "scenario")["classification"] == label


def test_pr_incomplete_for_unexecuted_check_and_wrong_target(tmp_path):
    a = read_run(*make_capture(tmp_path, 1))
    b = make_capture(tmp_path, 2, base_manifest=a.manifest, base_source=a.source)
    raw = json.loads(b[0].read_text())
    raw["data"]["additional_checks_outstanding"] = [{"kind": "test", "id": "navigation"}]
    b[0].write_text(json.dumps(raw))
    compared = compare_runs(a, read_run(*b))
    assert compared["state"] == "incomplete"
    assert compared["checks"][-1]["classification"] == "not_run"
    wrong = read_run(
        *make_capture(
            tmp_path, 3, platform="Android", base_manifest=a.manifest, base_source=a.source
        )
    )
    assert compare_runs(a, wrong)["different_conditions"] == ["platform"]


def test_pr_rejects_substituted_native_artifact_or_wrong_baseline(tmp_path):
    first = make_capture(tmp_path, 1)
    second = make_capture(tmp_path, 2)
    with pytest.raises(ValueError, match="identities"):
        read_run(first[0], second[1])
    with pytest.raises(ValueError, match="capture this baseline"):
        compare_runs(read_run(*first), read_run(*second))
    with pytest.raises(ValueError, match="Reused"):
        compare_runs(read_run(*first), read_run(*first))


@pytest.mark.parametrize(
    ("variant", "classification"),
    [
        ("marker", "not_comparable"),
        ("legacy", "incomplete"),
        ("missing", "incomplete"),
        ("wrong-type", "incomplete"),
        ("invalid-marker", "incomplete"),
        ("value", "new_failure"),
    ],
)
def test_observation_identity_must_match_in_pair_and_history(tmp_path, variant, classification):
    from cli.utils.verification_history import inspect_history
    from services.verification.player_candidate import StateCheck
    from services.verification.player_runner import _state_result

    baseline = make_capture(tmp_path, 1)
    before = read_run(*baseline)
    candidate = make_capture(tmp_path, 2, base_manifest=before.manifest, base_source=before.source)
    builds = []
    for index, pair in enumerate((baseline, candidate)):
        other_marker = index and variant == "marker"
        value = "false" if index and not other_marker else "true"
        (tmp_path / "player.log").write_text(
            'BEFORE {"open":false,"credits":47}\nAFTER {"open":' + value + ',"credits":47}\n'
        )
        check = StateCheck(
            log_marker="BEFORE " if other_marker else "AFTER ",
            expected={"open": True, "credits": 47},
        )
        state, evidence = _state_result(tmp_path, check)
        assert state == ("failed" if index else "passed")
        if index:
            if variant == "legacy":
                evidence.pop("log_marker", None)
            if variant == "missing":
                del evidence["observed"]["credits"]
            if variant == "wrong-type":
                evidence["log_marker"] = 3
            if variant == "invalid-marker":
                evidence["log_marker"] = "bad\n"
        report = json.loads(pair[0].read_text())["data"]
        report["stages"].append(dict(name="observed_state", state=state, evidence=evidence))
        if index:
            report["state"] = "failed"
        pair[0].write_text(json.dumps(report))
        builds.append(
            {
                "build_id": report["stages"][0]["evidence"]["build_id"],
                "source_revision": report["source_token"],
                "runs": [{"verification": pair[0].name, "native": pair[1].name}],
            }
        )
    result = compare_runs(read_run(*baseline), read_run(*candidate))
    row = next(r for r in result["checks"] if r["kind"] == "observation")
    assert row["classification"] == classification
    assert result["coverage_complete"] is (variant == "value")
    assert result["state"] == ("regressed" if variant == "value" else "incomplete")
    if variant == "marker":
        assert "log_marker" in result["different_conditions"]
    history = tmp_path / "history.json"
    history.write_text(json.dumps({"schema": "verification_build_history@1", "builds": builds}))
    assert inspect_history(history, "observation", "doors")["state"] == (
        "first_failure" if variant == "value" else "incomplete"
    )

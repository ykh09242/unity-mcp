"""Regression coverage for real Player evidence admission and owned process bounds."""

import hashlib
import json
from pathlib import Path
import re
import sys
import shutil
from types import SimpleNamespace

import pytest
import yaml

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import check_play_scenario_player_evidence as checker
from player_e2e_artifacts import contained, inventory, portable, verify_bundle, write_json
from player_e2e_process import Invocation, execute
from player_e2e_reports import check_progress, check_report, check_startup_progress_failure
from run_play_scenario_player_e2e import initialize


def test_player_publication_decision_inventory():
    """Classify new launcher and retained-report consumers before relying on their verdict."""
    root = Path(__file__).resolve().parents[2]
    sources = [
        *(root / "Server/src").rglob("*.py"),
        *(root / "tools").glob("*.py"),
        *(root / "TestProjects/VerificationProjects").glob("*.py"),
        *(root / "TestProjects/UnityMCPTests/Verification").glob("*.py"),
    ]
    pattern = re.compile(
        r"\brun_player\b|\bPlayerFinalReport\.model_validate\b|\bnative_finalized\("
        r"|\b(?:native|successful)_step_conflict\("
        r"|\bstructured_failure_conflict\(|\bvalidate_iteration_results\(|\brequire_published\("
        r"|\b(?:parse_progress|validate_replay_settings|validate_progress_history|validate_report_interval)\("
        r"|\b(?:ProgressObserver|admit_soak_run|read_request|check_request_scenario|check_recorded_progress|check_progress)\("
        r"|\b(?:check_case|check_direct_progress|check_requested_report|_check_publication_copies|_owned_identity)\("
        r"|\b(?:_OwnedProcessReceipt|_ProcessReceipt)\b|\brun_player_soak\("
        r"|\bread_soak_journal\(|\.regressed_from\("
        r"""|\bnative_publication_errors\(|\bread_json\(.*["']run\.json["']"""
    )
    observed = {}
    for source in sources:
        matches = pattern.findall(source.read_text(encoding="utf-8"))
        if matches:
            observed[source.relative_to(root).as_posix()] = len(matches)
    assert observed == {
        # The launcher owns process exit and the suite also checks the embedded report.
        "Server/src/cli/utils/play_scenario_player.py": 9,
        "Server/src/cli/utils/play_scenario_player_progress.py": 3,
        "Server/src/cli/commands/play_scenario.py": 3,
        "Server/src/cli/utils/play_scenario_player_session.py": 3,
        "Server/src/cli/utils/play_scenario_reports.py": 2,
        "Server/src/cli/utils/play_scenario_flakiness.py": 2,
        "Server/src/cli/utils/play_scenario_session_recovery.py": 1,
        "Server/src/cli/utils/play_scenario_iterations.py": 3,
        "Server/src/unity_mcp_evidence/play_scenario_iterations.py": 1,
        "Server/src/cli/utils/play_scenario_player_suite.py": 2,
        "Server/src/cli/utils/play_scenario_regression.py": 3,
        "Server/src/services/verification/player_runner.py": 2,
        "TestProjects/VerificationProjects/run_load_branches.py": 2,
        "TestProjects/VerificationProjects/run_projects.py": 2,
        # Replays and comparisons independently check the native observations.
        "Server/src/unity_mcp_evidence/play_scenario_report_json.py": 7,
        "Server/src/cli/utils/play_scenario_player_receipts.py": 12,
        "Server/src/unity_mcp_evidence/verification_change.py": 2,
        "Server/src/cli/commands/verification_configuration.py": 3,
        "Server/src/cli/utils/play_scenario_query_compare.py": 2,
        "Server/src/cli/utils/play_scenario_replay.py": 4,
        "Server/src/services/verification/loader_compare.py": 5,
        "Server/src/services/verification/reproduce.py": 2,
        "Server/src/services/verification/reproduction_verdict.py": 1,
        "tools/compare_player_pair_replays.py": 1,
        "TestProjects/UnityMCPTests/Verification/run_configuration_controls.py": 2,
        "TestProjects/UnityMCPTests/Verification/run_prefab_move.py": 5,
        # Soak also admits retained reports. Offline comparison requires null diagnostics.
        "Server/src/cli/utils/play_scenario_history_soak.py": 4,
        "Server/src/cli/utils/play_scenario_soak_compare_evidence.py": 4,
        "Server/src/cli/utils/play_scenario_soak.py": 1,
        "Server/src/cli/utils/play_scenario_soak_reports.py": 24,
        # Native gates include deliberate startup, stale-report and I/O failure witnesses.
        "tools/check_play_scenario_player_evidence.py": 13,
        "tools/run_play_scenario_player_e2e.py": 1,
        "tools/player_e2e_artifacts.py": 1,
        "tools/player_e2e_cli_evidence.py": 5,
        "tools/player_e2e_reports.py": 30,
        "tools/player_e2e_soak.py": 13,
    }


@pytest.fixture
def native(tmp_path):
    bundle = {
        "build_id": "b" * 32,
        "build_source_revision": "trusted-build",
        "payload_hash": "c" * 64,
        "definition_hash": "d" * 64,
        "definition": {"name": "fixture"},
    }
    request = {
        **{
            key: bundle[key]
            for key in ("build_id", "build_source_revision", "payload_hash", "definition_hash")
        },
        "schema_version": 2,
        "job_id": "a" * 32,
        "repeat_count": 1,
        "timeout_seconds": 30,
    }
    process = {
        "process_id": 123,
        "actual_exit_code": 1,
        "process_ended": True,
        "forced_termination": False,
        "started_unix_ms": 1000,
        "finished_unix_ms": 2000,
    }
    report = {
        "reproduction": {**bundle, "payload_verification": "launcher_admission"},
        "scenario": bundle["definition"],
        "job_id": request["job_id"],
        "repeat_count": 1,
        "timeout_seconds": 30,
        "execution_environment": "player",
        "player_schema_version": 2,
        "finalization_state": "completed",
        "runner_resources_released": True,
        "report_error": None,
        "status": "timed_out",
        "exit_code": 1,
        "started_unix_ms": 1100,
        "finished_unix_ms": 1900,
        "steps": [{"stage": "cleanup", "status": "passed"}],
    }
    write_json(tmp_path / "request.json", request)
    write_json(tmp_path / "run.json", report)
    return tmp_path, bundle, request, process, report


def test_valid_negative_native_outcome_is_truthful(native):
    directory, bundle, _, process, _ = native
    assert check_report(directory, bundle, process)["status"] == "timed_out"


def _progress(request, **fields):
    return {
        **{
            key: request[key]
            for key in (
                "job_id",
                "definition_hash",
                "build_id",
                "payload_hash",
                "build_source_revision",
            )
        },
        "schema_version": 1,
        "process_id": 123,
        "sequence": 2,
        "main_loop_sequence": 2,
        "heartbeat_unix_ms": 1400,
        "elapsed_ms": 10,
        "iteration": 1,
        "phase": "running",
        "stage": "main",
        "step_index": 0,
        "status": "running",
        "last_observation": None,
        **fields,
    }


@pytest.mark.parametrize(
    "case",
    ["success", "error", "cancel", "timeout", "hang", "crash", "stale-output", "missing-request"],
)
def test_direct_case_rechecks_published_request_and_final_progress(native, monkeypatch, case):
    """Change files only after the simulated process ends, before the runner takes inventory."""
    import run_play_scenario_player_e2e as runner

    root, bundle, _, process, report = native
    definition = bundle["definition"]
    wait = dict(action="wait_state", name="ready")
    definition.update(steps=[wait], cleanup_steps=[wait])
    bundle.update(
        scenario_name=definition["name"],
        definition_json=json.dumps(definition),
        executable="fixture.exe",
    )
    startup = case in {"stale-output", "missing-request"}

    def execute_case(invocation):
        directory = invocation.directory
        path = directory / "request.json"
        process.update(progress_observations=[], actual_exit_code=2 if startup else 1)
        if path.exists():
            process["request_sha256"] = hashlib.sha256(path.read_bytes()).hexdigest()
        log = ""
        if not startup:
            request = json.loads(path.read_bytes())
            process["progress_observations"] = [
                _progress(request, sequence=1, main_loop_sequence=1, heartbeat_unix_ms=1300),
                _progress(request),
            ]
            write_json(
                directory / "progress.json",
                _progress(request, sequence=3, main_loop_sequence=3, heartbeat_unix_ms=1500),
            )
            if case in ("hang", "crash"):
                log = "PLAYER_FIXTURE_AFTER_LIVE_UPDATES:" + case
                process.update(forced_termination=case == "hang", live_deadline_armed=True)
            else:
                process.update(
                    actual_exit_code=int(case != "success"), cancel_requested=case == "cancel"
                )
                report["reproduction"]["source_revision"] = request["source_revision"]
                report.update(
                    job_id=request["job_id"],
                    repeat_count=request["repeat_count"],
                    status={
                        "success": "succeeded",
                        "error": "failed",
                        "cancel": "cancelled",
                        "timeout": "timed_out",
                    }[case],
                    exit_code=process["actual_exit_code"],
                    steps=[
                        dict(wait, iteration=i + 1, stage=stage, step_index=0, status="passed")
                        for i in range(request["repeat_count"])
                        for stage in ("main", "cleanup")
                    ],
                )
                write_json(directory / "run.json", report)
        (directory / "process.log").write_text(log)
        write_json(directory / "launch.json", process)

    monkeypatch.setattr(runner, "execute", execute_case)

    def run(output):
        args = SimpleNamespace(output=output, session_id="f" * 32)
        runner.run_case(args, case, bundle, (root, root))

    run(root)
    directory = root / "cases" / case
    receipt = json.loads((directory / "receipt.json").read_bytes())
    checker.check_case(root, case, bundle, receipt)
    if case == "missing-request":
        mutations = [("request", {"job_id": "0" * 32}, "request")]
    elif startup:
        mutations = [
            ("request", change, "digest")
            for change in ({"timeout_seconds": 31}, {"scenario_name": "other"})
        ]
        mutations.append(("launch", {}, "digest"))
    else:
        mutations = [
            ("progress", {"heartbeat_unix_ms": 2001}, "process lifetime"),
            ("progress", {"process_id": 321}, "process identity"),
            ("progress", {"sequence": 1, "main_loop_sequence": 1}, "regressed"),
        ]

    for index, (artifact, change, message) in enumerate(mutations):
        output = root / str(index)
        target = output / "cases" / case

        def mutate_before_inventory(path, target=target, artifact=artifact, change=change):
            assert path == target
            file = path / f"{artifact}.json"
            original = json.loads(file.read_bytes()) if file.exists() else {}
            if artifact == "launch":
                del original["request_sha256"]
            file.write_text(json.dumps({**original, **change}))
            return inventory(path)

        monkeypatch.setattr(runner, "inventory", mutate_before_inventory)
        with pytest.raises(ValueError, match=message):
            run(output)
        assert not (target / "receipt.json").exists()
        receipt["artifact_hashes"] = {row["path"]: row["sha256"] for row in inventory(target)}
        with pytest.raises(ValueError, match=message):
            checker.check_case(output, case, bundle, receipt)


@pytest.mark.parametrize(
    "samples,wide,change",
    [
        (128, False, None),
        (128, False, "heartbeat"),
        (129, False, None),
        (129, False, "heartbeat"),
        (80, True, None),
        (80, True, "heartbeat"),
        (2, False, "started_unix_ms"),
        (2, False, "finished_unix_ms"),
        (2, False, "scenario_name"),
        (2, False, "timeout_seconds"),
    ],
)
def test_launch_and_reopened_evidence_agree(native, monkeypatch, samples, wide, change):
    """One observation per virtual second, with a real bounded launcher and artifact readers."""
    from io import BytesIO
    import os

    from cli.utils import play_scenario_player as player
    from cli.utils.play_scenario_player_receipts import native_finalized
    from player_e2e_cli_evidence import check_cli

    directory, bundle, _, _, report = native
    build = directory / "build"
    build.mkdir()
    scene = "Assets/Menu.unity"
    wait = dict(name="Ready", action="wait_state", state_id="game", state_equals=True)
    definition = bundle["definition"]
    definition.update(
        steps=[dict(name="Menu", action="load_scene", scene=scene), wait],
        cleanup_steps=[{**wait, "name": "Cleanup"}],
    )
    executable = "MCPScenarioPlayer.exe"
    (build / executable).write_bytes(b"fixture")
    inventory_for_player = inventory(build)
    bundle.update(
        schema_version=2,
        executable=executable,
        scenario_name=definition["name"],
        scene_paths=[scene],
        unity_version="fixture",
        package_version="fixture",
        definition_json=json.dumps(definition),
        payload_inventory=inventory_for_player,
        payload_inventory_json=json.dumps(
            inventory_for_player, sort_keys=True, separators=(",", ":")
        ),
    )
    bundle["definition_hash"] = hashlib.sha256(bundle["definition_json"].encode()).hexdigest()
    bundle["payload_hash"] = hashlib.sha256(bundle["payload_inventory_json"].encode()).hexdigest()
    write_json(build / "scenario-bundle.json", bundle)
    report.update(
        reproduction={**bundle, "payload_verification": "launcher_admission"},
        status="succeeded",
        exit_code=0,
        repeat_count=2,
        started_unix_ms=999 if change == "started_unix_ms" else 1000,
        finished_unix_ms=150001 if change == "finished_unix_ms" else 150000,
        iteration_results_version=1,
        iteration_results=[
            dict(
                iteration=i, status="passed", started_unix_ms=start, finished_unix_ms=start + 70000
            )
            for i, start in ((1, 1000), (2, 71000))
        ],
        steps=[
            dict(**step, stage=stage, step_index=index, iteration=i, status="passed")
            for i in (1, 2)
            for stage, key in (("main", "steps"), ("cleanup", "cleanup_steps"))
            for index, step in enumerate(definition[key])
        ],
    )
    target = directory / "cli-output" / report["job_id"]
    published = []
    tick = 0

    def publish_sample():
        progress = _progress(
            json.loads(published[0]),
            sequence=tick + 1,
            main_loop_sequence=tick + 1,
            elapsed_ms=tick * 1000,
            heartbeat_unix_ms=999 if not tick and change == "heartbeat" else 1000 + tick * 1000,
            iteration=1 if tick < 70 else 2,
            phase="상" * 64 if wide else "running",
            stage="상" * 64 if wide else "main",
        )
        (target / "progress.json").write_text(json.dumps(progress))

    def launch(args, **_kwargs):
        request_path = Path(args[2])
        published.append(request_path.read_bytes())
        request = json.loads(published[0])
        assert published[0] == (json.dumps(request) + os.linesep).encode()
        if change in ("scenario_name", "timeout_seconds"):
            request[change] = "other-scenario" if change == "scenario_name" else 301
            request_path.write_text(json.dumps(request) + "\n")
        write_json(target / "run.json", report)
        publish_sample()
        return SimpleNamespace(
            pid=123,
            stdout=BytesIO(),
            returncode=0,
            poll=lambda: 0 if tick >= samples else None,
            wait=lambda timeout: 0,
        )

    def advance(_seconds):
        nonlocal tick
        tick += 1
        if tick < samples:
            publish_sample()

    monkeypatch.setattr(player, "subprocess", SimpleNamespace(Popen=launch, PIPE=-1, STDOUT=-2))
    monkeypatch.setattr(player, "time", SimpleNamespace(monotonic=lambda: tick, sleep=advance))
    monkeypatch.setattr(player, "scenario_unix_ms", iter((1000, 150000)).__next__)
    options = player.PlayerRunOptions(
        build,
        target.parent,
        timeout_seconds=300,
        repeat_count=2,
        player_job_id=report["job_id"],
    )
    report["timeout_seconds"] = 300
    if change in (None, "heartbeat"):
        outcome = player.run_player(options)
        assert outcome.exit_code == int(change is not None)
        assert outcome.client_error == ("player_progress_invalid" if change else None)
    else:
        with pytest.raises(player.PlayerLaunchError, match="player_report_invalid"):
            player.run_player(options)
    request, process, diagnostics, saved = (
        json.loads((target / f"{name}.json").read_bytes())
        for name in ("request", "process", "diagnostics", "run")
    )
    assert process["request_sha256"] == hashlib.sha256(published[0]).hexdigest()
    assert saved == report and process["actual_exit_code"] == 0
    history = process["progress_observations"]
    retained = samples - int(change == "heartbeat")
    assert len(history) < retained if wide else len(history) == min(retained, 128)
    assert history[-1]["sequence"] == samples
    assert native_finalized(saved, process, diagnostics, request=request) is (change is None)
    parent = dict(actual_exit_code=0, forced_termination=False)
    if change is None:
        check_cli(directory, bundle, parent, "cli-succeeded")
    else:
        with pytest.raises(ValueError):
            check_cli(directory, bundle, parent, "cli-succeeded")
        (target / "diagnostics.json").unlink()
        if change == "scenario_name":
            # An older run may lack the launcher's original request digest.
            process.pop("request_sha256")
            (target / "process.json").write_text(json.dumps(process))
        with pytest.raises(ValueError):
            check_cli(directory, bundle, parent, "cli-succeeded")


@pytest.mark.parametrize(
    "change",
    [
        "iteration",
        "boolean",
        "regression",
        "same-sequence",
        "replay",
        "before",
        "after",
        "diagnostics",
        "heartbeat",
        "sample-only",
    ],
)
def test_retained_child_and_cli_checker_agree_on_lifecycle(native, change):
    from cli.utils.play_scenario_player_receipts import native_finalized
    from player_e2e_cli_evidence import check_child

    directory, bundle, request, process, report = native
    definition = bundle["definition"]
    definition["steps"] = [{"name": "Read", "action": "wait_state"}]
    definition["cleanup_steps"] = [{"name": "Release", "action": "wait_state"}]
    request["repeat_count"] = 2
    report.update(
        status="succeeded",
        exit_code=0,
        repeat_count=2,
        steps=[
            {
                **definition[key][0],
                "stage": stage,
                "step_index": 0,
                "iteration": n,
                "status": "passed",
            }
            for n in (1, 2)
            for stage, key in (("main", "steps"), ("cleanup", "cleanup_steps"))
        ],
    )
    final = _progress(request, iteration=2)
    fields = (
        "sequence",
        "main_loop_sequence",
        "heartbeat_unix_ms",
        "elapsed_ms",
        "phase",
        "iteration",
        "stage",
        "step_index",
        "status",
    )
    sample = {key: final[key] for key in fields}
    process.update(job_id=request["job_id"], actual_exit_code=0, progress_observations=[sample])
    diagnostics = dict(
        job_id=request["job_id"],
        process_id=123,
        process_exit_code=0,
        cleanup_state="native_finalized",
        deadline_reached=False,
        heartbeat_observed=True,
        payload_verification="launcher_admission",
        last_progress=final,
    )

    def publish():
        for name, record in (
            ("request", request),
            ("process", process),
            ("progress", final),
            ("run", report),
            ("diagnostics", diagnostics),
        ):
            (directory / f"{name}.json").write_text(json.dumps(record))

    publish()
    assert check_child(directory, bundle, external_progress=[final]) == report
    with pytest.raises(ValueError, match="process lifetime"):
        check_child(
            directory,
            bundle,
            external_progress=[{**final, "heartbeat_unix_ms": process["finished_unix_ms"] + 1}],
        )
    assert native_finalized(report, process, diagnostics, request=request)
    (directory / "diagnostics.json").unlink()
    assert check_child(directory, bundle) == report
    if change == "iteration":
        import hashlib

        digest = hashlib.sha256((directory / "request.json").read_bytes()).hexdigest()
        for with_diagnostics in (False, True):
            if with_diagnostics:
                (directory / "diagnostics.json").write_text(json.dumps(diagnostics))
            for field, bad in (
                ("request_sha256", None),
                ("request_sha256", "f" * 64),
                ("job_id", "f" * 32),
            ):
                record = {**process, "request_sha256": digest}
                (directory / "process.json").write_text(json.dumps(record))
                assert check_child(directory, bundle) == report
                record[field] = bad
                (directory / "process.json").write_text(json.dumps(record))
                with pytest.raises(ValueError, match="Process (job|request digest)"):
                    check_child(directory, bundle)
    if change == "iteration" or change == "boolean":
        final["iteration"] = sample["iteration"] = 3 if change == "iteration" else True
    elif change == "regression":
        final.update(iteration=1, sequence=3, main_loop_sequence=3)
    elif change == "same-sequence":
        final["elapsed_ms"] += 1
    elif change == "replay":
        report["reproduction"].update(replay_seed=42, start_delay_frames=3)
    elif change == "before":
        process["started_unix_ms"] = 1101
    elif change == "diagnostics":
        diagnostics["last_progress"] = {**final, "iteration": 3}
    elif change == "heartbeat":
        diagnostics["heartbeat_observed"] = False
    elif change == "sample-only":
        sample["iteration"] = True
    else:
        process["finished_unix_ms"] = 1001
    publish()
    with pytest.raises(ValueError):
        check_child(directory, bundle)
    assert not native_finalized(report, process, diagnostics, request=request)


@pytest.mark.parametrize("case", ["iteration-cancel", "iteration-timeout"])
def test_interrupted_iteration_rechecks_supplied_diagnostics(native, case):
    from cli.utils.play_scenario_player_progress import parse_progress
    from player_e2e_iterations import check_iteration_case

    directory, bundle, request, process, report = native
    target = directory / "cli-output" / request["job_id"]
    target.mkdir(parents=True)
    status = "cancelled" if case == "iteration-cancel" else "timed_out"
    request.update(repeat_count=3, scenario_name=bundle["definition"]["name"])
    bundle["definition"].update(steps=[{}, {}, {}], cleanup_steps=[{}])
    report.update(
        status=status,
        repeat_count=3,
        iteration_results_version=1,
        iteration_results=[
            dict(iteration=1, status="passed", started_unix_ms=1100, finished_unix_ms=1200),
            dict(iteration=2, status=status, started_unix_ms=1300, finished_unix_ms=1900),
            dict(iteration=3, status="skipped", started_unix_ms=None, finished_unix_ms=1900),
        ],
        failure=dict(iteration=2, stage="main", step_index=2),
        steps=[
            dict(
                iteration=i,
                stage=stage,
                step_index=step,
                status=("skipped" if i == 3 else status if i == 2 and step == 2 else "passed"),
            )
            for i in (1, 2, 3)
            for stage, step in (("main", 0), ("main", 1), ("main", 2), ("cleanup", 0))
        ],
    )
    last = _progress(request, iteration=2, step_index=2)
    final = {**last, "sequence": 3, "main_loop_sequence": 3, "heartbeat_unix_ms": 1500}
    process.update(
        job_id=request["job_id"], progress_observations=[parse_progress(last, 3).sample()]
    )
    for name, data in (
        ("run", report),
        ("request", request),
        ("process", process),
        ("progress", final),
    ):
        write_json(target / f"{name}.json", data)
    invocation = dict(
        actual_exit_code=1,
        forced_termination=False,
        cancel_requested=status == "cancelled",
        progress_observations=[last],
    )
    check_iteration_case(directory, bundle, invocation, case)
    diagnostics = dict(
        job_id=request["job_id"],
        process_id=123,
        process_exit_code=1,
        last_progress=last,
        heartbeat_observed=True,
        deadline_reached=status == "timed_out",
        cleanup_state="native_finalized",
        payload_verification="launcher_admission",
    )
    path = target / "diagnostics.json"
    write_json(path, diagnostics)
    check_iteration_case(directory, bundle, invocation, case)
    if case == "iteration-timeout":
        check_iteration_case(directory, bundle, {**invocation, "progress_observations": []}, case)
    # The external cancellation witness can fall between independent launcher reads.
    earlier = dict(last, sequence=1, main_loop_sequence=1, heartbeat_unix_ms=1300)
    independent = {**invocation, "progress_observations": [earlier]}
    check_iteration_case(directory, bundle, independent, case)
    for heartbeat, iteration in ((1300, 1), (1450, 2)):
        earlier["heartbeat_unix_ms"] = heartbeat
        internal = dict(last, iteration=iteration)
        (target / "process.json").write_text(
            json.dumps(dict(process, progress_observations=[parse_progress(internal, 3).sample()]))
        )
        path.write_text(json.dumps(dict(diagnostics, last_progress=internal)))
        with pytest.raises(ValueError, match="publication.*regressed"):
            check_iteration_case(directory, bundle, independent, case)
    for change in ({"heartbeat_unix_ms": 1401}, {"step_index": 1}, {"iteration": 1}):
        with pytest.raises(ValueError, match="publication"):
            check_iteration_case(
                directory,
                bundle,
                {**invocation, "progress_observations": [{**last, **change}]},
                case,
            )
    with pytest.raises(ValueError, match="process lifetime"):
        check_iteration_case(
            directory,
            bundle,
            {**invocation, "progress_observations": [{**last, "heartbeat_unix_ms": 2001}]},
            case,
        )
    for change in (
        {"heartbeat_unix_ms": 2001},
        {"heartbeat_unix_ms": 999},
        {"process_id": 321},
        {"job_id": "f" * 32},
        {"sequence": 1, "main_loop_sequence": 1},
        {"sequence": 4, "main_loop_sequence": 4},
        {"elapsed_ms": 11},
        {"iteration": 4},
    ):
        path.write_text(json.dumps({**diagnostics, "last_progress": {**last, **change}}))
        with pytest.raises(ValueError):
            check_iteration_case(directory, bundle, invocation, case)


@pytest.mark.parametrize(("require_cleanup", "declared"), [(True, False), (False, True)])
def test_missing_cleanup_cannot_satisfy_a_required_body(native, require_cleanup, declared):
    directory, bundle, _, process, report = native
    if declared:
        bundle["definition"]["cleanup_steps"] = [{"name": "cleanup", "action": "wait_state"}]
    report["steps"] = []
    (directory / "run.json").write_text(json.dumps(report), encoding="utf-8")
    with pytest.raises(ValueError, match="Native cleanup body did not pass"):
        check_report(directory, bundle, process, require_cleanup=require_cleanup)


def test_optional_cleanup_allows_an_undeclared_body(native):
    directory, bundle, _, process, report = native
    report["steps"] = []
    (directory / "run.json").write_text(json.dumps(report), encoding="utf-8")
    assert check_report(directory, bundle, process, require_cleanup=False)["status"] == "timed_out"


@pytest.mark.parametrize(
    "count,message,step_status,expected_error",
    [
        (1, "PLAYER_FIXTURE_BEFORE_FIRST_UPDATE_ERROR", "skipped", None),
        (0, "", "skipped", "Bootstrap Start error"),
        (1, "unrelated error", "skipped", "Bootstrap Start error"),
        (2, "PLAYER_FIXTURE_BEFORE_FIRST_UPDATE_ERROR", "skipped", "Bootstrap Start error"),
        (1, "PLAYER_FIXTURE_BEFORE_FIRST_UPDATE_ERROR", "passed", "dispatched scenario steps"),
    ],
)
def test_startup_log_case_requires_single_error_before_any_step(
    native, count, message, step_status, expected_error
):
    root, bundle, request, process, report = native
    directory = root / "cases" / "startup-log"
    directory.mkdir(parents=True)
    bundle["definition"]["steps"] = [{"action": "wait_state"}]
    skipped = {
        "status": "skipped",
        "started_unix_ms": None,
        "finished_unix_ms": report["finished_unix_ms"],
    }
    report.update(
        status="failed",
        failure={"code": "unexpected_log"},
        unexpected_log_count=count,
        unexpected_log_error=message,
        iteration_results_version=1,
        iteration_results=[{**skipped, "iteration": 1}],
        steps=[{**skipped, "stage": "main", "status": step_status}],
    )
    process["progress_observations"] = [
        _progress(
            request, sequence=1, main_loop_sequence=1, heartbeat_unix_ms=report["finished_unix_ms"]
        )
    ]
    for filename, value in (
        ("request.json", request),
        ("run.json", report),
        ("launch.json", process),
    ):
        write_json(directory / filename, value)
    receipt = {
        "completed_unix_ms": process["finished_unix_ms"],
        "artifact_hashes": {row["path"]: row["sha256"] for row in inventory(directory)},
    }
    if expected_error:
        with pytest.raises(ValueError, match=expected_error):
            checker.check_case(root, "startup-log", bundle, receipt)
    else:
        checker.check_case(root, "startup-log", bundle, receipt)


@pytest.fixture
def startup_failure(native):
    """Synthetic checker inputs mirror the independently executed native startup case."""
    from xml.etree import ElementTree

    directory, bundle, request, process, report = native
    child = directory / "cli-output" / request["job_id"]
    child.mkdir(parents=True)
    message = "UnauthorizedAccessException: progress.json.tmp denied"
    progress_error = "Player progress publication failed: " + message
    request["repeat_count"] = 3
    report.update(
        repeat_count=3,
        status="failed",
        phase="finished",
        exit_code=2,
        error=message,
        progress_error=progress_error,
        report_error=progress_error,
        failure={"code": "player_progress_failed", "message": progress_error},
        steps=[],
        iteration_results_version=1,
        iteration_results=[
            {
                "iteration": index,
                "status": "skipped",
                "started_unix_ms": None,
                "finished_unix_ms": report["finished_unix_ms"],
            }
            for index in (1, 2, 3)
        ],
    )
    native_process = {**process, "actual_exit_code": 2, "progress_observations": []}
    write_json(child / "request.json", request)
    write_json(child / "run.json", report)
    write_json(child / "process.json", native_process)
    write_json(child / "diagnostics.json", {"cleanup_state": "native_finalized"})
    (directory / "process.log").write_text(json.dumps({"success": False, "data": report}))
    junit = ElementTree.Element("testsuite")
    ElementTree.SubElement(junit, "failure").text = message
    ElementTree.ElementTree(junit).write(child / "junit.xml", encoding="utf-8")
    return directory, bundle, process, child, report


def test_native_startup_failure_is_admitted_with_zero_attempted_repeats(startup_failure):
    directory, bundle, process, _, _ = startup_failure
    check_startup_progress_failure(directory, bundle, process)


@pytest.mark.parametrize(
    "mutation",
    [
        "pending",
        "attempted",
        "unfinished",
        "missing_error",
        "cli_rejected",
        "invalid_junit",
        "progress",
    ],
)
def test_startup_checker_rejects_unfinished_or_fabricated_native_evidence(
    startup_failure, mutation
):
    directory, bundle, process, child, report = startup_failure
    if mutation == "pending":
        report["iteration_results"][0]["status"] = "pending"
    elif mutation == "attempted":
        report["iteration_results"][0]["started_unix_ms"] = 1100
    elif mutation == "unfinished":
        report["iteration_results"][0]["finished_unix_ms"] = None
    elif mutation == "missing_error":
        report["progress_error"] = None
    elif mutation == "cli_rejected":
        (directory / "process.log").write_text("Error: player_report_invalid")
    elif mutation == "progress":
        last = _progress(json.loads((child / "request.json").read_bytes()))
        (child / "diagnostics.json").write_text(
            json.dumps({"cleanup_state": "native_finalized", "last_progress": last})
        )
    else:
        (child / "junit.xml").write_text("<testsuite>\u0001</testsuite>")
    (child / "run.json").write_text(json.dumps(report))
    if mutation != "cli_rejected":
        (directory / "process.log").write_text(json.dumps({"success": False, "data": report}))
    from xml.etree import ElementTree

    with pytest.raises((ValueError, ElementTree.ParseError)):
        check_startup_progress_failure(directory, bundle, process)


@pytest.mark.parametrize(
    "field,value",
    [
        ("job_id", "e" * 32),
        ("status", "succeeded"),
        ("finalization_state", "running"),
        ("report_error", "persist-failed"),
        ("persistence_error", {"stage": "final", "error": "save failed"}),
        ("progress_error", "journal failed"),
        ("runner_resources_released", False),
        ("finished_unix_ms", 900),
    ],
)
def test_wrong_identity_exit_or_unfinished_report_fails(native, field, value):
    directory, bundle, _, process, report = native
    report[field] = value
    (directory / "run.json").write_text(json.dumps(report))
    with pytest.raises(ValueError):
        check_report(directory, bundle, process)


def test_missing_final_report_cannot_be_success(native):
    directory, bundle, _, process, _ = native
    (directory / "run.json").unlink()
    with pytest.raises(ValueError):
        check_report(directory, bundle, process)


@pytest.mark.parametrize("at", [999, 1000, 2000, 2001, 2**63])
def test_progress_is_within_process_lifetime(native, at):
    _, _, request, process, _ = native
    sample = _progress(request, heartbeat_unix_ms=at)
    if 1000 <= at <= 2000:
        check_progress([sample], request, 123, process=process)
    else:
        with pytest.raises(ValueError):
            check_progress([sample], request, 123, process=process)


def test_progress_requires_update_not_initial_publication(native):
    _, _, request, process, _ = native
    initial = _progress(
        request,
        process_id=process["process_id"],
        sequence=0,
        main_loop_sequence=0,
        heartbeat_unix_ms=0,
        elapsed_ms=0,
    )
    with pytest.raises(ValueError, match="Initial snapshot"):
        check_progress([initial], request, 123)
    observed = {
        **initial,
        "sequence": 1,
        "main_loop_sequence": 1,
        "heartbeat_unix_ms": 1200,
        "elapsed_ms": 100,
    }
    check_progress([initial, observed], request, 123)
    with pytest.raises(ValueError, match="Initial snapshot"):
        check_progress([initial], request, 123, final=observed)
    for mutation in ({"sequence": 0}, {"elapsed_ms": -1}, {"job_id": "f" * 32}):
        with pytest.raises(ValueError):
            check_progress([initial, {**observed, **mutation}], request, 123)


def test_full_payload_hash_detects_changed_non_executable_file(tmp_path):
    (tmp_path / "MCPScenarioPlayer.exe").write_bytes(b"exe")
    (tmp_path / "UnityPlayer.dll").write_bytes(b"runtime")
    files = inventory(tmp_path)
    canonical = json.dumps(files, separators=(",", ":"))
    bundle = {
        "schema_version": 2,
        "build_id": "a" * 32,
        "build_source_revision": "trusted",
        "payload_inventory": files,
        "payload_inventory_json": canonical,
        "payload_hash": hashlib.sha256(canonical.encode()).hexdigest(),
    }
    write_json(tmp_path / "scenario-bundle.json", bundle)
    verify_bundle(tmp_path, "trusted")
    with pytest.raises(ValueError, match="trusted"):
        verify_bundle(tmp_path, "caller-label")
    (tmp_path / "UnityPlayer.dll").write_bytes(b"changed")
    with pytest.raises(ValueError, match="payload files"):
        verify_bundle(tmp_path, "trusted")


@pytest.mark.parametrize(
    "relative", ["../run.json", "a/../../run.json", "C:/run.json", "a\\run.json", "/run.json"]
)
def test_artifact_paths_reject_traversal(tmp_path, relative):
    with pytest.raises(ValueError):
        contained(tmp_path, relative)


def test_fresh_initializer_refuses_cached_root(tmp_path):
    output = tmp_path / "fresh"
    assert len(initialize(output)) == 32
    with pytest.raises(FileExistsError):
        initialize(output)


def test_actual_owned_timeout_reaps_process(tmp_path):
    result = execute(
        Invocation([sys.executable, "-c", "import time;time.sleep(10)"], tmp_path, timeout=0.2)
    )
    assert result["forced_termination"] and result["process_ended"]
    assert result["actual_exit_code"] != 0


def test_required_workflow_cannot_pass_skipped_execution():
    root = Path(__file__).resolve().parents[2]
    config = yaml.safe_load(
        (root / ".github/workflows/unity-player-tests.yml").read_text(encoding="utf-8-sig")
    )
    player = config["jobs"]["player"]
    assert player["runs-on"] == "windows-2022"
    assert player["if"] == "needs.license.outputs.unity_ok == 'true'"
    assert all(not step.get("continue-on-error") for step in player["steps"])
    final = config["jobs"]["requiredPlayerE2E"]
    assert final["needs"] == ["license", "player"]
    assert final["if"] == "always() && inputs.require_player_e2e"
    script = final["steps"][0]["run"]
    assert "\"$PLAYER_RESULT\" != 'success'" in script
    detect = config["jobs"]["license"]["steps"][0]
    assert detect["if"] == "vars.UNITY_RUN_LICENSED_TESTS == 'true'"
    assert '"$UNITY_SERIAL"' in detect["run"]


def test_missing_receipt_is_required_failure(tmp_path):
    write_json(
        tmp_path / ".session.json", {"session_id": "a" * 32, "build_source_revision": "trusted"}
    )
    with pytest.raises(ValueError):
        checker.check(tmp_path, "b" * 32, (tmp_path, tmp_path))


@pytest.mark.parametrize(
    "relative",
    ["NUL.txt", "com1.dll", "a/trailing.", "a/trailing ", "a/\\u0085name", "a/.env.fixture"],
)
def test_windows_ambiguous_payload_paths_are_rejected(tmp_path, relative):
    with pytest.raises(ValueError):
        contained(tmp_path, relative)


def test_nested_bundle_basename_is_part_of_payload(tmp_path):
    nested = tmp_path / "nested"
    nested.mkdir()
    (nested / "scenario-bundle.json").write_bytes(b"payload")
    assert inventory(tmp_path)[0]["path"] == "nested/scenario-bundle.json"


def test_discovery_directory_cap_precedes_unbounded_scan(tmp_path):
    for index in range(4096):
        (tmp_path / str(index)).mkdir()
    with pytest.raises(ValueError, match="directory count"):
        inventory(tmp_path)


def test_ordinary_folder_names_are_allowed(tmp_path):
    # Pure lexical validation: no project resource data is created or inspected.
    portable("Assets/Resources/GameData/test.txt")
    ordinary = tmp_path / "ordinary"
    (ordinary / "GameData").mkdir(parents=True)
    (ordinary / "GameData/test.txt").write_bytes(b"fixture")
    assert inventory(ordinary)[0]["path"] == "GameData/test.txt"


@pytest.mark.parametrize(
    "policy,available,options,expected",
    [
        ("false", "false", {}, 1),
        ("true", "false", {}, 1),
        ("true", "true", {}, 0),
        ("true", "true", {"PLAYER_BACKEND": "il2cpp"}, 0),
        ("true", "true", {"NATIVE_CONTROL": "shader-variant"}, 0),
        ("true", "true", {"NATIVE_CONTROL": "shader-variant", "PLAYER_BACKEND": "il2cpp"}, 1),
    ],
)
def test_required_prerequisite_script_executes_fail_closed(
    tmp_path, policy, available, options, expected
):
    import os
    import subprocess

    root = Path(__file__).resolve().parents[2]
    config = yaml.safe_load((root / ".github/workflows/unity-player-tests.yml").read_text())
    script = config["jobs"]["license"]["steps"][-1]["run"]
    environment = {
        "SystemRoot": os.environ.get("SystemRoot", ""),
        "POLICY": policy,
        "AVAILABLE": available,
        **options,
    }
    bash = shutil.which("bash") or "C:/Program Files/Git/bin/bash.exe"
    if not Path(bash).exists():
        pytest.skip("Workflow shell unavailable; hosted Linux executes this gate")
    result = subprocess.run(
        [bash, "-c", script], env=environment, check=False, capture_output=True, timeout=10
    )
    assert result.returncode == expected


@pytest.mark.parametrize("player,expected", [("skipped", 1), ("failure", 1), ("success", 0)])
def test_final_required_script_rejects_skipped_or_failed_player(player, expected):
    import os
    import subprocess

    root = Path(__file__).resolve().parents[2]
    config = yaml.safe_load((root / ".github/workflows/unity-player-tests.yml").read_text())
    script = config["jobs"]["requiredPlayerE2E"]["steps"][0]["run"]
    environment = {
        "SystemRoot": os.environ.get("SystemRoot", ""),
        "LICENSE_RESULT": "success",
        "UNITY_OK": "true",
        "PLAYER_RESULT": player,
    }
    bash = shutil.which("bash") or "C:/Program Files/Git/bin/bash.exe"
    if not Path(bash).exists():
        pytest.skip("Workflow shell unavailable; hosted Linux executes this gate")
    result = subprocess.run(
        [bash, "-c", script], env=environment, check=False, capture_output=True, timeout=10
    )
    assert result.returncode == expected


def test_no_progress_uses_bounded_startup_deadline(tmp_path):
    write_json(tmp_path / "request.json", {"job_id": "a" * 32})
    result = execute(
        Invocation(
            [sys.executable, "-c", "import time;time.sleep(10)"],
            tmp_path,
            timeout=0.3,
            deadline_after_progress=0.1,
        )
    )
    assert result["forced_termination"] and not result["live_deadline_armed"]
    assert not result["progress_observations"]


def test_direct_process_retains_the_request_observed_before_launch(tmp_path):
    path = tmp_path / "request.json"
    write_json(path, {"job_id": "a" * 32})
    digest = hashlib.sha256(path.read_bytes()).hexdigest()
    command = [
        sys.executable,
        "-c",
        f"import pathlib; pathlib.Path({str(path)!r}).write_text('{{}}')",
    ]
    with pytest.raises(ValueError, match="request changed"):
        execute(Invocation(command, tmp_path))
    assert json.loads((tmp_path / "launch.json").read_bytes())["request_sha256"] == digest


@pytest.mark.parametrize("matching,stale", [(True, False), (False, False), (True, True)])
def test_post_live_deadline_requires_matching_owned_identity(tmp_path, matching, stale):
    import time

    request = {
        "job_id": "a" * 32,
        "definition_hash": "b" * 64,
        "build_id": "c" * 32,
        "payload_hash": "d" * 64,
        "build_source_revision": "fixture",
    }
    write_json(tmp_path / "request.json", request)
    script = (
        "import json,os,pathlib,time; time.sleep(0.4); "
        f"p=pathlib.Path({str(tmp_path / 'progress.json')!r}); "
        f"v={request!r}; "
        f"v.update(process_id=os.getpid()+{0 if matching else 1},main_loop_sequence=1,heartbeat_unix_ms=1 if {stale} else int(time.time()*1000),sequence=1,elapsed_ms=1); "
        "p.write_text(json.dumps(v)); time.sleep(10)"
    )
    started = time.monotonic()
    result = execute(
        Invocation(
            [getattr(sys, "_base_executable", sys.executable), "-c", script],
            tmp_path,
            timeout=1,
            deadline_after_progress=0.15,
        )
    )
    assert result["forced_termination"] and result["live_deadline_armed"] is (
        matching and not stale
    )
    assert bool(result["progress_read_errors"]) is stale
    assert time.monotonic() - started >= 0.4
    assert not result["cancel_requested"]


def test_caller_label_cannot_replace_trusted_build_revision(native):
    directory, bundle, request, process, report = native
    request["source_revision"] = "caller-run-label"
    report["reproduction"]["source_revision"] = "different-caller-label"
    (directory / "request.json").write_text(json.dumps(request))
    (directory / "run.json").write_text(json.dumps(report))
    with pytest.raises(ValueError, match="caller reproduction"):
        check_report(directory, bundle, process)


@pytest.mark.parametrize(
    "arms,passes",
    [
        ({"shared-batches": True, "fresh-process": True}, True),
        ({"shared-batches": True, "fresh-process": False}, False),
        ({"shared-batches": 1, "fresh-process": True}, False),
        (True, False),
        ({"shared-batches": True, "fresh-process": True, "unknown": True}, False),
    ],
)
def test_real_session_per_arm_completion_shape(
    tmp_path, monkeypatch, arms, passes, evicted_mutation=None, expected_message="both arms"
):
    import player_e2e_cli_evidence as cli_evidence
    from player_e2e_artifacts import digest, read_json

    session_id = "a" * 32
    jobs = [character * 32 for character in "bcd"]
    session = tmp_path / "cli-output" / session_id
    runs = session / "runs"
    runs.mkdir(parents=True)
    outcomes = []
    bundle = {
        "build_id": "e" * 32,
        "build_source_revision": "trusted",
        "payload_hash": "f" * 64,
        "definition_hash": "a" * 64,
    }
    for sequence, job in enumerate(jobs, start=1):
        child = runs / job
        if sequence > 1:
            child.mkdir()
            write_json(child / "run.json", {"job_id": job, "status": "succeeded"})
            write_json(child / "request.json", {"job_id": job})
            write_json(
                child / "process.json",
                {
                    "process_id": sequence,
                    "actual_exit_code": 0,
                    "process_ended": True,
                    "forced_termination": False,
                    "started_unix_ms": 50,
                    "finished_unix_ms": 250,
                },
            )
        outcomes.append(
            {
                **bundle,
                "payload_verification": "launcher_admission",
                "mode": "shared-batches" if sequence == 1 else "fresh-process",
                "process_id": sequence,
                "actual_exit_code": 0,
                "process_ended": True,
                "forced_termination": False,
                "process_started_unix_ms": 50,
                "process_finished_unix_ms": 250,
                "request_sha256": digest(child / "request.json") if sequence > 1 else "e" * 64,
                "schema_version": 1,
                "session_id": session_id,
                "sequence": sequence,
                "job_id": job,
                "repeat_count": 2 if sequence == 1 else 1,
                "status": "succeeded",
                "exit_code": 0,
                "native_report_available": True,
                "native_report_sha256": digest(child / "run.json") if sequence > 1 else "e" * 64,
                "artifact_directory": "runs/" + job,
                "started_unix_ms": 100,
                "finished_unix_ms": 200,
                "client_error": None,
            }
        )
    if evicted_mutation:
        outcomes[0].update(evicted_mutation)
    (session / "outcomes.jsonl").write_text("\n".join(json.dumps(entry) for entry in outcomes))
    write_json(
        session / "session.json",
        {
            "schema_version": 2,
            "session_id": session_id,
            "process_scope": "batch",
            "children_started": 3,
            "children_finalized": 3,
            "retained_job_ids": jobs[1:],
            "status": "succeeded",
            "first_failure": None,
            "arms_complete": arms,
            "iterations_per_process": {"shared-batches": 2, "fresh-process": 1},
            "completed_iterations": {"shared-batches": 2, "fresh-process": 2},
        },
    )
    # Native report admission is tested separately; this test exercises the real
    # session wire shape, child ledger reconciliation, hashes and retention cap.
    monkeypatch.setattr(
        cli_evidence, "check_child", lambda directory, bundle: read_json(directory / "run.json")
    )
    process = {
        "forced_termination": False,
        "actual_exit_code": 0,
        "started_unix_ms": 0,
        "finished_unix_ms": 1000,
    }
    if passes:
        cli_evidence.check_cli(tmp_path, bundle, process, "session-succeeded")
    else:
        with pytest.raises(ValueError, match=expected_message):
            cli_evidence.check_cli(tmp_path, bundle, process, "session-succeeded")


def test_wrong_build_keeps_attributed_skipped_preflight_report(native):
    from player_e2e_reports import check_preflight

    directory, bundle, request, process, report = native
    request["build_id"] = "e" * 32
    process.update(actual_exit_code=2, progress_observations=[])
    report.update(
        status="failed", exit_code=2, failure={"code": "player_preflight_failed"}, steps=[]
    )
    (directory / "request.json").write_text(json.dumps(request))
    (directory / "run.json").write_text(json.dumps(report))
    check_preflight(directory, bundle, process)
    (directory / "run.json").write_text(json.dumps({**report, "persistence_error": "save failed"}))
    with pytest.raises(ValueError, match="publication error"):
        check_preflight(directory, bundle, process)
    report["steps"] = [{"status": "passed"}]
    (directory / "run.json").write_text(json.dumps(report))
    with pytest.raises(ValueError, match="executed scenario"):
        check_preflight(directory, bundle, process)


@pytest.mark.skipif(sys.platform != "win32", reason="Actual Windows owned-tree termination")
def test_keyboard_interrupt_reaps_actual_owned_native_descendant(tmp_path, monkeypatch):
    import ctypes
    from ctypes import wintypes
    import subprocess
    import time
    import player_e2e_process as processes

    base = getattr(sys, "_base_executable", sys.executable)
    pid_file = tmp_path / "child-pid.txt"
    script = (
        "import subprocess,pathlib,time; "
        f"child=subprocess.Popen([{base!r},'-c','import time;time.sleep(30)']); "
        f"ready=pathlib.Path({str(pid_file)!r}); pending=ready.with_suffix('.tmp'); "
        "pending.write_text(str(child.pid)); pending.replace(ready); time.sleep(30)"
    )
    actual_sleep = time.sleep

    def interrupt_after_child_exists(seconds):
        if pid_file.exists():
            raise KeyboardInterrupt()
        actual_sleep(seconds)

    monkeypatch.setattr(
        processes,
        "time",
        SimpleNamespace(
            time=time.time, monotonic=time.monotonic, sleep=interrupt_after_child_exists
        ),
    )
    with pytest.raises(KeyboardInterrupt):
        execute(Invocation([base, "-c", script], tmp_path, timeout=5))
    child_pid = int(pid_file.read_text())
    api = ctypes.WinDLL("kernel32", use_last_error=True)
    api.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    api.OpenProcess.restype = wintypes.HANDLE
    api.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
    api.CloseHandle.argtypes = [wintypes.HANDLE]
    handle = api.OpenProcess(0x1000 | 0x100000, False, child_pid)
    if handle:
        try:
            exited = api.WaitForSingleObject(handle, 3000) == 0
            if not exited:
                subprocess.run(
                    ["taskkill", "/PID", str(child_pid), "/T", "/F"],
                    check=False,
                    timeout=10,
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                )
            assert exited, "Owned descendant survived exceptional parent cleanup"
        finally:
            api.CloseHandle(handle)


@pytest.mark.parametrize(
    "mutation,message",
    [
        ({"build_id": "0" * 32}, "frozen identity"),
        ({"payload_verification": None}, "payload scope"),
        ({"process_ended": False}, "finalize naturally"),
        ({"process_id": 2}, "same actual process boundary"),
        ({"process_finished_unix_ms": 199}, "outcome lifetime is stale"),
        ({"native_report_sha256": "bad"}, "hash shape"),
        ({"failure": {"code": "gate_missing"}}, "primary failure"),
        ({"cleanup_failures": [{"code": "gate_missing"}]}, "cleanup failures"),
    ],
)
def test_evicted_shared_row_cannot_falsify_identity_or_process(
    tmp_path, monkeypatch, mutation, message
):
    test_real_session_per_arm_completion_shape(
        tmp_path,
        monkeypatch,
        {"shared-batches": True, "fresh-process": True},
        False,
        evicted_mutation=mutation,
        expected_message=message,
    )


@pytest.mark.parametrize("witness", [False, True])
@pytest.mark.parametrize("mode", ["hang", "crash", "forced_crash"])
def test_hang_requires_actual_fixture_live_update_witness(tmp_path, witness, mode):
    case = "crash" if "crash" in mode else "hang"
    directory = tmp_path / "cases" / case
    directory.mkdir(parents=True)
    request = {
        "job_id": "a" * 32,
        "definition_hash": "d" * 64,
        "build_id": "b" * 32,
        "payload_hash": "c" * 64,
        "build_source_revision": "trusted-build",
    }
    write_json(directory / "request.json", request)
    progress = _progress(
        request, sequence=1, main_loop_sequence=1, heartbeat_unix_ms=1200, elapsed_ms=100
    )
    write_json(
        directory / "launch.json",
        {
            "process_ended": True,
            "process_id": 123,
            "started_unix_ms": 1000,
            "finished_unix_ms": 2000,
            "forced_termination": mode != "crash",
            "live_deadline_armed": True,
            "actual_exit_code": 1,
            "progress_observations": [progress],
        },
    )
    (directory / "process.log").write_text(
        "PLAYER_FIXTURE_AFTER_LIVE_UPDATES:" + case if witness else "Player startup"
    )
    receipt = {
        "completed_unix_ms": 2100,
        "artifact_hashes": {entry["path"]: entry["sha256"] for entry in inventory(directory)},
    }
    if witness and mode != "forced_crash":
        checker.check_case(tmp_path, case, {}, receipt)
        (directory / "request.json").write_text(json.dumps({**request, "scenario_name": "other"}))
        receipt["artifact_hashes"] = {
            entry["path"]: entry["sha256"] for entry in inventory(directory)
        }
        with pytest.raises(ValueError, match="frozen scenario"):
            checker.check_case(tmp_path, case, {"definition": {"name": "expected"}}, receipt)
    else:
        with pytest.raises(ValueError, match="actual main-loop hang|Crash"):
            checker.check_case(tmp_path, case, {}, receipt)


@pytest.mark.parametrize("outcome", ["normal", "timeout", "interrupt"])
def test_owned_stdout_pipe_is_closed_after_actual_process(tmp_path, monkeypatch, outcome):
    import player_e2e_process as processes

    children = []
    actual_popen = processes.subprocess.Popen

    def capture_child(*args, **kwargs):
        child = actual_popen(*args, **kwargs)
        children.append(child)
        return child

    monkeypatch.setattr(processes.subprocess, "Popen", capture_child)
    script = "print('completed')" if outcome == "normal" else "import time;time.sleep(10)"
    command = [sys.executable, "-c", script]
    if outcome == "interrupt":

        def interrupt(pid):
            assert pid == children[0].pid
            raise KeyboardInterrupt()

        with pytest.raises(KeyboardInterrupt):
            execute(Invocation(command, tmp_path, stop_at_boundary=interrupt))
    else:
        timeout = 0 if outcome == "timeout" else 10
        result = execute(Invocation(command, tmp_path, timeout=timeout))
        assert result["forced_termination"] == (outcome == "timeout")
    assert children[0].poll() is not None
    assert children[0].stdout.closed


@pytest.mark.parametrize("raw", ["NaN", "Infinity", "-1e999"])
def test_non_finite_artifact_cannot_prove_native_execution(tmp_path, raw):
    from player_e2e_artifacts import read_json

    path = tmp_path / "run.json"
    path.write_text('{"extra":' + raw + "}")
    with pytest.raises(ValueError):
        read_json(path)


@pytest.mark.parametrize("reason", ["Player payload size mismatch", "CLI load failure"])
def test_payload_rejection_requires_the_actual_admission_failure(tmp_path, reason):
    directory = tmp_path / "cases/tampered-payload"
    directory.mkdir(parents=True)
    write_json(
        directory / "launch.json",
        dict(
            process_ended=True, forced_termination=False, actual_exit_code=1, finished_unix_ms=400
        ),
    )
    write_json(
        directory / "process.log",
        dict(
            success=False,
            data=None,
            launcher_exit_code=1,
            client_error=reason,
            error=reason,
            output_directory=None,
        ),
    )
    receipt = {
        "completed_unix_ms": 500,
        "artifact_hashes": {entry["path"]: entry["sha256"] for entry in inventory(directory)},
    }
    if reason == "CLI load failure":
        with pytest.raises(ValueError, match="admission"):
            checker.check_case(tmp_path, "tampered-payload", {}, receipt)
    else:
        checker.check_case(tmp_path, "tampered-payload", {}, receipt)

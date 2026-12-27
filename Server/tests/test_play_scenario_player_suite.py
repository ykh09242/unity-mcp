"""Frozen multi-definition Player suite admission and real owned process orchestration."""

from hashlib import sha256
import importlib
import json
import os
from pathlib import Path
import subprocess
import sys
from types import SimpleNamespace
from xml.etree import ElementTree

from click.testing import CliRunner
from cli.main import cli
from cli.utils import play_scenario_player as player
from cli.utils import play_scenario_player_payload as payload
from models.play_scenarios import PlayScenario
import pytest


def canonical(value):
    return json.dumps(value, sort_keys=True, ensure_ascii=False, separators=(",", ":"))


@pytest.fixture
def suite_bundle(tmp_path):
    build = tmp_path / "build"
    build.mkdir()
    executable = b"controlled process fixture; not a Unity Player"
    (build / "MCPScenarioPlayer.exe").write_bytes(executable)
    children = []
    for name in ("first", "second", "third"):
        definition = PlayScenario.model_validate(
            {
                "name": name,
                "steps": [
                    {"name": "load", "action": "load_scene", "scene": f"Assets/{name}.unity"}
                ],
            }
        ).model_dump(mode="json", exclude_none=True)
        encoded = canonical(definition)
        children.append(
            {
                "scenario_name": name,
                "definition": definition,
                "definition_json": encoded,
                "definition_hash": sha256(encoded.encode()).hexdigest(),
            }
        )
    inventory = [
        {
            "path": "MCPScenarioPlayer.exe",
            "size_bytes": len(executable),
            "sha256": sha256(executable).hexdigest(),
        }
    ]
    manifest = {
        "schema_version": 3,
        "suite_name": "three-frozen",
        "failure_policy": "continue",
        "isolation": "fresh-process",
        "children": children,
        "build_id": "a" * 32,
        "build_source_revision": None,
        "unity_version": "controlled-fixture",
        "package_version": "controlled-fixture",
        "executable": "MCPScenarioPlayer.exe",
        "scene_paths": [f"Assets/{name}.unity" for name in ("first", "second", "third")],
        "payload_inventory": inventory,
        "payload_inventory_json": canonical(inventory),
        "payload_hash": sha256(canonical(inventory).encode()).hexdigest(),
    }
    manifest["suite_hash"] = framed_suite_hash(manifest)
    (build / "scenario-bundle.json").write_text(json.dumps(manifest), encoding="utf-8")
    return build, tmp_path / "output", manifest


@pytest.fixture
def owned_children(monkeypatch, tmp_path):
    script = tmp_path / "child.py"
    script.write_text(
        r"""
import json, os, pathlib, sys, time
def publish(path, value):
    # Expose only complete snapshots to the real launcher observer.
    temporary = path.with_name(path.name + '.tmp')
    temporary.write_text(json.dumps(value), encoding='utf-8')
    os.replace(temporary, path)

started=time.time_ns()//1000000
request_path=pathlib.Path(sys.argv[1]); request=json.loads(request_path.read_text())
manifest=json.loads(pathlib.Path(sys.argv[2]).read_text()); modes=json.loads(sys.argv[3])
index=next(i for i,c in enumerate(manifest['children']) if c['scenario_name']==request['scenario_name'])
child=manifest['children'][index]; mode=modes.get(child['scenario_name'],'succeeded')
wrong_suite=mode=='wrong-suite'
evidence_mode=mode if mode in ('progress-error','missing-heartbeat','invalid-heartbeat','report-error','persistence-error') else None
if evidence_mode: mode='failed' if evidence_mode=='report-error' else 'succeeded'
if wrong_suite: mode='succeeded'
progress={'schema_version':1,'job_id':request['job_id'],'definition_hash':request['definition_hash'],'build_id':request['build_id'],'payload_hash':request['payload_hash'],'build_source_revision':request['build_source_revision'],'process_id':os.getpid(),'sequence':1,'main_loop_sequence':1,'heartbeat_unix_ms':int(time.time()*1000),'elapsed_ms':1,'phase':'running','iteration':1,'stage':'steps','step_index':0,'status':'running'}
if evidence_mode=='invalid-heartbeat': progress['job_id']='f'*32
if evidence_mode!='missing-heartbeat': publish(request_path.parent/'progress.json', progress)
if mode=='wait_cancel':
 while not (request_path.parent/'cancel').exists(): time.sleep(.01)
 mode='cancelled'
code=0 if mode=='succeeded' else 1
report={'job_id':request['job_id'],'scenario':child['definition'],'status':mode,'repeat_count':request['repeat_count'],'timeout_seconds':request['timeout_seconds'],'execution_environment':'player','finalization_state':'completed','runner_resources_released':True,'exit_code':code,'started_unix_ms':started,'finished_unix_ms':time.time_ns()//1000000,'player_schema_version':2,'player_suite':{'name':manifest['suite_name'],'suite_hash':manifest['suite_hash'],'child_index':index,'isolation':'fresh-process'},'reproduction':{'definition_hash':child['definition_hash'],'source_revision':request.get('source_revision'),'unity_version':manifest['unity_version'],'package_version':manifest['package_version'],'build_id':request['build_id'],'payload_hash':request['payload_hash'],'build_source_revision':request['build_source_revision'],'payload_verification':'launcher_admission'}}
if wrong_suite: report['player_suite']['child_index']=(index+1)%3
if evidence_mode=='progress-error': report['progress_error']='controlled progress publication failure'
if evidence_mode=='report-error': report['report_error']='Failure diagnostics unavailable: IOException: controlled capture failure'
if evidence_mode=='persistence-error': report['persistence_error']={'stage':'final','error':'controlled finalization write failure'}
publish(request_path.parent/'run.json', report); sys.exit(code)
""",
        encoding="utf-8",
    )
    real_popen = subprocess.Popen
    modes, processes = {}, []

    def launch(arguments, **kwargs):
        assert Path(arguments[0]).name == "MCPScenarioPlayer.exe"
        assert kwargs["shell"] is False
        process = real_popen(
            [
                sys._base_executable,
                str(script),
                arguments[2],
                str(Path(kwargs["cwd"]) / "scenario-bundle.json"),
                json.dumps(modes),
            ],
            **kwargs,
        )
        processes.append(process)
        return process

    # Patch only the launcher; platform inspection may spawn its own Windows helper.
    monkeypatch.setattr(
        player,
        "subprocess",
        SimpleNamespace(
            Popen=launch,
            PIPE=subprocess.PIPE,
            STDOUT=subprocess.STDOUT,
            TimeoutExpired=subprocess.TimeoutExpired,
        ),
    )
    return modes, processes


def api():
    return importlib.import_module("cli.utils.play_scenario_player_suite")


def test_suite_receipt_stays_ordered_after_clock_correction(
    suite_bundle, owned_children, monkeypatch
):
    import time

    build, output, _ = suite_bundle
    module = api()
    stamps = iter((1_700_000_000, 1_699_999_940))
    monkeypatch.setattr(
        module,
        "time",
        SimpleNamespace(time=lambda: next(stamps), monotonic=time.monotonic),
    )
    result = module.run_player_suite(
        module.PlayerSuiteOptions(build_directory=build, output_directory=output)
    )
    assert result.exit_code == 0
    assert result.report["finished_unix_ms"] >= result.report["started_unix_ms"]


def test_three_frozen_children_get_distinct_processes_reports_identities_and_junit(
    suite_bundle, owned_children
):
    build, output, manifest = suite_bundle
    module = api()
    result = module.run_player_suite(
        module.PlayerSuiteOptions(build_directory=build, output_directory=output)
    )
    assert result.exit_code == 0
    assert [entry["name"] for entry in result.report["scenarios"]] == ["first", "second", "third"]
    assert len({process.pid for process in owned_children[1]}) == 3
    assert all(process.poll() == 0 for process in owned_children[1])
    assert len({entry["job_id"] for entry in result.report["scenarios"]}) == 3
    assert [entry["definition_hash"] for entry in result.report["scenarios"]] == [
        child["definition_hash"] for child in manifest["children"]
    ]
    xml = ElementTree.parse(result.directory / "junit.xml").getroot()
    assert xml.attrib["tests"] == "3" and xml.attrib["errors"] == "0"
    assert len(list(result.directory.glob("*/junit.xml"))) == 3
    assert json.loads((build / "scenario-bundle.json").read_text()) == manifest


@pytest.mark.parametrize(
    "policy,expected",
    [
        ("stop", ["succeeded", "failed", "skipped"]),
        ("continue", ["succeeded", "failed", "succeeded"]),
    ],
)
def test_child_failure_policy_does_not_replay_or_invent_unstarted_results(
    suite_bundle, owned_children, policy, expected
):
    build, output, _manifest = suite_bundle
    owned_children[0]["second"] = "failed"
    module = api()
    result = module.run_player_suite(
        module.PlayerSuiteOptions(
            build_directory=build, output_directory=output, failure_policy=policy
        )
    )
    assert result.exit_code == 1 and result.report["status"] == "failed"
    assert [entry["status"] for entry in result.report["scenarios"]] == expected, result.report
    counts = ElementTree.parse(result.directory / "junit.xml").getroot().attrib
    assert counts["failures"] == "1" and counts["errors"] == "0"
    assert len(owned_children[1]) == (2 if policy == "stop" else 3)
    assert all(process.poll() is not None for process in owned_children[1])


def test_cancelled_child_stops_even_continue_policy(suite_bundle, owned_children):
    build, output, _manifest = suite_bundle
    owned_children[0]["first"] = "cancelled"
    module = api()
    result = module.run_player_suite(
        module.PlayerSuiteOptions(
            build_directory=build, output_directory=output, failure_policy="continue"
        )
    )
    assert result.report["status"] == "cancelled" and result.exit_code == 1
    assert [entry["status"] for entry in result.report["scenarios"]] == [
        "cancelled",
        "skipped",
        "skipped",
    ]
    assert len(owned_children[1]) == 1 and owned_children[1][0].poll() == 1


@pytest.mark.parametrize("tamper", ["definition", "scene", "isolation", "duplicate", "schema"])
def test_suite_admission_refuses_drift_before_any_process(suite_bundle, owned_children, tamper):
    build, output, manifest = suite_bundle
    if tamper == "definition":
        manifest["children"][1]["definition"]["name"] = "other"
    elif tamper == "scene":
        manifest["scene_paths"].pop()
    elif tamper == "isolation":
        manifest["isolation"] = "shared-process"
    elif tamper == "duplicate":
        manifest["children"][1] = manifest["children"][0]
    else:
        manifest["schema_version"] = 3.0
    (build / "scenario-bundle.json").write_text(json.dumps(manifest), encoding="utf-8")
    module = api()
    with pytest.raises((player.PlayerLaunchError, ValueError)):
        module.run_player_suite(
            module.PlayerSuiteOptions(build_directory=build, output_directory=output)
        )
    assert owned_children[1] == [] and not output.exists()


def test_cli_suite_run_reaches_real_owned_child_launcher(suite_bundle, owned_children):
    build, output, _manifest = suite_bundle
    result = CliRunner().invoke(
        cli,
        [
            "--format",
            "json",
            "play-scenario",
            "player-suite-run",
            str(build),
            "--output-dir",
            str(output),
        ],
    )
    assert result.exit_code == 0, result.output
    assert len(owned_children[1]) == 3
    assert json.loads(result.stdout)["data"]["status"] == "succeeded"


def test_cli_player_suite_rejects_success_with_a_persistence_diagnostic(
    suite_bundle, owned_children
):
    build, output, _manifest = suite_bundle
    # The inconsistent fixture exits zero while retaining a structured persistence failure.
    owned_children[0]["first"] = "persistence-error"
    result = CliRunner().invoke(
        cli,
        [
            "--format",
            "json",
            "play-scenario",
            "player-suite-run",
            str(build),
            "--output-dir",
            str(output),
        ],
    )
    assert result.exit_code == 1, result.output
    (directory,) = output.iterdir()
    saved = json.loads((directory / "suite.json").read_bytes())
    assert json.loads(result.stdout)["data"] == saved
    assert saved["status"] == "failed"
    assert [entry["status"] for entry in saved["scenarios"]] == ["succeeded", "skipped", "skipped"]
    first = saved["scenarios"][0]
    assert first["report"] == json.loads(
        (directory / first["report_directory"] / "run.json").read_bytes()
    )
    assert "controlled finalization write failure" in saved["client_error"]
    assert len(owned_children[1]) == 1 and owned_children[1][0].poll() == 0
    xml = ElementTree.parse(directory / "junit.xml").getroot()
    assert xml.get("errors") == "1" and xml.get("skipped") == "2"


@pytest.mark.parametrize(
    "conflict",
    [
        {"repeat_count": 2},
        {"runner_resources_released": False},
        {"failure": {"code": "condition_unmet", "message": "gate missing"}},
        {"cleanup_failures": [{"code": "cleanup_failed"}]},
        {
            "steps": [
                {"iteration": 1, "status": "failed", "started_unix_ms": 1, "finished_unix_ms": 2}
            ]
        },
        {
            "iteration_results_version": 1,
            "iteration_results": [
                {"iteration": 1, "status": "failed", "started_unix_ms": 1, "finished_unix_ms": 2}
            ],
        },
    ],
)
def test_player_suite_rechecks_child_evidence_before_continuing(
    suite_bundle, owned_children, monkeypatch, conflict
):
    build, output, _manifest = suite_bundle
    module = api()
    real_run = module.run_player

    def contradictory_success(options):
        # Inject drift at the suite boundary after standalone admission has completed.
        outcome = real_run(options)
        outcome.report.update(conflict)
        (outcome.directory / "run.json").write_text(json.dumps(outcome.report), encoding="utf-8")
        return outcome

    monkeypatch.setattr(module, "run_player", contradictory_success)
    result = module.run_player_suite(
        module.PlayerSuiteOptions(
            build_directory=build, output_directory=output, failure_policy="continue"
        )
    )
    saved = json.loads((result.directory / "suite.json").read_bytes())
    assert result.exit_code == 1 and saved == result.report and saved["status"] == "failed"
    assert len(owned_children[1]) == 1
    first, *remaining = saved["scenarios"]
    assert all(entry["status"] == "skipped" for entry in remaining)
    child = result.directory / first["report_directory"]
    assert first["report"] == json.loads((child / "run.json").read_bytes())
    for directory in (child, result.directory):
        assert ElementTree.parse(directory / "junit.xml").getroot().get("errors") == "1"


def test_ctrl_c_requests_owned_child_cleanup_and_never_launches_remaining_children(
    suite_bundle, owned_children, monkeypatch
):
    build, output, _manifest = suite_bundle
    owned_children[0]["first"] = "wait_cancel"
    real_sleep = player.time.sleep
    interrupted = False

    def interrupt_once(seconds):
        nonlocal interrupted
        if not interrupted:
            interrupted = True
            raise KeyboardInterrupt
        real_sleep(seconds)

    monkeypatch.setattr(player.time, "sleep", interrupt_once)
    module = api()
    result = module.run_player_suite(
        module.PlayerSuiteOptions(
            build_directory=build, output_directory=output, failure_policy="continue"
        )
    )
    assert result.exit_code == 130 and result.report["status"] == "cancelled"
    assert len(owned_children[1]) == 1 and owned_children[1][0].poll() == 1
    assert len(list(result.directory.glob("*/cancel"))) == 1
    assert [entry["status"] for entry in result.report["scenarios"]] == [
        "cancelled",
        "skipped",
        "skipped",
    ]


@pytest.mark.parametrize("waiting_child", ["first", "third"])
def test_whole_suite_deadline_preserves_the_native_child_report(
    suite_bundle, owned_children, waiting_child, monkeypatch
):
    build, output, _manifest = suite_bundle
    modes, processes = owned_children
    modes[waiting_child] = "wait_cancel"
    index = 0 if waiting_child == "first" else 2
    suite_budget = 60
    real_time = player.time

    def child_clock():
        # Advance past the suite deadline after the intended process starts, independent of host load.
        return real_time.monotonic() + (suite_budget if len(processes) > index else 0)

    monkeypatch.setattr(
        player,
        "time",
        SimpleNamespace(monotonic=child_clock, sleep=real_time.sleep, time=real_time.time),
    )
    result = CliRunner().invoke(
        cli,
        [
            "--format",
            "json",
            "play-scenario",
            "player-suite-run",
            str(build),
            "--output-dir",
            str(output),
            "--max-runtime-seconds",
            str(suite_budget),
        ],
    )
    assert result.exit_code == 1, result.output
    (directory,) = output.iterdir()
    report = json.loads((directory / "suite.json").read_text())
    assert report["status"] == "timed_out"
    entries = report["scenarios"]
    assert [entry["status"] for entry in entries] == (
        ["succeeded"] * index + ["cancelled"] + ["skipped"] * (2 - index)
    )
    for entry in entries[index + 1 :]:
        assert "whole-run deadline" in entry["skip_reason"] and "job_id" not in entry
    child = entries[index]
    assert child["report"]["status"] == "cancelled"
    assert (
        json.loads((directory / child["report_directory"] / "run.json").read_text())
        == child["report"]
    )
    assert len(owned_children[1]) == index + 1 and owned_children[1][-1].poll() == 1


@pytest.mark.parametrize("mode", ["wait_cancel", "timed_out"])
def test_child_timeout_does_not_expire_the_whole_suite(suite_bundle, owned_children, mode):
    build, output, _manifest = suite_bundle
    owned_children[0]["first"] = mode
    module = api()
    result = module.run_player_suite(
        module.PlayerSuiteOptions(
            build_directory=build,
            output_directory=output,
            timeout_seconds=1,
            max_runtime_seconds=60,
            failure_policy="continue",
        )
    )
    assert result.exit_code == 1 and result.report["status"] == "failed"
    statuses = [entry["status"] for entry in result.report["scenarios"]]
    assert statuses == (
        ["cancelled", "skipped", "skipped"]
        if mode == "wait_cancel"
        else ["timed_out", "succeeded", "succeeded"]
    )


@pytest.mark.parametrize("completed_children", [0, 1])
def test_whole_suite_deadline_during_immutable_payload_rehash(
    suite_bundle, owned_children, monkeypatch, completed_children
):
    build, output, _ = suite_bundle
    processes = owned_children[1]
    clock = 0

    def start_digest(*args):
        nonlocal clock
        # The streaming content verifier starts an empty digest immediately before its read loop.
        if not args and len(processes) == completed_children:
            clock = float("inf")
        return sha256(*args)

    monkeypatch.setattr(payload, "sha256", start_digest)
    monkeypatch.setattr(payload, "time", SimpleNamespace(monotonic=lambda: clock))
    module = api()
    result = module.run_player_suite(
        module.PlayerSuiteOptions(build_directory=build, output_directory=output)
    )
    assert result.exit_code == 1 and result.report["status"] == "timed_out"
    assert "client_error" not in result.report
    entries = json.loads((result.directory / "suite.json").read_text())["scenarios"]
    assert len(processes) == completed_children
    for entry in entries[:completed_children]:
        assert entry["report"]["status"] == entry["status"] == "succeeded"
    for entry in entries[completed_children:]:
        assert entry["status"] == "skipped" and "whole-run deadline" in entry["skip_reason"]
        assert "job_id" not in entry and "report" not in entry


def test_content_corruption_during_second_child_admission_stays_a_failure(
    suite_bundle, owned_children, monkeypatch
):
    build, output, _ = suite_bundle
    module = api()
    write_artifacts = module.write_player_artifacts

    def change_build_after_first_child(*args):
        write_artifacts(*args)
        executable = build / "MCPScenarioPlayer.exe"
        executable.write_bytes(b"x" * executable.stat().st_size)

    monkeypatch.setattr(module, "write_player_artifacts", change_build_after_first_child)
    result = module.run_player_suite(
        module.PlayerSuiteOptions(build_directory=build, output_directory=output)
    )
    assert result.exit_code == 1 and result.report["status"] == "failed"
    entries = result.report["scenarios"]
    assert [entry["status"] for entry in entries] == ["succeeded", "skipped", "skipped"]
    counts = ElementTree.parse(result.directory / "junit.xml").getroot().attrib
    assert counts["failures"] == "0" and counts["errors"] == "1"
    assert "fingerprint mismatch" in entries[1]["client_error"]
    assert len(owned_children[1]) == 1


def test_manifest_drift_between_children_refuses_next_launch(
    suite_bundle, owned_children, monkeypatch
):
    build, output, manifest = suite_bundle
    module = api()
    real_run = module.run_player

    def drift_after_first(options):
        outcome = real_run(options)
        manifest["build_source_revision"] = "external-change"
        (build / "scenario-bundle.json").write_text(json.dumps(manifest), encoding="utf-8")
        return outcome

    monkeypatch.setattr(module, "run_player", drift_after_first)
    result = module.run_player_suite(
        module.PlayerSuiteOptions(build_directory=build, output_directory=output)
    )
    assert result.exit_code == 1 and result.report["status"] == "failed"
    assert [entry["status"] for entry in result.report["scenarios"]] == [
        "succeeded",
        "skipped",
        "skipped",
    ]
    assert len(owned_children[1]) == 1 and owned_children[1][0].poll() == 0
    assert "manifest changed" in result.report["scenarios"][1]["client_error"]


def test_cli_suite_build_dispatches_one_validated_build_and_rejects_shared_process(
    tmp_path, monkeypatch
):
    from cli.commands import play_scenario as commands

    calls = []

    def dispatch(command, parameters, config):
        calls.append((command, parameters, config.unity_instance))
        return {"success": True, "data": {"suite_name": "three-frozen"}}

    monkeypatch.setattr(commands, "run_command", dispatch)
    arguments = [
        "--instance",
        "Owned@fixture",
        "--format",
        "json",
        "play-scenario",
        "player-suite-build",
        "three-frozen",
        "--output-dir",
        str(tmp_path / "build"),
        "--source-revision",
        "revision-fixture",
    ]
    result = CliRunner().invoke(cli, arguments)
    assert result.exit_code == 0, result.output
    assert calls == [
        (
            "manage_play_scenario",
            {
                "action": "player_suite_build",
                "name": "three-frozen",
                "output_directory": str((tmp_path / "build").resolve()),
                "build_target": "windows64",
                "scripting_backend": "mono",
                "isolation": "fresh-process",
                "source_revision": "revision-fixture",
            },
            "Owned@fixture",
        )
    ]
    refused = CliRunner().invoke(cli, [*arguments, "--isolation", "shared-process"])
    assert refused.exit_code == 2 and len(calls) == 1


def test_interrupt_during_export_preserves_already_executed_child_report(
    suite_bundle, owned_children, monkeypatch
):
    build, output, _manifest = suite_bundle
    module = api()

    def interrupt_export(*_args):
        raise KeyboardInterrupt

    monkeypatch.setattr(module, "write_player_artifacts", interrupt_export)
    result = module.run_player_suite(
        module.PlayerSuiteOptions(build_directory=build, output_directory=output)
    )
    assert result.exit_code == 130 and result.report["status"] == "cancelled"
    assert [entry["status"] for entry in result.report["scenarios"]] == [
        "succeeded",
        "skipped",
        "skipped",
    ]
    assert result.report["scenarios"][0]["report"]["status"] == "succeeded"
    assert len(owned_children[1]) == 1 and owned_children[1][0].poll() == 0


def test_wrong_native_suite_child_identity_is_infrastructure_failure(suite_bundle, owned_children):
    build, output, _manifest = suite_bundle
    owned_children[0]["first"] = "wrong-suite"
    module = api()
    result = module.run_player_suite(
        module.PlayerSuiteOptions(
            build_directory=build, output_directory=output, failure_policy="continue"
        )
    )
    assert result.exit_code == 1 and result.report["status"] == "failed"
    assert [entry["status"] for entry in result.report["scenarios"]] == [
        "skipped",
        "skipped",
        "skipped",
    ]
    assert result.report["scenarios"][0]["client_error"] == "player_report_invalid"
    assert len(owned_children[1]) == 1 and owned_children[1][0].poll() == 0


@pytest.mark.parametrize(
    "mode,expected_error,native_status",
    [
        ("progress-error", "controlled progress publication failure", "succeeded"),
        ("missing-heartbeat", "player_heartbeat_missing", "succeeded"),
        ("invalid-heartbeat", "player_progress_identity_mismatch", "succeeded"),
        (
            "report-error",
            "Failure diagnostics unavailable: IOException: controlled capture failure",
            "failed",
        ),
    ],
)
def test_continue_policy_stops_after_child_evidence_failure_and_preserves_report(
    suite_bundle, owned_children, mode, expected_error, native_status
):
    build, output, _manifest = suite_bundle
    owned_children[0]["first"] = mode
    module = api()
    result = module.run_player_suite(
        module.PlayerSuiteOptions(
            build_directory=build, output_directory=output, failure_policy="continue"
        )
    )
    assert result.exit_code == 1 and result.report["status"] == "failed"
    assert [entry["status"] for entry in result.report["scenarios"]] == [
        native_status,
        "skipped",
        "skipped",
    ]
    first = result.report["scenarios"][0]
    assert first["client_error"] == result.report["client_error"] == expected_error
    child_directory = result.directory / first["report_directory"]
    actual_report = json.loads((child_directory / "run.json").read_text())
    assert first["report"] == actual_report and actual_report["status"] == native_status
    assert ElementTree.parse(child_directory / "junit.xml").getroot().attrib["errors"] == "1"
    counts = ElementTree.parse(result.directory / "junit.xml").getroot().attrib
    assert counts["skipped"] == "2" and counts["errors"] == "1"
    assert counts["failures"] == ("1" if native_status == "failed" else "0")
    assert len(owned_children[1]) == 1 and owned_children[1][0].poll() == (
        0 if native_status == "succeeded" else 1
    )


def test_last_heartbeat_error_fails_suite_with_all_native_children_successful(
    suite_bundle, owned_children
):
    build, output, _manifest = suite_bundle
    owned_children[0]["third"] = "missing-heartbeat"
    module = api()
    result = module.run_player_suite(
        module.PlayerSuiteOptions(build_directory=build, output_directory=output)
    )
    assert result.exit_code == 1 and result.report["status"] == "failed"
    assert [entry["status"] for entry in result.report["scenarios"]] == ["succeeded"] * 3
    counts = ElementTree.parse(result.directory / "junit.xml").getroot().attrib
    assert counts["errors"] == "1" and counts["failures"] == "0"


def test_payload_tamper_after_completed_child_exports_aggregate_and_skips_rest(
    suite_bundle, owned_children, monkeypatch
):
    build, output, _manifest = suite_bundle
    module = api()
    real_run = module.run_player

    def tamper_after_first(options):
        outcome = real_run(options)
        (build / "MCPScenarioPlayer.exe").write_bytes(b"owned external payload edit")
        return outcome

    monkeypatch.setattr(module, "run_player", tamper_after_first)
    result = module.run_player_suite(
        module.PlayerSuiteOptions(build_directory=build, output_directory=output)
    )
    assert result.exit_code == 1 and result.report["status"] == "failed"
    assert [entry["status"] for entry in result.report["scenarios"]] == [
        "succeeded",
        "skipped",
        "skipped",
    ]
    first = result.report["scenarios"][0]
    actual_report = json.loads(
        (result.directory / first["report_directory"] / "run.json").read_text()
    )
    assert first["report"] == actual_report and actual_report["status"] == "succeeded"
    assert len(owned_children[1]) == 1 and owned_children[1][0].poll() == 0
    assert json.loads((result.directory / "suite.json").read_text())["status"] == "failed"
    assert ElementTree.parse(result.directory / "junit.xml").getroot().attrib["skipped"] == "2"


def framed_suite_hash(manifest):
    """Independent fixture producer for the version-three UTF8 length-prefixed identity contract."""
    fields = [
        manifest["suite_name"],
        manifest["failure_policy"],
        manifest["isolation"],
        str(len(manifest["children"])),
    ]
    for child in manifest["children"]:
        fields.extend((child["scenario_name"], child["definition_hash"], child["definition_json"]))
    payload = bytearray(b"MCPForUnity.PlayerSuite/3\n")
    for value in fields:
        encoded = value.encode("utf-8")
        payload.extend(str(len(encoded)).encode("ascii") + b":" + encoded)
    return sha256(payload).hexdigest()


@pytest.mark.parametrize("exponent", ["1E-06", "1e-06"])
def test_suite_identity_uses_exact_frozen_exponent_json_without_numeric_reencoding(
    suite_bundle, exponent
):
    _build, _output, manifest = suite_bundle
    child = manifest["children"][0]
    child["definition"]["steps"][0]["scene"] = "Assets/Numeric_\u00e9_\U0001f600.unity"
    child["definition"]["steps"].append(
        {"name": "numeric", "action": "wait_state", "state_id": "numeric", "state_equals": 1e-6}
    )
    child["definition_json"] = canonical(child["definition"]).replace("1e-06", exponent)
    child["definition_hash"] = sha256(child["definition_json"].encode("utf-8")).hexdigest()
    manifest["scene_paths"] = sorted(
        ["Assets/Numeric_\u00e9_\U0001f600.unity", "Assets/second.unity", "Assets/third.unity"]
    )
    manifest["suite_hash"] = framed_suite_hash(manifest)
    parsed = api().PlayerSuiteBundle.model_validate(manifest)
    assert exponent in parsed.children[0].definition_json
    assert parsed.select_child(0, "unused").bundle.definition_json == child["definition_json"]


def test_native_exported_exponent_suite_manifest_admits_in_python():
    """Root sets the actual native fixture export path; a controlled stand-in is not native proof."""
    path = os.environ.get("MCP_PLAY14_NATIVE_SUITE_MANIFEST")
    if not path:
        pytest.skip("Root-owned native exponent manifest export is pending")
    raw = Path(path).read_text(encoding="utf-8-sig")
    parsed = api().PlayerSuiteBundle.model_validate_json(raw)
    assert "1E-06" in parsed.children[0].definition_json
    assert parsed.children[0].definition["steps"][-1]["state_equals"] == 1e-6


def test_manifest_validation_consumes_suite_deadline(suite_bundle, monkeypatch):
    build, output, _ = suite_bundle
    module = api()
    clock = [0.0]
    validate = module.PlayerSuiteBundle.model_validate

    def slow_validation(value):
        bundle = validate(value)
        clock[0] += 1.5
        return bundle

    monkeypatch.setattr(module.PlayerSuiteBundle, "model_validate", slow_validation)
    monkeypatch.setattr(module.time, "monotonic", lambda: clock[0])
    monkeypatch.setattr(
        module, "run_player", lambda _: pytest.fail("started after admission deadline")
    )
    result = module.run_player_suite(
        module.PlayerSuiteOptions(
            build_directory=build, output_directory=output, max_runtime_seconds=1
        )
    )
    assert result.report["status"] == "timed_out"
    assert all(
        row["status"] == "skipped" and "job_id" not in row for row in result.report["scenarios"]
    )

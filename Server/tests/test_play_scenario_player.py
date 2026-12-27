"""Owned standalone process, bundle integrity and truthful finalization regressions."""

from hashlib import sha256
import errno
import json
from pathlib import Path
import subprocess
import sys
from types import SimpleNamespace
from xml.etree import ElementTree

from cli.main import cli
from cli.utils import play_scenario_player as player
from cli.utils.play_scenario_player import PlayerLaunchError, PlayerRunOptions, run_player
from click.testing import CliRunner
from models.play_scenarios import PlayScenario
from pydantic import ValidationError
import pytest

from .test_manage_play_scenario import DEFINITION


@pytest.fixture
def bundle(tmp_path):
    build = tmp_path / "build"
    build.mkdir()
    (build / "MCPScenarioPlayer.exe").write_bytes(b"explicit fixture placeholder")
    definition = PlayScenario.model_validate(DEFINITION).model_dump(mode="json", exclude_none=True)
    canonical = json.dumps(definition, sort_keys=True, ensure_ascii=False, separators=(",", ":"))
    manifest = {
        "schema_version": 1,
        "scenario_name": definition["name"],
        "definition_hash": sha256(canonical.encode("utf-8")).hexdigest(),
        "executable": "MCPScenarioPlayer.exe",
        "scene_paths": ["Assets/Scenes/Menu.unity"],
        "definition": definition,
        "definition_json": canonical,
        "unity_version": "fixture",
        "package_version": "fixture",
    }
    # Keep the fixture scene list aligned with the authored load_scene.
    manifest["scene_paths"] = sorted(
        {step["scene"] for step in definition["steps"] if "scene" in step}
    )
    (build / "scenario-bundle.json").write_text(json.dumps(manifest), encoding="utf-8")
    return build, tmp_path / "output", manifest


@pytest.fixture
def child(monkeypatch, tmp_path):
    script = tmp_path / "child.py"
    script.write_text(
        "import json, pathlib, sys, time\n"
        "request_path=pathlib.Path(sys.argv[1])\n"
        "request=json.loads(request_path.read_text())\n"
        "manifest=json.loads(pathlib.Path(sys.argv[2]).read_text())\n"
        "mode=sys.argv[3].removeprefix('clocked:')\n"
        "started=time.time_ns()//1000000\n"
        "if mode == 'slow-start': time.sleep(1.25)\n"
        "if mode == 'no-start': time.sleep(30)\n"
        "if mode == 'early-cancel': time.sleep(.25)\n"
        "if request['schema_version'] == 2 and mode not in ('missing-heartbeat', 'seeded-early-cancel', 'executed-early-cancel'):\n"
        " import os\n"
        " progress={'schema_version':1,'job_id':request['job_id'],'definition_hash':request['definition_hash'],'build_id':request['build_id'],'payload_hash':request['payload_hash'],'build_source_revision':request['build_source_revision'],'process_id':os.getpid(),'sequence':1,'main_loop_sequence':1,'heartbeat_unix_ms':int(time.time()*1000),'elapsed_ms':1,'phase':'running','iteration':1,'stage':'steps','step_index':0,'status':'running'}\n"
        " if mode=='stale-heartbeat': progress['heartbeat_unix_ms']=1\n"
        # Match the native writer: readers must never see a partially published heartbeat.
        " (request_path.parent/'progress.tmp').write_text(json.dumps(progress))\n"
        " (request_path.parent/'progress.tmp').replace(request_path.parent/'progress.json')\n"
        "print('owned output', flush=True)\n"
        "if mode == 'loud': sys.stdout.write('x'*2000000);sys.stdout.flush()\n"
        "if mode == 'crash': sys.exit(7)\n"
        "if mode == 'missing': sys.exit(0)\n"
        "if mode == 'hang': time.sleep(30)\n"
        "cancelling=mode in ('cancel', 'early-cancel', 'seeded-early-cancel', 'executed-early-cancel')\n"
        "if cancelling:\n"
        " while not (request_path.parent/'cancel').exists() and not (request_path.parent/('cancel.'+request['job_id'])).exists(): time.sleep(.02)\n"
        " if (request_path.parent/'cancel').exists(): assert (request_path.parent/'cancel').read_text() == request['job_id']+'\\n'\n"
        "status='cancelled' if cancelling else ('failed' if mode == 'failed' else 'succeeded')\n"
        "code=0 if status == 'succeeded' else 1\n"
        "report={**request,'scenario':manifest['definition'],'status':status,'execution_environment':'player',\n"
        " 'finalization_state':'completed','runner_resources_released':True,'exit_code':code,'started_unix_ms':started,'finished_unix_ms':time.time_ns()//1000000,\n"
        " 'reproduction':{'definition_hash':manifest['definition_hash'],'source_revision':request.get('source_revision'),'unity_version':manifest['unity_version'],'package_version':manifest['package_version']}}\n"
        "report['player_schema_version']=request['schema_version']\n"
        "if request['schema_version'] == 2:\n"
        " report['reproduction'].update({key:request[key] for key in ('build_id','payload_hash','build_source_revision')})\n"
        " report['reproduction']['payload_verification']='launcher_admission'\n"
        "if 'replay_seed' in request and mode != 'ignore-replay-settings':\n"
        " report['reproduction'].update({key:request[key] for key in ('replay_seed','start_delay_frames')})\n"
        "if mode in ('seeded-early-cancel', 'executed-early-cancel'):\n"
        " report['reproduction'].pop('replay_seed')\n"
        " report['reproduction'].update(requested_replay_seed=request['replay_seed'], requested_start_delay_frames=request['start_delay_frames'], replay_seed_applied=False, start_delay_frames=7)\n"
        " report['iteration_results_version']=1\n"
        " report['iteration_results']=[dict(iteration=1,status='skipped',started_unix_ms=None,finished_unix_ms=report['finished_unix_ms'])]\n"
        " report['steps']=[dict(status='skipped',started_unix_ms=None) for stage in ('setup_steps','steps','cleanup_steps') for step in report['scenario'][stage]]\n"
        " if mode == 'executed-early-cancel': report['steps'][0]['started_unix_ms']=started\n"
        "report.pop('schema_version');report.pop('scenario_name');report.pop('definition_hash')\n"
        "if mode == 'wrong-id': report['job_id']='f'*32\n"
        "if mode == 'wrong-hash': report['reproduction']['definition_hash']='f'*64\n"
        "if mode == 'wrong-finalization': report['finalization_state']='finalizing'\n"
        "if mode == 'wrong-exit': report['exit_code']=1\n"
        "if mode == 'unreleased': report['runner_resources_released']=False\n"
        "if mode == 'wrong-revision': report['reproduction']['source_revision']='other'\n"
        "if mode == 'export-error': report['report_error']='disk full'\n"
        "if mode.startswith('diagnostic:'): report.update(json.loads(mode.split(':',1)[1]))\n"
        "if mode.startswith('ledger:'): report.update(json.loads(mode.split(':',1)[1]),iteration_results_version=1,iteration_results=[dict(iteration=1,status='passed',started_unix_ms=started,finished_unix_ms=report['finished_unix_ms'])])\n"
        "(request_path.parent/'run.json').write_text(json.dumps(report))\n"
        "sys.exit(code)\n",
        encoding="utf-8",
    )
    real_popen = subprocess.Popen
    modes = ["success"]
    owned = []

    def start(arguments, **kwargs):
        assert Path(arguments[0]).name == "MCPScenarioPlayer.exe"
        assert arguments[1] == "--mcp-scenario-request"
        assert kwargs["shell"] is False
        process = real_popen(
            [
                sys._base_executable,
                str(script),
                arguments[2],
                str(Path(kwargs["cwd"]) / "scenario-bundle.json"),
                modes[0],
            ],
            **kwargs,
        )
        owned.append(process)
        return process

    # Patch only the launcher; platform inspection may spawn its own Windows helper.
    monkeypatch.setattr(
        player,
        "subprocess",
        SimpleNamespace(
            Popen=start,
            PIPE=subprocess.PIPE,
            STDOUT=subprocess.STDOUT,
            TimeoutExpired=subprocess.TimeoutExpired,
        ),
    )
    return modes, owned


def test_small_manifest_read_does_not_allocate_its_maximum_allowance(tmp_path):
    import tracemalloc

    path = tmp_path / "small.json"
    path.write_text('{"value": 1}', encoding="utf-8")
    tracemalloc.start()
    try:
        assert player._read_json(path, player.MANIFEST_LIMIT) == {"value": 1}
        assert tracemalloc.get_traced_memory()[1] < 1024 * 1024
    finally:
        tracemalloc.stop()


def test_foreground_player_owns_unique_output_and_real_success_report(bundle, child):
    build, output, _manifest = bundle
    first = run_player(PlayerRunOptions(build, output, source_revision="revision-fixture"))
    second = run_player(PlayerRunOptions(build, output))
    assert first.exit_code == second.exit_code == 0
    assert first.directory != second.directory
    request = json.loads((first.directory / "request.json").read_text())
    assert request["repeat_count"] == 1 and request["timeout_seconds"] == 300
    assert request["source_revision"] == "revision-fixture"
    assert first.report["job_id"] == request["job_id"]
    assert (first.directory / "definition.json").is_file()
    assert b"owned output" in (first.directory / "player.log").read_bytes()
    assert all(process.poll() == 0 for process in child[1])


@pytest.mark.parametrize(
    "mode",
    [
        "crash",
        "missing",
        "wrong-id",
        "wrong-hash",
        "wrong-finalization",
        "wrong-exit",
        "wrong-revision",
        "unreleased",
    ],
)
def test_missing_mismatched_or_crashed_player_never_succeeds(bundle, child, mode):
    build, output, _manifest = bundle
    child[0][0] = mode
    with pytest.raises((PlayerLaunchError, ValidationError)):
        run_player(PlayerRunOptions(build, output))
    assert child[1][0].poll() is not None


@pytest.mark.parametrize(
    "name", ["session.json", "session-start.json", "diagnostics.json", "process.json"]
)
def test_player_evidence_limit_includes_line_ending(tmp_path, name):
    from cli.utils import play_scenario_player as player, play_scenario_player_session as session

    def publish(data):
        if name == "diagnostics.json":
            player._write_diagnostics(tmp_path, data)
        elif name == "process.json":
            (tmp_path / name).write_bytes(
                player.encode_launcher_evidence(data, "Owned process evidence", tmp_path)
            )
        else:
            session._summary_file(data, tmp_path, name)

    body = {"x": "x" * (65535 - len(b'{"x":""}'))}
    publish(body)
    written = (tmp_path / name).read_bytes()
    assert len(written) == 65536 and written.endswith(b"\n")
    assert session._read_small(tmp_path / name) == body
    with pytest.raises(PlayerLaunchError, match="byte bound"):
        publish({"x": body["x"] + "!"})
    assert (tmp_path / name).read_bytes() == written


@pytest.mark.parametrize("mode", ["failed", "export-error"])
def test_actual_failure_or_report_persistence_error_returns_nonzero(bundle, child, mode):
    build, output, _manifest = bundle
    child[0][0] = mode
    outcome = run_player(PlayerRunOptions(build, output))
    assert outcome.exit_code == 1
    assert outcome.report["status"] == ("failed" if mode == "failed" else "succeeded")


def test_timeout_cancels_once_and_waits_for_actual_native_finalization(bundle, child):
    build, output, _manifest = bundle
    child[0][0] = "cancel"
    outcome = run_player(PlayerRunOptions(build, output, timeout_seconds=1, cleanup_wait_seconds=1))
    assert outcome.exit_code == 1 and outcome.report["status"] == "cancelled"
    assert (outcome.directory / "cancel").read_text() == outcome.report["job_id"] + "\n"
    assert child[1][0].poll() == 1


def test_unresponsive_owned_player_is_killed_after_bounded_cleanup(bundle, child):
    build, output, _manifest = bundle
    child[0][0] = "hang"
    with pytest.raises(PlayerLaunchError):
        run_player(PlayerRunOptions(build, output, timeout_seconds=1, cleanup_wait_seconds=0.1))
    assert child[1][0].poll() is not None


@pytest.mark.parametrize("hard_links", [True, False])
def test_ctrl_c_requires_actual_cleanup_report_before_return(
    bundle, child, monkeypatch, hard_links
):
    build, output, _manifest = bundle
    child[0][0] = "early-cancel"
    real_sleep = player.time.sleep
    interrupted = []

    def interrupt_once(seconds):
        if not interrupted:
            interrupted.append(True)
            raise KeyboardInterrupt
        real_sleep(seconds)

    monkeypatch.setattr(player.time, "sleep", interrupt_once)
    if not hard_links:

        def unsupported(*_args):
            raise OSError(errno.EOPNOTSUPP, "hard links unavailable")

        monkeypatch.setattr(player.os, "link", unsupported)
    command = CliRunner().invoke(
        cli,
        [
            "--format",
            "json",
            "play-scenario",
            "player-run",
            str(build),
            "--output-dir",
            str(output),
            "--cleanup-wait-seconds",
            "1",
        ],
    )
    result = json.loads(command.stdout)
    assert command.exit_code == result["launcher_exit_code"] == 130
    assert result["client_error"] == "Player interrupted; native finalization confirmed"
    report = result["data"]
    assert report["status"] == "cancelled" and report["exit_code"] == 1
    marker = Path(result["output_directory"]) / (
        "cancel" if hard_links else "cancel." + report["job_id"]
    )
    assert marker.read_bytes() == ((report["job_id"] + "\n").encode() if hard_links else b"")
    assert child[1][0].poll() == 1


def test_cancellation_publication_never_replaces_foreign_evidence(tmp_path):
    marker = tmp_path / "cancel"
    marker.write_text("foreign\n", encoding="utf-8")
    with pytest.raises(FileExistsError):
        player._publish_cancellation(tmp_path, "a" * 32)
    assert marker.read_text(encoding="utf-8") == "foreign\n"
    assert not (tmp_path / "cancel.tmp").exists()


@pytest.mark.parametrize(
    "error_code,winerror", [(errno.EOPNOTSUPP, None), (errno.EINVAL, 1), (errno.EINVAL, 50)]
)
def test_cancellation_uses_request_named_marker_when_hard_links_are_unsupported(
    tmp_path, monkeypatch, error_code, winerror
):
    def unsupported(*_args):
        error = OSError(error_code, "hard links unavailable")
        error.winerror = winerror
        raise error

    monkeypatch.setattr(player.os, "link", unsupported)
    player._publish_cancellation(tmp_path, "a" * 32)
    assert (tmp_path / ("cancel." + "a" * 32)).read_bytes() == b""
    assert not (tmp_path / "cancel.tmp").exists()


@pytest.mark.parametrize("change", ["hash", "executable", "scenes", "capabilities", "unknown"])
def test_invalid_bundle_is_rejected_before_launch(bundle, child, change):
    build, output, manifest = bundle
    if change == "hash":
        manifest["definition_hash"] = "f" * 64
    elif change == "executable":
        manifest["executable"] = "../outside.exe"
    elif change == "scenes":
        manifest["scene_paths"] = ["Assets/Unrelated.unity"]
    elif change == "unknown":
        manifest["unexpected"] = True
    else:
        manifest["definition"]["diagnostics"]["screenshot_on_failure"] = True
        manifest["definition_json"] = json.dumps(
            manifest["definition"], sort_keys=True, separators=(",", ":")
        )
        manifest["definition_hash"] = sha256(manifest["definition_json"].encode()).hexdigest()
    (build / "scenario-bundle.json").write_text(json.dumps(manifest))
    with pytest.raises((PlayerLaunchError, ValidationError)):
        run_player(PlayerRunOptions(build, output))
    assert child[1] == [] and not output.exists()


@pytest.mark.parametrize(
    "diagnostic,expected",
    [
        ({}, 0),
        ({"persistence_error": {}}, 0),
        ({"persistence_error": ""}, 0),
        ({"persistence_error": {"stage": "final", "error": "save failed"}}, 1),
        ({"persistence_error": "save failed"}, 1),
        ({"report_error": "save failed"}, 1),
        ({"progress_error": "save failed"}, 1),
    ],
)
def test_cli_exports_actual_native_report_without_editor_connection(
    bundle, child, diagnostic, expected
):
    build, output, _manifest = bundle
    child[0][0] = "diagnostic:" + json.dumps(diagnostic)
    result = CliRunner().invoke(
        cli,
        [
            "--format",
            "json",
            "play-scenario",
            "player-run",
            str(build),
            "--output-dir",
            str(output),
        ],
    )
    assert result.exit_code == expected, result.output
    response = json.loads(result.stdout)
    assert response["success"] is (expected == 0)
    assert response["launcher_exit_code"] == expected
    if expected:
        assert "save failed" in response["error"]
    else:
        assert response["client_error"] is None
    report = response["data"]
    assert report["status"] == "succeeded" and report["exit_code"] == child[1][0].poll() == 0
    assert diagnostic.items() <= report.items()
    directory = output / report["job_id"]
    assert Path(response["output_directory"]) == directory
    assert (directory / "run.json").read_bytes() == json.dumps(report).encode()
    xml = ElementTree.parse(directory / "junit.xml").getroot()
    assert xml.attrib["errors"] == str(expected)
    if not expected:
        assert xml.attrib["tests"] == "1"
    assert xml.find("testcase").attrib["name"] == report["scenario"]["name"]


@pytest.mark.parametrize(
    "mode, error", [("crash", "player_report_missing"), ("wrong-exit", "player_report_invalid")]
)
def test_cli_exposes_unadmitted_run_directory_without_native_result(bundle, child, mode, error):
    build, output, _manifest = bundle
    child[0][0] = mode
    command = CliRunner().invoke(
        cli,
        [
            "--format",
            "json",
            "play-scenario",
            "player-run",
            str(build),
            "--output-dir",
            str(output),
        ],
    )
    response = json.loads(command.stdout)
    assert command.exit_code == response["launcher_exit_code"] == 1
    assert response["data"] is None and response["client_error"] == error
    directory = Path(response["output_directory"])
    assert directory.parent == output
    assert json.loads((directory / "diagnostics.json").read_text())["failure_code"] == error


def test_player_output_is_drained_after_retained_log_limit(bundle, child):
    build, output, _manifest = bundle
    child[0][0] = "loud"
    outcome = run_player(PlayerRunOptions(build, output))
    assert outcome.exit_code == 0
    assert (outcome.directory / "player.log").stat().st_size == player.PROCESS_LOG_LIMIT


def test_player_export_failure_never_returns_cli_success(bundle, child, monkeypatch):
    from cli.commands import play_scenario as commands

    def fail_export(*_arguments):
        raise OSError("fixture export failure")

    monkeypatch.setattr(commands, "write_player_artifacts", fail_export)
    build, output, _manifest = bundle
    result = CliRunner().invoke(
        cli, ["play-scenario", "player-run", str(build), "--output-dir", str(output)]
    )
    assert result.exit_code == 1
    assert "export failure" in result.output


def test_existing_job_directory_is_never_overwritten_or_launched(bundle, child, monkeypatch):
    from types import SimpleNamespace

    build, output, _manifest = bundle
    stale = output / ("a" * 32)
    stale.mkdir(parents=True)
    (stale / "run.json").write_text("stale evidence")
    monkeypatch.setattr(player, "uuid4", lambda: SimpleNamespace(hex="a" * 32))
    with pytest.raises(FileExistsError):
        run_player(PlayerRunOptions(build, output))
    assert (stale / "run.json").read_text() == "stale evidence"
    assert child[1] == []


def test_large_or_missing_manifest_is_rejected_before_process_start(bundle, child):
    build, output, _manifest = bundle
    manifest_path = build / "scenario-bundle.json"
    manifest_path.write_bytes(b"x" * (player.MANIFEST_LIMIT + 1))
    with pytest.raises(PlayerLaunchError):
        run_player(PlayerRunOptions(build, output))
    manifest_path.unlink()
    with pytest.raises(FileNotFoundError):
        run_player(PlayerRunOptions(build, output))
    assert child[1] == []


def test_player_junit_records_client_deadline_error_without_rewriting_native_json(bundle, child):
    from cli.utils.play_scenario_reports import write_player_artifacts

    build, output, _manifest = bundle
    outcome = run_player(PlayerRunOptions(build, output))
    original = (outcome.directory / "run.json").read_bytes()
    _json_path, xml_path = write_player_artifacts(
        outcome.report, outcome.directory, "Player launcher deadline expired"
    )
    xml = ElementTree.parse(xml_path).getroot()
    assert xml.attrib["errors"] == "1"
    assert (outcome.directory / "run.json").read_bytes() == original


@pytest.mark.parametrize("capability", ["screenshot", "property"])
def test_each_unsupported_capability_is_rejected_before_launch(bundle, child, capability):
    build, output, manifest = bundle
    if capability == "screenshot":
        manifest["definition"]["diagnostics"]["screenshot_on_failure"] = True
    else:
        manifest["definition"]["steps"].append(
            {
                "name": "Scalar property",
                "action": "wait_object",
                "target": "Player",
                "component": "State",
                "property": {"path": "counter", "equals": 1},
            }
        )
    manifest["definition_json"] = json.dumps(
        manifest["definition"], sort_keys=True, separators=(",", ":")
    )
    manifest["definition_hash"] = sha256(manifest["definition_json"].encode()).hexdigest()
    (build / "scenario-bundle.json").write_text(json.dumps(manifest))
    with pytest.raises(PlayerLaunchError, match="unsupported runtime capabilities"):
        run_player(PlayerRunOptions(build, output))
    assert child[1] == []


def test_native_null_step_options_round_trip_without_weakening_authored_schema(bundle, child):
    build, output, manifest = bundle
    optionals = {
        "scene",
        "target",
        "target_id",
        "reset_ids",
        "click_mode",
        "count",
        "active",
        "component",
        "property",
        "stable_for_ms",
    }
    for step in manifest["definition"]["steps"]:
        for field in optionals - set(step):
            step[field] = None
    manifest["definition_json"] = json.dumps(
        manifest["definition"], sort_keys=True, separators=(",", ":")
    )
    manifest["definition_hash"] = sha256(manifest["definition_json"].encode()).hexdigest()
    (build / "scenario-bundle.json").write_text(json.dumps(manifest))
    outcome = run_player(PlayerRunOptions(build, output))
    assert outcome.exit_code == 0
    with pytest.raises(ValidationError):
        PlayScenario.model_validate(manifest["definition"])


def test_report_resource_release_proof_rejects_bool_coercion(bundle):
    _build, _output, manifest = bundle
    with pytest.raises(ValidationError):
        player.PlayerFinalReport.model_validate(
            {
                "job_id": "a" * 32,
                "scenario": manifest["definition"],
                "status": "succeeded",
                "execution_environment": "player",
                "finalization_state": "completed",
                "exit_code": 0,
                "repeat_count": 1,
                "timeout_seconds": 300,
                "reproduction": {},
                "runner_resources_released": 1,
                "started_unix_ms": 1,
                "finished_unix_ms": 2,
            }
        )


def test_process_receipt_write_failure_still_joins_owned_output(bundle, child, monkeypatch):
    # Given: a real owned child and a failed process evidence write.
    build, output, _manifest = bundle
    original_write = Path.write_bytes
    original_thread = player.Thread
    joined = []

    class TrackedThread(original_thread):
        def join(self, timeout=None):
            super().join(timeout)
            joined.append(not self.is_alive())

    def fail_receipt(path, data):
        if path.name == "process.json":
            raise OSError("fixture process receipt failure")
        return original_write(path, data)

    monkeypatch.setattr(player, "Thread", TrackedThread)
    monkeypatch.setattr(Path, "write_bytes", fail_receipt)
    # When: persistence fails after the child exits.
    with pytest.raises(OSError, match="process receipt failure"):
        run_player(PlayerRunOptions(build, output))
    # Then: the output owner was joined and the child is gone.
    assert joined == [True]
    assert child[1][0].poll() is not None


@pytest.mark.parametrize("status", ["succeeded", "failed", "timed_out"])
def test_player_junit_preserves_native_interval_metadata_and_json_bytes(tmp_path, status):
    from cli.utils.play_scenario_reports import write_player_artifacts

    raw = {
        "job_id": "a" * 32,
        "scenario": {"name": "repeat-duration"},
        "status": status,
        "started_unix_ms": 1791580000123,
        "finished_unix_ms": 1791580005610,
        "repeat_count": 2,
        "timeout_seconds": 60,
        "reproduction": {
            "definition_hash": "b" * 64,
            "source_revision": "duration-fixture",
            "unity_version": "6000.0.69f1",
            "package_version": "fixture-version",
        },
        "unknown_native_evidence": {"preserved": True},
    }
    original = (json.dumps(raw, indent=3) + "\n").encode("utf-8")
    (tmp_path / "run.json").write_bytes(original)
    json_path, xml_path = write_player_artifacts(raw, tmp_path)
    xml = ElementTree.parse(xml_path).getroot()
    case = xml.find("testcase")
    assert xml.attrib["time"] == case.attrib["time"] == "5.487"
    suite_properties = {
        entry.attrib["name"]: entry.attrib["value"] for entry in xml.findall("properties/property")
    }
    assert suite_properties["repeat_count"] == "2"
    assert suite_properties["timeout_seconds"] == "60"
    assert suite_properties["source_revision"] == "duration-fixture"
    case_properties = {
        entry.attrib["name"]: entry.attrib["value"] for entry in case.findall("properties/property")
    }
    assert case_properties["job_id"] == "a" * 32
    assert case_properties["unity_version"] == "6000.0.69f1"
    assert case_properties["package_version"] == "fixture-version"
    assert xml.attrib["failures"] == ("1" if status == "failed" else "0")
    assert xml.attrib["errors"] == ("1" if status == "timed_out" else "0")
    assert json_path.read_bytes() == original

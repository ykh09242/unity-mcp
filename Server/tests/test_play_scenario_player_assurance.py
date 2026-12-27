"""Bounded payload, progress ownership and finite session regressions."""

from dataclasses import asdict
from hashlib import sha256
import json
import os
from pathlib import Path
from xml.etree import ElementTree

from cli.main import cli
from cli.utils.play_scenario_player import (
    PlayerFinalReport,
    PlayerLaunchError,
    PlayerRunOptions,
    run_player,
)
from cli.utils.play_scenario_player_payload import PayloadFile, PlayerPayloadError
from cli.utils import play_scenario_player_payload as payload_module
from cli.utils import play_scenario_player_session as session_module
from cli.utils.play_scenario_player_progress import (
    ProgressIdentity,
    ProgressObserver,
    open_progress_snapshot,
    read_progress_bytes,
)
from cli.utils.play_scenario_player_session import PlayerSessionOptions, run_player_session
from click.testing import CliRunner
from pydantic import ValidationError
import pytest

from .test_play_scenario_player import bundle, child


@pytest.fixture
def verified_bundle(bundle):
    build, output, manifest = bundle
    executable = build / manifest["executable"]
    inventory = [
        {
            "path": executable.name,
            "size_bytes": executable.stat().st_size,
            "sha256": sha256(executable.read_bytes()).hexdigest(),
        }
    ]
    encoded = json.dumps(inventory, ensure_ascii=False, sort_keys=True, separators=(",", ":"))
    manifest.update(
        schema_version=2,
        build_id="a" * 32,
        build_source_revision="build-label",
        payload_inventory=inventory,
        payload_inventory_json=encoded,
        payload_hash=sha256(encoded.encode()).hexdigest(),
    )
    (build / "scenario-bundle.json").write_text(json.dumps(manifest))
    return build, output, manifest


_FAILURE = {
    "code": "condition_unmet",
    "stage": "main",
    "iteration": 1,
    "step_index": 0,
    "expected": "visible",
    "actual": "hidden",
    "message": "gate missing",
}
_FAILURE_REPORTS = [
    {"failure": _FAILURE},
    {"cleanup_failures": [{**_FAILURE, "stage": "cleanup"}]},
]


@pytest.mark.parametrize("payload", ["bundle", "verified_bundle"])
@pytest.mark.parametrize(
    "stage,status,ledger,extra",
    [
        ("main", "passed", True, {}),
        ("main", "passed", True, {"failure": None, "cleanup_failures": []}),
        *(
            ("main", "passed", ledger, data)
            for data in _FAILURE_REPORTS
            for ledger in (True, False)
        ),
        ("main", "failed", False, {}),
        ("main", "failed", True, {}),
        ("main", "skipped", False, {}),
        ("cleanup", "failed", True, {}),
        ("cleanup", "failed", False, {}),
    ],
)
def test_player_step_conflict_survives_export(
    request, child, payload, stage, status, ledger, extra
):
    from cli.utils.play_scenario_html import export_html

    build, output, manifest = request.getfixturevalue(payload)
    diagnostic = {"steps": [{"iteration": 1, "stage": stage, "status": status, "step_index": 0}]}
    diagnostic.update(extra)
    child[0][0] = ("ledger:" if ledger else "diagnostic:") + json.dumps(diagnostic)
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
    response = json.loads(result.stdout)
    expected = int(status != "passed" or any(extra.values()))
    assert result.exit_code == response["launcher_exit_code"] == expected, result.output
    assert response["success"] is (expected == 0)
    run = response["data"]
    assert run["player_schema_version"] == manifest["schema_version"]
    assert run["status"] == "succeeded" and run["exit_code"] == child[1][0].poll() == 0
    directory = output / run["job_id"]
    assert (directory / "run.json").read_bytes() == json.dumps(run).encode()
    assert diagnostic.items() <= run.items()
    if ledger:
        assert run["iteration_results_version"] == 1
        assert run["iteration_results"] == [
            dict(
                iteration=1,
                status="passed",
                started_unix_ms=run["started_unix_ms"],
                finished_unix_ms=run["finished_unix_ms"],
            )
        ]
    xml = ElementTree.parse(directory / "junit.xml").getroot()
    assert xml.get("errors") == str(expected)
    export_html(directory / "run.json", directory / "run.html")
    html = (directory / "run.html").read_text(encoding="utf-8")
    assert ('class="status good">succeeded' in html) is (expected == 0)
    if any(extra.values()):
        assert "failure" in response["client_error"] and "gate missing" in html
    elif expected:
        assert "non-passed step" in response["client_error"]
        assert "non-passed step" in html


@pytest.mark.parametrize("failure", [{"steps": [{"status": "skipped"}]}, *_FAILURE_REPORTS])
def test_player_step_conflict_survives_session_recovery(verified_bundle, child, tmp_path, failure):
    from cli.utils.play_scenario_session_recovery import recover_player_session

    build, output, _ = verified_bundle
    child[0][0] = "diagnostic:" + json.dumps(failure)
    summary, directory, code = run_player_session(
        PlayerSessionOptions(
            build_directory=build,
            output_directory=output,
            mode="fresh-process",
            iterations=2,
            interval_seconds=0.0,
        )
    )
    assert code == 1 and summary["status"] == "failed" and len(child[1]) == 1
    _, recovered, _ = recover_player_session(directory, tmp_path / "recovered")
    for root in (directory, recovered):
        entry = json.loads((root / "outcomes.jsonl").read_bytes())
        assert entry["exit_code"] == 1 and entry["actual_exit_code"] == 0
        assert entry["client_error"] and entry["iteration_counts"]["passed"] == 0
        assert int(ElementTree.parse(root / "junit.xml").getroot().attrib["errors"]) > 0


def test_persistence_failure_stops_session_even_with_continue(verified_bundle, child):
    build, output, _ = verified_bundle
    child[0][0] = 'diagnostic:{"persistence_error":{"error":"save failed"}}'
    summary, directory, code = run_player_session(
        PlayerSessionOptions(
            build_directory=build,
            output_directory=output,
            mode="fresh-process",
            iterations=2,
            failure_policy="continue",
            interval_seconds=0.0,
        )
    )
    assert code == 1 and len(child[1]) == 1
    assert summary["session_error"] == "session_child_artifact_failed"
    entry = json.loads((directory / "outcomes.jsonl").read_bytes())
    assert entry["exit_code"] == 1 and entry["actual_exit_code"] == 0
    assert entry["status"] == "succeeded" and entry["client_error"]
    native = (directory / entry["artifact_directory"] / "run.json").read_bytes()
    assert sha256(native).hexdigest() == entry["native_report_sha256"]
    assert json.loads(native)["persistence_error"]["error"] == "save failed"
    assert int(ElementTree.parse(directory / "junit.xml").getroot().attrib["errors"]) > 0


@pytest.mark.parametrize(
    "failure",
    [{"persistence_error": "save failed"}, {"steps": [{"status": "failed"}]}, *_FAILURE_REPORTS],
)
def test_evidence_failure_reaches_regression_gate(verified_bundle, child, failure):
    from cli.utils.play_scenario_regression import run_regression

    build, output, _ = verified_bundle
    child[0][0] = "diagnostic:" + json.dumps(failure)
    profile = build.parent / "profile.json"
    profile.write_text(
        json.dumps(
            {"schema_version": 1, "name": "Smoke", "execution": {"build_directory": "build"}}
        )
    )
    result = run_regression(profile, output)
    assert result.exit_code == result.execution_exit_code == 1
    native = next((output / "execution").glob("*/run.json"))
    assert failure.items() <= json.loads(native.read_bytes()).items()
    assert ElementTree.parse(output / "junit.xml").getroot().attrib["failures"] == "1"


def test_loader_comparison_rechecks_saved_publication(verified_bundle, child):
    from types import SimpleNamespace
    from services.verification.loader_compare import _capture

    build, output, manifest = verified_bundle
    child[0][0] = "clocked:success"
    outcome = run_player(PlayerRunOptions(build, output, require_verified_payload=True))
    candidate = SimpleNamespace(
        build_id=manifest["build_id"],
        payload_hash=manifest["payload_hash"],
        source_revision=manifest["build_source_revision"],
        scenario=manifest["scenario_name"],
    )
    _capture(outcome.directory, candidate)
    path = outcome.directory / "run.json"
    clean = json.loads(path.read_bytes())
    for key in ("persistence_error", "progress_error", "report_error"):
        path.write_text(json.dumps({**clean, key: "save failed"}))
        with pytest.raises(ValueError, match="disagree"):
            _capture(outcome.directory, candidate)
    for failure in [{"steps": [{"status": "skipped"}]}, *_FAILURE_REPORTS]:
        path.write_text(json.dumps({**clean, **failure}))
        with pytest.raises(ValueError, match="disagree"):
            _capture(outcome.directory, candidate)


def test_large_inventory_and_build_bytes_round_trip(verified_bundle):
    from cli.utils.play_scenario_player import PlayerBundle, _read_json, MANIFEST_LIMIT

    build, _output, manifest = verified_bundle
    inventory = [
        {
            "path": f"Data/{'a' * 200}{index:05d}",
            "size_bytes": 20 * 1024**3 if index == 0 else 0,
            "sha256": "a" * 64,
        }
        for index in range(5000)
    ]
    encoded = json.dumps(inventory, ensure_ascii=False, sort_keys=True, separators=(",", ":"))
    assert len(encoded.encode()) > 1024**2
    manifest.update(
        payload_inventory=inventory,
        payload_inventory_json=encoded,
        payload_hash=sha256(encoded.encode()).hexdigest(),
    )
    path = build / "scenario-bundle.json"
    path.write_text(json.dumps(manifest), encoding="utf-8")
    parsed = PlayerBundle.model_validate(_read_json(path, MANIFEST_LIMIT))
    assert len(parsed.payload.payload_inventory) == 5000
    assert parsed.payload.payload_inventory[0].size_bytes == 20 * 1024**3


@pytest.mark.parametrize(
    "mode,error",
    [
        ("missing-heartbeat", "player_heartbeat_missing"),
        ("stale-heartbeat", "player_progress_invalid"),
    ],
)
def test_cli_explains_invalid_heartbeat_when_native_run_succeeded(
    verified_bundle, child, mode, error
):
    build, output, _manifest = verified_bundle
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
    assert response["success"] is False and response["client_error"] == error
    report = response["data"]
    assert report["status"] == "succeeded" and report["exit_code"] == 0
    assert json.loads((Path(response["output_directory"]) / "run.json").read_text()) == report


@pytest.mark.parametrize("correction", [-60, -5, -2, 3600])
def test_launcher_and_session_ignore_wall_clock_steps(
    verified_bundle, child, monkeypatch, correction
):
    import time
    from types import SimpleNamespace
    from cli.utils import play_scenario_player as player

    build, output, _ = verified_bundle
    for module in (player, session_module):
        stamps = iter((1_700_000_000, 1_700_000_000 + correction))
        monkeypatch.setattr(
            module,
            "time",
            SimpleNamespace(
                time=lambda values=stamps: next(values),
                monotonic=time.monotonic,
                sleep=time.sleep,
            ),
        )
    summary, directory, code = run_player_session(
        PlayerSessionOptions(
            build_directory=build,
            output_directory=output,
            iterations=1,
            mode="fresh-process",
        )
    )
    assert code == 0
    receipt = json.loads(next((directory / "runs").glob("*/process.json")).read_bytes())
    for record in (summary, receipt):
        assert 0 <= record["finished_unix_ms"] - record["started_unix_ms"] < 60_000
    receipt["finished_unix_ms"] = receipt["started_unix_ms"] - 1
    with pytest.raises(ValidationError):
        session_module.PlayerProcessReceipt.model_validate(receipt)


def test_verified_player_preserves_payload_and_process_proof(verified_bundle, child):
    build, output, manifest = verified_bundle
    outcome = run_player(
        PlayerRunOptions(
            build, output, expected_build_revision="build-label", source_revision="caller-label"
        )
    )
    assert outcome.exit_code == 0
    assert outcome.report["reproduction"]["payload_hash"] == manifest["payload_hash"]
    assert outcome.report["reproduction"]["source_revision"] == "caller-label"
    proof = json.loads((outcome.directory / "process.json").read_bytes())
    assert proof["process_id"] == child[1][0].pid
    assert proof["process_ended"] is True and proof["actual_exit_code"] == 0
    assert proof["forced_termination"] is False
    assert proof["progress_observations"][0]["main_loop_sequence"] == 1
    assert len((outcome.directory / "process.json").read_bytes()) <= 65536


@pytest.mark.parametrize(
    "change", ["extra", "missing", "changed", "revision", "identity", "canonical"]
)
def test_payload_failures_prevent_child_admission(verified_bundle, child, change):
    build, output, manifest = verified_bundle
    kwargs = {}
    if change == "extra":
        (build / "extra.bin").write_bytes(b"extra")
    elif change == "missing":
        (build / manifest["executable"]).unlink()
    elif change == "changed":
        (build / manifest["executable"]).write_bytes(b"tampered")
    elif change == "revision":
        kwargs["expected_build_revision"] = "other-label"
    elif change == "identity":
        kwargs["expected_build_id"] = "b" * 32
    else:
        manifest["payload_inventory_json"] += " "
        manifest["payload_hash"] = sha256(manifest["payload_inventory_json"].encode()).hexdigest()
        (build / "scenario-bundle.json").write_text(json.dumps(manifest))
    with pytest.raises((PlayerLaunchError, PlayerPayloadError, ValidationError, OSError)):
        run_player(PlayerRunOptions(build, output, **kwargs))
    assert child[1] == []


def test_payload_excludes_file_replaced_after_inventory_even_with_matching_bytes(
    verified_bundle, monkeypatch
):
    from cli.utils.play_scenario_player import PlayerBundle

    build, output, manifest = verified_bundle
    executable = build / manifest["executable"]
    payload = PlayerBundle.model_validate(manifest).payload
    assert payload is not None
    # Give Windows a distinct file creation and modification time before admission.
    original = executable.stat()
    mtime = original.st_mtime_ns - 100_000_000_000
    os.utime(executable, ns=(original.st_atime_ns, mtime))
    inventory = payload_module.payload_file_stamps
    assert payload_module.verified_payload_files(build, payload) == inventory(build, None)

    replacement = output.parent / "replacement"
    replacement.write_bytes(executable.read_bytes())
    os.utime(replacement, ns=(original.st_atime_ns, mtime))

    def inventory_then_replace(root, deadline):
        frozen = inventory(root, deadline)
        replacement.replace(executable)
        return frozen

    monkeypatch.setattr(payload_module, "payload_file_stamps", inventory_then_replace)
    with pytest.raises(PlayerPayloadError, match="changed before hashing"):
        payload_module.verified_payload_files(build, payload)


@pytest.mark.parametrize(
    "value",
    [
        "../x",
        "x\\y",
        "con.txt",
        "foo.",
        "foo ",
        "a:x",
        "a\u007fb",
        ".env-secret",
    ],
)
def test_inventory_rejects_path_aliases_before_reads(value):
    with pytest.raises((PlayerPayloadError, ValidationError)):
        PayloadFile(path=value, size_bytes=0, sha256="0" * 64)


def test_ordinary_gamedata_directory_is_allowed():
    assert PayloadFile(path="StreamingAssets/GameData/value.bin", size_bytes=0, sha256="0" * 64)
    assert PayloadFile(path="Assets/Resources/GameData/value.bin", size_bytes=0, sha256="0" * 64)


def test_compare_is_explicit_batches_and_eviction_is_bounded(verified_bundle, child):
    build, output, _manifest = verified_bundle
    summary, directory, code = run_player_session(
        PlayerSessionOptions(
            build_directory=build,
            output_directory=output,
            mode="compare",
            iterations=2,
            batch_size=2,
            retain_reports=2,
            interval_seconds=0.0,
        )
    )
    assert code == 0 and summary["status"] == "succeeded"
    assert summary["children_started"] == summary["children_finalized"] == 3
    assert summary["completed_iterations"] == {"shared-batches": 2, "fresh-process": 2}
    assert summary["iterations_per_process"] == {"shared-batches": 2, "fresh-process": 1}
    assert all(summary["arms_complete"].values())
    assert len(list((directory / "runs").iterdir())) == 2
    assert len(summary["retained_job_ids"]) == 2
    assert len(child[1]) == 3 and len({process.pid for process in child[1]}) == 3
    entries = [
        json.loads(line) for line in (directory / "outcomes.jsonl").read_bytes().splitlines()
    ]
    assert [entry["repeat_count"] for entry in entries] == [2, 1, 1]
    assert all(entry["native_report_available"] for entry in entries)
    evicted = entries[0]
    assert not (directory / evicted["artifact_directory"]).exists()
    for entry, process in zip(entries, child[1], strict=True):
        assert entry["process_id"] == process.pid
        assert entry["actual_exit_code"] == 0 and entry["process_ended"] is True
        assert entry["forced_termination"] is False
        assert entry["process_started_unix_ms"] <= entry["process_finished_unix_ms"]
        assert len(entry["request_sha256"]) == 64
        assert entry["definition_hash"] == _manifest["definition_hash"]
        assert entry["payload_hash"] == _manifest["payload_hash"]
        assert len(json.dumps(entry).encode()) <= session_module.OUTCOME_LIMIT
    retained = entries[-1]
    proof = json.loads((directory / retained["artifact_directory"] / "process.json").read_bytes())
    assert retained["process_started_unix_ms"] == proof["started_unix_ms"]
    assert retained["process_finished_unix_ms"] == proof["finished_unix_ms"]
    assert retained["request_sha256"] == proof["request_sha256"]

    xml = ElementTree.parse(directory / "junit.xml").getroot()
    assert xml.attrib["tests"] == "3" and xml.attrib["errors"] == "0"


@pytest.mark.parametrize("policy,count", [("stop", 1), ("continue", 2)])
def test_first_failure_is_pinned_without_retry_to_green(verified_bundle, child, policy, count):
    build, output, _manifest = verified_bundle
    child[0][0] = "failed"
    summary, directory, code = run_player_session(
        PlayerSessionOptions(
            build_directory=build,
            output_directory=output,
            mode="fresh-process",
            iterations=2,
            retain_reports=1,
            failure_policy=policy,
            interval_seconds=0.0,
        )
    )
    assert code == 1 and summary["status"] == "failed"
    assert summary["children_started"] == summary["children_finalized"] == count
    failure = dict(summary["first_failure"] or {})
    assert isinstance(failure, dict)
    assert failure["job_id"] == summary["retained_job_ids"][0]
    assert len(list((directory / "runs").iterdir())) == 1
    assert len(child[1]) == count


@pytest.mark.parametrize("executed", [0, 1, 2])
@pytest.mark.parametrize("policy,batches", [("stop", 1), ("continue", 2)])
def test_skipped_future_iterations_do_not_complete_a_session_arm(
    verified_bundle, child, monkeypatch, executed, policy, batches
):
    from cli.utils import play_scenario_player as player_module

    build, output, _manifest = verified_bundle
    child[0][0] = "failed"
    read = player_module._read_json

    def with_skipped_tail(path, limit):
        report = read(path, limit)
        if path.name == "run.json":
            report["steps"] = [
                {
                    "iteration": iteration,
                    "step_index": index,
                    "name": f"step-{index}",
                    "action": "wait_scene",
                    "stage": "main",
                    "status": (
                        "skipped"
                        if iteration > executed
                        else "failed"
                        if iteration == executed and index == 1
                        else "passed"
                    ),
                    "started_unix_ms": 1 if iteration <= executed else None,
                    "finished_unix_ms": 2,
                }
                for iteration in range(1, report["repeat_count"] + 1)
                for index in range(2)
            ]
            path.write_text(json.dumps(report), encoding="utf-8")
        return report

    monkeypatch.setattr(player_module, "_read_json", with_skipped_tail)
    result = CliRunner().invoke(
        cli,
        [
            "--format",
            "json",
            "play-scenario",
            "player-session",
            str(build),
            "--output-dir",
            str(output),
            "--iterations",
            str(3 * batches),
            "--batch-size",
            "3",
            "--failure-policy",
            policy,
            "--interval-seconds",
            "0",
        ],
    )
    assert result.exit_code == 1, result.output
    response = json.loads(result.output)
    assert response["success"] is False
    summary = response["data"]
    directory = output / summary["session_id"]
    assert summary["status"] == "failed"
    assert len(child[1]) == batches
    assert summary["scheduled_iterations"] == {"shared-batches": 3 * batches}
    assert summary["completed_iterations"] == {"shared-batches": executed * batches}
    assert summary["arms_complete"] == {"shared-batches": False}
    saved = json.loads((directory / "session.json").read_bytes())
    assert saved["completed_iterations"] == summary["completed_iterations"]
    assert saved["arms_complete"] == summary["arms_complete"]
    junit = ElementTree.parse(directory / "junit.xml").getroot()
    assert junit.attrib["failures"] == str(batches)
    assert junit.attrib["errors"] == "1"
    incomplete = junit.find("./testcase[@name='session_completion']/error")
    assert incomplete is not None and incomplete.attrib["type"] == "session_incomplete"


def test_crash_has_exit_evidence_and_incomplete_arm(verified_bundle, child):
    build, output, _manifest = verified_bundle
    child[0][0] = "crash"
    summary, directory, code = run_player_session(
        PlayerSessionOptions(
            build_directory=build,
            output_directory=output,
            mode="fresh-process",
            iterations=2,
            interval_seconds=0.0,
        )
    )
    assert code == 1 and summary["status"] == "failed"
    assert summary["children_finalized"] == 1 and not summary["arms_complete"]["fresh-process"]
    failure = dict(summary["first_failure"] or {})
    assert isinstance(failure, dict)
    proof = json.loads((directory / failure["artifact_directory"] / "process.json").read_bytes())
    assert proof["actual_exit_code"] == 7 and proof["process_ended"]
    assert ElementTree.parse(directory / "junit.xml").getroot().attrib["errors"] == "2"


@pytest.mark.parametrize(
    "key,value",
    [
        ("iterations", 1001),
        ("iterations", True),
        ("retain_reports", 0),
        ("batch_size", 1),
        ("interval_seconds", float("nan")),
        ("max_runtime_seconds", 86401),
    ],
)
def test_session_bounds_reject_before_launch(bundle, child, key, value):
    build, output, _manifest = bundle
    with pytest.raises(ValidationError):
        PlayerSessionOptions(build_directory=build, output_directory=output, **{key: value})
    assert child[1] == []


def test_session_cli_wires_verified_contract(verified_bundle, child):
    build, output, _manifest = verified_bundle
    result = CliRunner().invoke(
        cli,
        [
            "--format",
            "json",
            "play-scenario",
            "player-session",
            str(build),
            "--output-dir",
            str(output),
            "--mode",
            "compare",
            "--iterations",
            "2",
            "--batch-size",
            "2",
            "--interval-seconds",
            "0",
            "--expected-build-revision",
            "build-label",
        ],
    )
    assert result.exit_code == 0, result.output
    assert json.loads(result.output)["data"]["children_started"] == 3


def test_snapshot_reader_bounds_and_ownership(tmp_path):
    path = tmp_path / "progress.json"
    path.write_bytes(b"snapshot")
    with open_progress_snapshot(path) as stream:
        assert stream.read() == b"snapshot"
    assert stream.closed
    path.unlink()
    path.write_bytes(b"x" * 16385)
    with pytest.raises(ValueError):
        read_progress_bytes(path)


@pytest.mark.skipif(os.name != "nt", reason="Windows replacement sharing contract")
def test_windows_reader_allows_atomic_replacement_while_open(tmp_path):
    import ctypes
    from ctypes import wintypes

    original = tmp_path / "progress.json"
    replacement = tmp_path / "replacement.json"
    original.write_bytes(b"original")
    replacement.write_bytes(b"replacement")
    replace = ctypes.WinDLL("kernel32", use_last_error=True).ReplaceFileW
    replace.argtypes = [
        wintypes.LPCWSTR,
        wintypes.LPCWSTR,
        wintypes.LPCWSTR,
        wintypes.DWORD,
        ctypes.c_void_p,
        ctypes.c_void_p,
    ]
    replace.restype = wintypes.BOOL
    with open_progress_snapshot(original) as reader:
        assert replace(str(original), str(replacement), None, 0, None, None), (
            ctypes.get_last_error()
        )
        assert reader.read() == b"original"
    assert read_progress_bytes(original) == b"replacement"


def test_observer_deduplicates_and_bounds_update_evidence(tmp_path):
    identity = ProgressIdentity("a" * 32, "b" * 64, "c" * 32, "d" * 64, "label", 123)
    observer = ProgressObserver(identity)
    path = tmp_path / "progress.json"
    for sequence in range(140):
        receipt = {
            "schema_version": 1,
            **asdict(identity),
            "sequence": sequence,
            "main_loop_sequence": sequence,
            "heartbeat_unix_ms": sequence,
            "elapsed_ms": sequence,
            "phase": "running",
            "iteration": 1,
            "stage": "steps",
            "step_index": 0,
            "status": "running",
        }
        path.write_text(json.dumps(receipt))
        observer.observe(path)
        observer.observe(path)
    assert len(observer.observations) == 128
    assert observer.observations[0]["sequence"] == 12
    assert observer.heartbeat_observed and observer.first_error is None


def test_directory_discovery_is_bounded_before_next_admission(verified_bundle, child, monkeypatch):
    build, output, _manifest = verified_bundle
    for index in range(4):
        (build / f"empty-{index}").mkdir()
    monkeypatch.setattr(payload_module, "PAYLOAD_DIRECTORY_LIMIT", 3)
    with pytest.raises(PlayerPayloadError, match="too many directories"):
        run_player(PlayerRunOptions(build, output))
    assert child[1] == []


def test_session_export_failure_preserves_native_bytes_and_first_failure(
    verified_bundle, child, monkeypatch
):
    build, output, _manifest = verified_bundle

    def fail_export(*_arguments):
        raise OSError("export fixture")

    monkeypatch.setattr(session_module, "write_player_artifacts", fail_export)
    summary, directory, code = run_player_session(
        PlayerSessionOptions(
            build_directory=build,
            output_directory=output,
            mode="fresh-process",
            iterations=2,
            interval_seconds=0.0,
        )
    )
    assert code == 1 and summary["children_started"] == 1
    failure = dict(summary["first_failure"] or {})
    assert isinstance(failure, dict)
    assert failure["native_report_available"] and failure["client_error"]
    native = directory / failure["artifact_directory"] / "run.json"
    assert sha256(native.read_bytes()).hexdigest() == failure["native_report_sha256"]


def test_player_junit_preserves_build_provenance(verified_bundle, child):
    from cli.utils.play_scenario_reports import write_player_artifacts

    build, output, manifest = verified_bundle
    outcome = run_player(PlayerRunOptions(build, output))
    original = (outcome.directory / "run.json").read_bytes()
    write_player_artifacts(outcome.report, outcome.directory)
    assert (outcome.directory / "run.json").read_bytes() == original
    values = {
        prop.attrib["name"]: prop.attrib["value"]
        for prop in ElementTree.parse(outcome.directory / "junit.xml").iter("property")
    }
    assert manifest["payload_hash"] in values.values()
    assert "launcher_admission" in values.values()


def test_session_cancellation_stops_admission_and_waits_for_owned_exit(
    verified_bundle, child, monkeypatch
):
    from cli.utils import play_scenario_player as player_module

    build, output, _manifest = verified_bundle
    child[0][0] = "cancel"
    real_sleep = player_module.time.sleep
    interrupted = []

    def interrupt_once(seconds):
        if not interrupted:
            interrupted.append(True)
            raise KeyboardInterrupt
        real_sleep(seconds)

    monkeypatch.setattr(player_module.time, "sleep", interrupt_once)
    summary, directory, code = run_player_session(
        PlayerSessionOptions(
            build_directory=build,
            output_directory=output,
            mode="fresh-process",
            iterations=2,
            cleanup_wait_seconds=1,
            interval_seconds=0.0,
        )
    )
    assert code == 130 and summary["status"] == "cancelled"
    assert summary["children_started"] == summary["children_finalized"] == 1
    assert len(child[1]) == 1 and child[1][0].poll() == 1
    failure = dict(summary["first_failure"] or {})
    child_directory = directory / failure["artifact_directory"]
    request = json.loads((child_directory / "request.json").read_bytes())
    assert failure["job_id"] == request["job_id"]
    assert (child_directory / "cancel").read_bytes() == (request["job_id"] + "\n").encode()


def test_session_deadline_cancels_owned_child_and_marks_arm_incomplete(verified_bundle, child):
    build, output, _manifest = verified_bundle
    child[0][0] = "cancel"
    summary, _directory, code = run_player_session(
        PlayerSessionOptions(
            build_directory=build,
            output_directory=output,
            mode="fresh-process",
            iterations=2,
            max_runtime_seconds=2,
            cleanup_wait_seconds=1,
            interval_seconds=0.0,
        )
    )
    assert code == 1 and summary["status"] == "timed_out"
    assert summary["children_started"] == summary["children_finalized"] == 1
    assert summary["arms_complete"]["fresh-process"] is False


def test_continue_crash_advances_planned_batch_without_retry(verified_bundle, child):
    build, output, _manifest = verified_bundle
    child[0][0] = "crash"
    summary, _directory, code = run_player_session(
        PlayerSessionOptions(
            build_directory=build,
            output_directory=output,
            mode="fresh-process",
            iterations=2,
            failure_policy="continue",
            retain_reports=1,
            interval_seconds=0.0,
        )
    )
    assert code == 1 and summary["children_started"] == summary["children_finalized"] == 2
    assert summary["scheduled_iterations"]["fresh-process"] == 2
    assert summary["completed_iterations"]["fresh-process"] == 0
    assert dict(summary["first_failure"] or {})["job_id"] == summary["retained_job_ids"][0]


@pytest.mark.skipif(os.name != "nt", reason="Windows replacement retry contract")
@pytest.mark.parametrize("error,retry", [(2, True), (32, True), (33, True), (5, False)])
def test_snapshot_reader_retries_only_bounded_replacement_errors(
    tmp_path, monkeypatch, error, retry
):
    import ctypes
    from contextlib import contextmanager
    from cli.utils import play_scenario_player_progress as progress_module

    path = tmp_path / "progress.json"
    path.write_bytes(b"receipt")
    attempts = []

    @contextmanager
    def unavailable(_path):
        attempts.append(True)
        if attempts:
            raise ctypes.WinError(error)
        yield None  # The context-manager exception occurs before acquisition.

    sleeps = []
    monkeypatch.setattr(progress_module.time, "monotonic", lambda: 0.0)
    monkeypatch.setattr(progress_module.time, "sleep", sleeps.append)
    monkeypatch.setattr(progress_module, "open_progress_snapshot", unavailable)
    with pytest.raises(OSError):
        read_progress_bytes(path)
    assert len(attempts) == (3 if retry else 1)
    assert sleeps == ([0.01, 0.01] if retry else [])


def test_missing_progress_is_unavailable_without_claiming_an_integrity_failure(tmp_path):
    observer = ProgressObserver(ProgressIdentity("a" * 32, "b" * 64, None, None, None, 123))
    observer.observe(tmp_path / "missing.json")
    assert observer.first_error is None
    assert observer.unavailable_observations == 1 and not observer.heartbeat_observed


def test_progress_malformed_receipt_and_read_failure_are_not_retried(tmp_path, monkeypatch):
    import ctypes
    from contextlib import contextmanager
    from cli.utils import play_scenario_player_progress as progress_module

    path = tmp_path / "progress.json"
    path.write_bytes(b"{malformed")
    observer = ProgressObserver(ProgressIdentity("a" * 32, "b" * 64, None, None, None, 123))
    observer.observe(path)
    assert observer.first_error == "player_progress_invalid"
    acquisitions = []

    class BrokenReader:
        def read(self, _size):
            raise ctypes.WinError(32) if os.name == "nt" else OSError("read failed")

    @contextmanager
    def acquired(_path):
        acquisitions.append(True)
        yield BrokenReader()

    monkeypatch.setattr(progress_module, "open_progress_snapshot", acquired)
    with pytest.raises(OSError):
        read_progress_bytes(path)
    assert len(acquisitions) == 1


@pytest.mark.skipif(os.name != "nt", reason="Windows replacement retry deadline")
@pytest.mark.parametrize(
    "elapsed,sleeps_expected",
    [([0.0, 0.051], []), ([0.0, 0.045], []), ([0.0, 0.020, 0.051], [0.01])],
)
def test_snapshot_retry_stops_at_elapsed_deadline(tmp_path, monkeypatch, elapsed, sleeps_expected):
    import ctypes
    from contextlib import contextmanager
    from cli.utils import play_scenario_player_progress as progress_module

    clock = iter(elapsed)
    attempts = []
    sleeps = []

    @contextmanager
    def unavailable(_path):
        attempts.append(True)
        if attempts:
            raise ctypes.WinError(32)
        yield None

    monkeypatch.setattr(progress_module, "open_progress_snapshot", unavailable)
    monkeypatch.setattr(progress_module.time, "monotonic", lambda: next(clock))
    monkeypatch.setattr(progress_module.time, "sleep", sleeps.append)
    with pytest.raises(OSError):
        read_progress_bytes(tmp_path / "progress.json")
    assert len(attempts) == 1 and sleeps == sleeps_expected


@pytest.mark.parametrize(
    "key,value",
    [
        ("process_id", True),
        ("process_id", 2**32),
        ("actual_exit_code", float("inf")),
        ("actual_exit_code", 2**32),
        ("process_ended", 1),
        ("forced_termination", 1),
        ("started_unix_ms", -1),
        ("finished_unix_ms", 2**63),
        ("request_sha256", "bad"),
        ("job_id", "f" * 32),
    ],
)
def test_session_rejects_malformed_process_proof_without_claiming_finalization(
    verified_bundle, child, monkeypatch, key, value
):
    build, output, _manifest = verified_bundle
    read = session_module._read_small

    def changed_receipt(path):
        evidence = read(path)
        if path.name == "process.json" and evidence:
            return {**evidence, key: value}
        return evidence

    monkeypatch.setattr(session_module, "_read_small", changed_receipt)
    summary, directory, code = run_player_session(
        PlayerSessionOptions(
            build_directory=build,
            output_directory=output,
            mode="fresh-process",
            iterations=2,
            interval_seconds=0.0,
        )
    )
    assert code == 1 and len(child[1]) == 1
    assert summary["children_started"] == summary["children_finalized"] == 0
    row = json.loads((directory / "outcomes.jsonl").read_bytes())
    assert row["process_id"] is None and row["process_ended"] is False
    assert row["client_error"] == "session_process_evidence_invalid"
    assert row["native_report_available"] is True


def test_process_receipt_preserves_windows_crash_exit_and_rejects_reversed_interval():
    evidence = {
        "schema_version": 1,
        "job_id": "a" * 32,
        "process_id": 123,
        "actual_exit_code": 0xC0000409,
        "process_ended": True,
        "forced_termination": False,
        "started_unix_ms": 100,
        "finished_unix_ms": 101,
        "request_sha256": "b" * 64,
    }
    receipt = session_module.PlayerProcessReceipt.model_validate(evidence)
    assert receipt.outcome_fields()["actual_exit_code"] == 0xC0000409
    with pytest.raises(ValidationError):
        session_module.PlayerProcessReceipt.model_validate({**evidence, "finished_unix_ms": 99})
    with pytest.raises(ValidationError):
        session_module.PlayerProcessReceipt.model_validate({**evidence, "process_ended": False})


@pytest.mark.parametrize("length", [513, 2048])
def test_native_progress_failure_retains_the_native_error_bound(bundle, child, monkeypatch, length):
    from cli.utils import play_scenario_player as player_module
    from cli.utils.play_scenario_reports import write_player_artifacts

    build, output, _manifest = bundle
    child[0][0] = "failed"
    read = player_module._read_json
    message = "Progress receipt I/O failed: " + "x" * (
        length - len("Progress receipt I/O failed: ")
    )
    native_bytes = []

    def native_shaped_failure(path, limit):
        report = read(path, limit)
        if path.name == "run.json":
            report["progress_error"] = message
            encoded = json.dumps(report).encode("utf-8")
            path.write_bytes(encoded)
            native_bytes.append(encoded)
        return report

    monkeypatch.setattr(player_module, "_read_json", native_shaped_failure)
    outcome = run_player(PlayerRunOptions(build, output))
    assert outcome.exit_code == 1 and outcome.report["status"] == "failed"
    assert outcome.client_error == outcome.report["progress_error"] == message
    write_player_artifacts(outcome.report, outcome.directory, outcome.client_error)
    assert (outcome.directory / "run.json").read_bytes() == native_bytes[0]
    assert (outcome.directory / "junit.xml").is_file()


def test_progress_error_exceeding_native_bound_is_rejected():
    report = {
        "job_id": "a" * 32,
        "scenario": {
            "name": "bound",
            "steps": [
                {"name": "Load", "action": "load_scene", "scene": "Assets/Scenes/Fixture.unity"}
            ],
        },
        "status": "failed",
        "execution_environment": "player",
        "finalization_state": "completed",
        "exit_code": 1,
        "repeat_count": 1,
        "timeout_seconds": 300,
        "reproduction": {},
        "runner_resources_released": True,
        "started_unix_ms": 0,
        "finished_unix_ms": 1,
        "progress_error": "x" * 2049,
    }
    with pytest.raises(ValidationError):
        PlayerFinalReport.model_validate(report)


@pytest.mark.parametrize(
    "policy,batches,executed,skipped", [("stop", 1, 2, 4), ("continue", 2, 4, 2)]
)
def test_native_iteration_counts_reconcile_session_journals_and_junit(
    verified_bundle, child, monkeypatch, policy, batches, executed, skipped
):
    # Given two real child-process fixtures with the native partial-iteration ledger shape.
    from cli.utils import play_scenario_player as player_module

    build, output, _manifest = verified_bundle
    child[0][0] = "failed"
    read = player_module._read_json

    def with_native_ledger(path, limit):
        report = read(path, limit)
        if path.name == "run.json":
            start, finish = report["started_unix_ms"], report["finished_unix_ms"]
            report["iteration_results_version"] = 1
            report["iteration_results"] = [
                dict(iteration=1, status="passed", started_unix_ms=start, finished_unix_ms=start),
                dict(iteration=2, status="failed", started_unix_ms=start, finished_unix_ms=finish),
                dict(iteration=3, status="skipped", started_unix_ms=None, finished_unix_ms=finish),
            ]
            path.write_text(json.dumps(report), encoding="utf-8")
        return report

    monkeypatch.setattr(player_module, "_read_json", with_native_ledger)
    # When the real session runner observes native results under the selected failure policy.
    summary, directory, code = run_player_session(
        PlayerSessionOptions(
            build_directory=build,
            output_directory=output,
            iterations=6,
            batch_size=3,
            failure_policy=policy,
            interval_seconds=0,
        )
    )
    # Then aggregate counters and exported evidence agree and unused slots cannot complete the arm.
    counts = summary["iteration_counts"]["shared-batches"]
    assert counts == dict(
        planned=6,
        executed=executed,
        pending=0,
        running=0,
        passed=batches,
        failed=batches,
        timed_out=0,
        cancelled=0,
        skipped=skipped,
        unknown=0,
    )
    assert code == 1 and summary["arms_complete"] == {"shared-batches": False}
    assert summary["completed_iterations"] == {"shared-batches": executed}
    admissions = [
        json.loads(line) for line in (directory / "admissions.jsonl").read_bytes().splitlines()
    ]
    outcomes = [
        json.loads(line) for line in (directory / "outcomes.jsonl").read_bytes().splitlines()
    ]
    assert [row["job_id"] for row in admissions] == [row["job_id"] for row in outcomes]
    assert all(row["iteration_results_source"] == "native" for row in outcomes)
    assert all(row["iteration_counts"]["executed"] == 2 for row in outcomes)
    junit = ElementTree.parse(directory / "junit.xml").getroot()
    properties = {
        row.get("name"): row.get("value") for row in junit.findall("./properties/property")
    }
    assert properties["iteration.shared-batches.executed"] == str(executed)
    assert properties["iteration.shared-batches.skipped"] == str(skipped)
    child_junit = ElementTree.parse(
        directory / outcomes[0]["artifact_directory"] / "junit.xml"
    ).getroot()
    child_properties = {
        row.get("name"): row.get("value")
        for row in child_junit.findall("./testcase/properties/property")
    }
    assert child_properties["iteration.executed"] == "2"
    assert child_properties["iteration.skipped"] == "1"


def test_session_persists_unknown_admission_before_launching_child(
    verified_bundle, child, monkeypatch
):
    # Given a session whose launcher can observe its own on-disk admission boundary.
    from cli.utils import play_scenario_player_session as session_module

    build, output, _manifest = verified_bundle
    launch = session_module.run_player
    snapshots = []

    def observe_before_launch(options):
        directory = options.output_directory.parent
        snapshots.append(json.loads((directory / "session.json").read_bytes()))
        admissions = (directory / "admissions.jsonl").read_bytes().splitlines()
        assert json.loads(admissions[-1])["job_id"] == options.player_job_id
        assert (directory / "session-start.json").is_file()
        return launch(options)

    monkeypatch.setattr(session_module, "run_player", observe_before_launch)
    # When an owned child is admitted and finalized.
    summary, _directory, code = run_player_session(
        PlayerSessionOptions(
            build_directory=build,
            output_directory=output,
            iterations=2,
            batch_size=3,
            interval_seconds=0,
        )
    )
    # Then an abrupt parent stop before finalization leaves unknown, never successful, evidence.
    assert len(snapshots) == 1
    before = snapshots[0]
    assert before["scheduled_iterations"] == {"shared-batches": 2}
    assert before["completed_iterations"] == {"shared-batches": 0}
    assert before["iteration_counts"]["shared-batches"]["unknown"] == 2
    assert before["active_child"]["repeat_count"] == 2
    assert code == 0 and summary["iteration_counts"]["shared-batches"]["passed"] == 2
    assert summary["active_child"] is None


@pytest.mark.parametrize("character", [chr(0xE9), chr(0x1F4A5)])
def test_unicode_failure_preview_keeps_session_journal_bounded(
    verified_bundle, child, monkeypatch, character
):
    from cli.utils import play_scenario_player as player_module

    build, output, _manifest = verified_bundle
    child[0][0] = "failed"
    message = character * 1024
    read = player_module._read_json
    native_bytes = []

    def with_native_failure(path, limit):
        report = read(path, limit)
        if path.name == "run.json":
            report["failure"] = {
                "code": "unexpected_error_log",
                "message": message,
                "stage": "main",
                "iteration": 1,
                "step_index": 0,
            }
            encoded = json.dumps(report, ensure_ascii=False).encode("utf-8")
            path.write_bytes(encoded)
            native_bytes.append(encoded)
        return report

    monkeypatch.setattr(player_module, "_read_json", with_native_failure)
    summary, directory, code = run_player_session(
        PlayerSessionOptions(
            build_directory=build,
            output_directory=output,
            mode="fresh-process",
            iterations=1,
            interval_seconds=0.0,
        )
    )
    assert code == 1 and summary["status"] == "failed"
    assert summary["outcome_counts"] == {"failures": 1, "errors": 0}
    assert summary["children_started"] == summary["children_finalized"] == 1
    encoded = (directory / "outcomes.jsonl").read_bytes()
    assert len(encoded) <= session_module.OUTCOME_LIMIT
    row = json.loads(encoded)
    assert row["failure"]["message"] and message.startswith(row["failure"]["message"])
    assert row["failure"]["message"] != message
    assert row["iteration_counts"] == summary["iteration_counts"]["fresh-process"]
    failure = dict(summary["first_failure"] or {})
    assert row["job_id"] == failure["job_id"]
    assert (directory / row["artifact_directory"] / "run.json").read_bytes() == native_bytes[0]
    junit = ElementTree.parse(directory / "junit.xml").getroot()
    assert junit.attrib["failures"] == "1"


@pytest.mark.parametrize("character", [chr(0xE9), chr(0x1F4A5), '"'])
@pytest.mark.parametrize("policy,children", [("stop", 1), ("continue", 2)])
def test_unicode_progress_error_finalizes_session_and_junit(
    verified_bundle, child, monkeypatch, character, policy, children
):
    from cli.utils import play_scenario_player as player_module

    build, output, _manifest = verified_bundle
    child[0][0] = "failed"
    message = "I/O: " + character * 1024
    assert len(message) == 1029
    read = player_module._read_json
    native_bytes = {}

    def with_progress_error(path, limit):
        report = read(path, limit)
        if path.name == "run.json":
            report["progress_error"] = message
            report["failure"] = {
                "code": "unexpected_error_log",
                "message": message,
                "stage": "main",
                "iteration": 1,
                "step_index": 0,
            }
            encoded = json.dumps(report, ensure_ascii=False).encode("utf-8")
            path.write_bytes(encoded)
            native_bytes[path.parent.name] = encoded
        return report

    monkeypatch.setattr(player_module, "_read_json", with_progress_error)
    summary, directory, code = run_player_session(
        PlayerSessionOptions(
            build_directory=build,
            output_directory=output,
            mode="fresh-process",
            iterations=2,
            failure_policy=policy,
            interval_seconds=0.0,
        )
    )
    assert code == 1 and summary["status"] == "failed"
    assert summary["outcome_counts"] == {"failures": 0, "errors": children}
    assert summary["children_started"] == summary["children_finalized"] == children
    assert summary["active_child"] is None and summary["finished_unix_ms"] is not None
    assert json.loads((directory / "session.json").read_bytes()) == summary
    assert len(child[1]) == children and all(process.poll() == 1 for process in child[1])
    lines = (directory / "outcomes.jsonl").read_bytes().splitlines(keepends=True)
    assert len(lines) == summary["outcomes_recorded"] == children
    rows = [json.loads(line) for line in lines]
    for line, row in zip(lines, rows):
        assert len(line) <= session_module.OUTCOME_LIMIT
        assert row["client_error"] and message.startswith(row["client_error"])
        assert len(json.dumps(row["client_error"], ensure_ascii=True).encode("utf-8")) <= 512
        assert row["exit_code"] == row["actual_exit_code"] == 1 and row["process_ended"]
        assert row["native_report_available"]
        native = native_bytes[row["job_id"]]
        assert (directory / row["artifact_directory"] / "run.json").read_bytes() == native
        assert sha256(native).hexdigest() == row["native_report_sha256"]
        assert json.loads(native)["progress_error"] == message
        ElementTree.parse(directory / row["artifact_directory"] / "junit.xml")
    assert summary["first_failure"] == rows[0]
    assert summary["last_outcomes"] == rows
    junit = ElementTree.parse(directory / "junit.xml").getroot()
    # These legacy failed reports contain no iteration starts, so completion stays unknown.
    assert summary["arms_complete"]["fresh-process"] is False
    assert junit.attrib["errors"] == str(children + 1)
    assert len(junit.findall("testcase/error[@type='player_child_error']")) == children
    assert len(junit.findall("testcase/error[@type='session_incomplete']")) == 1


def test_session_junit_filters_xml_controls_without_changing_native_error(
    verified_bundle, child, monkeypatch
):
    from cli.utils import play_scenario_player as player_module

    build, output, _manifest = verified_bundle
    child[0][0] = "failed"
    expected = 'I/O <failed> & "quoted"\t\n\U0001f4a5 remains'
    message = "\x00\x01\x08\x0b\x0c\x1f\ufffe\uffff" + expected
    read = player_module._read_json
    native_bytes = []

    def with_progress_error(path, limit):
        report = read(path, limit)
        if path.name == "run.json":
            report["progress_error"] = message
            encoded = json.dumps(report, ensure_ascii=True).encode("utf-8")
            path.write_bytes(encoded)
            native_bytes.append(encoded)
        return report

    monkeypatch.setattr(player_module, "_read_json", with_progress_error)
    result = CliRunner().invoke(
        cli,
        [
            "--format",
            "json",
            "play-scenario",
            "player-session",
            str(build),
            "--output-dir",
            str(output),
            "--mode",
            "fresh-process",
            "--iterations",
            "1",
            "--interval-seconds",
            "0",
        ],
    )
    assert result.exit_code == 1, result.output
    summary = json.loads(result.output)["data"]
    assert summary["status"] == "failed"
    assert summary["children_started"] == summary["children_finalized"] == 1
    directory = output / summary["session_id"]
    row = json.loads((directory / "outcomes.jsonl").read_bytes())
    assert row["client_error"] == summary["first_failure"]["client_error"] == message
    native = directory / row["artifact_directory"] / "run.json"
    assert native.read_bytes() == native_bytes[0]
    assert sha256(native_bytes[0]).hexdigest() == row["native_report_sha256"]
    ElementTree.parse(native.with_name("junit.xml"))
    junit = ElementTree.parse(directory / "junit.xml").getroot()
    assert junit.find("testcase/error[@type='player_child_error']").text == expected
    assert junit.attrib["errors"] == "2"
    assert len(child[1]) == 1 and child[1][0].poll() == 1


def test_replay_manifest_and_native_report_keep_separate_bounds(verified_bundle):
    from cli.utils.play_scenario_replay import Build
    from cli.utils.play_scenario_player import REPORT_LIMIT, _read_json, PlayerLaunchError

    build, _, manifest = verified_bundle
    path = build / "scenario-bundle.json"
    path.write_bytes(path.read_bytes().ljust(REPORT_LIMIT + 1, b" "))
    assert Build.read(build).manifest.build_id == manifest["build_id"]
    with pytest.raises(PlayerLaunchError):
        _read_json(path, REPORT_LIMIT)


def test_ambiguous_heartbeat_cannot_prove_progress(verified_bundle, child, tmp_path):
    program = tmp_path / "child.py"
    program.write_text(
        program.read_text().replace(
            "json.dumps(progress)", """('{"main_loop_sequence":0,' + json.dumps(progress)[1:])"""
        )
    )
    build, output, _ = verified_bundle
    outcome = run_player(PlayerRunOptions(build, output))
    assert outcome.exit_code != 0 and not outcome.diagnostics["heartbeat_observed"]


@pytest.mark.parametrize("kind", ["owned", "foreign", "nonempty"])
def test_session_accepts_only_the_current_empty_fallback_marker(tmp_path, kind):
    from collections import deque
    from cli.utils.play_scenario_player import PlayerLaunchError
    from cli.utils.play_scenario_player_session import _retain

    kept = deque()
    child = tmp_path / ("a" * 32)
    newer = tmp_path / ("b" * 32)
    for folder in (child, newer):
        folder.mkdir()
        (folder / "process.json").write_text('{"process_ended":true}', encoding="utf-8")
    name = "c" * 32 if kind == "foreign" else child.name
    (child / ("cancel." + name)).write_bytes(b"x" if kind == "nonempty" else b"")
    if kind != "owned":
        with pytest.raises(PlayerLaunchError):
            _retain(child, kept, None, 1)
        assert child.exists() and not kept
        return
    _retain(child, kept, None, 1)
    _retain(newer, kept, None, 1)
    assert list(kept) == [newer] and not child.exists()


def test_startup_does_not_consume_a_verified_players_scenario_clock(verified_bundle, child):
    build, output, _ = verified_bundle
    child[0][0] = "slow-start"
    outcome = run_player(PlayerRunOptions(build, output, timeout_seconds=1, cleanup_wait_seconds=1))
    assert outcome.exit_code == 0
    assert not outcome.diagnostics["cancellation_sent"]


@pytest.mark.parametrize(
    "mode,error", [("no-start", "player_startup_timeout"), ("hang", "player_progress_stalled")]
)
def test_missing_or_stalled_progress_caps_even_long_cleanup(
    verified_bundle, child, monkeypatch, mode, error
):
    from cli.utils import play_scenario_player as player

    build, output, _ = verified_bundle
    child[0][0] = mode
    monkeypatch.setattr(player, "STARTUP_SECONDS", 1)
    monkeypatch.setattr(player, "NO_PROGRESS_SECONDS", 0.4)
    monkeypatch.setattr(player, "STOP_GRACE_SECONDS", 0.1)
    with pytest.raises(PlayerLaunchError) as failure:
        run_player(PlayerRunOptions(build, output, timeout_seconds=15, cleanup_wait_seconds=10))
    assert failure.value.directory is not None
    assert child[1][0].poll() is not None
    files = list(failure.value.directory.glob("*.json"))
    assert any(error in path.read_text(encoding="utf8") for path in files)


def test_natural_exit_during_progress_read_preserves_caller_deadline(
    verified_bundle, child, monkeypatch
):
    import time
    from types import SimpleNamespace
    from cli.utils import play_scenario_player as player

    build, output, _ = verified_bundle
    started = time.monotonic()
    now = [started]
    monkeypatch.setattr(
        player, "time", SimpleNamespace(monotonic=lambda: now[0], time=time.time, sleep=time.sleep)
    )
    original = ProgressObserver.observe

    def finish(observer, path):
        if child[1]:
            child[1][0].wait(timeout=10)
            now[0] = started + 20
        original(observer, path)

    monkeypatch.setattr(ProgressObserver, "observe", finish)
    outcome = run_player(PlayerRunOptions(build, output, deadline_monotonic=started + 15))
    assert outcome.diagnostics["caller_deadline_reached"]
    assert not outcome.diagnostics["cancellation_sent"]
    assert outcome.report["status"] == "succeeded" and outcome.exit_code == 1

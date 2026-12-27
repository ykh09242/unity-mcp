"""Focused regression coverage for maintained same-PID Player evidence checks."""

from hashlib import sha256
import json
from pathlib import Path
import sys

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from player_e2e_artifacts import write_json
from player_e2e_soak import CASES, check_soak_case, soak_command


@pytest.mark.parametrize("case", CASES)
def test_commands_keep_one_native_repeat_and_explicit_soak_options(tmp_path, case):
    command, mode = soak_command(case, tmp_path / "build", tmp_path / "case", "trusted")
    assert "--repeat-count" not in command
    assert command[command.index("--iterations") + 1] == str(CASES[case][0])
    assert command[command.index("--failure-policy") + 1] == CASES[case][2]
    assert command[command.index("--retain-reports") + 1] == "3"
    assert mode == CASES[case][1]


def test_unlabeled_build_keeps_expected_revision_absent(tmp_path):
    command, _ = soak_command("soak-unlabeled", tmp_path / "build", tmp_path / "case", None)
    assert "--expected-build-revision" not in command
    assert None not in command


@pytest.fixture
def complete(tmp_path):
    case = tmp_path / "case"
    root = case / "cli-output" / ("a" * 32)
    root.mkdir(parents=True)
    bundle = {
        "build_id": "b" * 32,
        "payload_hash": "c" * 64,
        "definition_hash": "d" * 64,
        "build_source_revision": "trusted",
    }
    identity = {**bundle, "job_id": "a" * 32}
    request = {
        **identity,
        "repeat_count": 1,
        "soak": {
            "iterations": 100,
            "max_runtime_seconds": 600,
            "failure_policy": "stop",
            "retain_reports": 3,
        },
    }
    write_json(root / "request.json", request)
    process = {
        "job_id": identity["job_id"],
        "process_id": 123,
        "started_unix_ms": 100,
        "finished_unix_ms": 900,
        "actual_exit_code": 0,
        "process_ended": True,
        "forced_termination": False,
    }
    write_json(root / "process.json", process)
    write_json(
        root / "client-soak.json",
        {
            "job_id": identity["job_id"],
            "status": "succeeded",
            "evidence_state": "complete",
            "client_error": None,
        },
    )
    write_json(root / "diagnostics.json", {"cleanup_state": "native_finalized"})
    rows = [
        {
            **identity,
            "iteration": i,
            "process_id": 123,
            "status": "succeeded",
            "runner_resources_released": True,
        }
        for i in range(1, 101)
    ]
    payload = b"".join(json.dumps(row).encode() + b"\n" for row in rows)
    (root / "iterations.jsonl").write_bytes(payload)
    retained = ["iteration-0098.json", "iteration-0099.json", "iteration-0100.json"]
    for filename in retained:
        write_json(root / filename, {})
    summary = {
        "status": "succeeded",
        "journal_complete": True,
        "finalization_state": "completed",
        "journal_rows": 100,
        "journal_bytes": len(payload),
        "journal_sha256": sha256(payload).hexdigest(),
        "retained_report_files": retained,
        "process_id": 123,
    }
    write_json(root / "soak.json", summary)
    write_json(
        root / "run.json",
        {
            "soak": summary,
            "repeat_count": 1,
            "status": "succeeded",
            "started_unix_ms": 800,
            "finished_unix_ms": 900,
            "iteration_results_version": 1,
            "iteration_results": [
                {
                    "iteration": 1,
                    "status": "passed",
                    "started_unix_ms": 800,
                    "finished_unix_ms": 900,
                }
            ],
        },
    )
    (root / "junit.xml").write_text(
        '<testsuite tests="100">' + "<testcase />" * 100 + "</testsuite>", encoding="utf-8"
    )
    invocation = {
        "forced_termination": False,
        "actual_exit_code": 0,
        "started_unix_ms": 50,
        "finished_unix_ms": 1000,
        "progress_observations": [
            {
                **identity,
                "schema_version": 1,
                "process_id": 123,
                "sequence": i,
                "elapsed_ms": i,
                "main_loop_sequence": i,
                "iteration": i,
                "heartbeat_unix_ms": 800 + i,
                "phase": "running",
                "stage": "main",
                "step_index": 0,
                "status": "running",
            }
            for i in range(1, 101)
        ],
    }
    write_json(
        root / "progress.json",
        {**invocation["progress_observations"][-1], "heartbeat_unix_ms": 900},
    )
    return case, root, bundle, invocation


def test_hundred_same_pid_rows_are_admitted(complete):
    case, _, bundle, invocation = complete
    check_soak_case(case, bundle, invocation, "soak-100")


@pytest.mark.parametrize(
    "filename,change",
    [
        ("progress.json", {"iteration": True}),
        ("progress.json", {"heartbeat_unix_ms": 899}),
        ("progress.json", {"job_id": "e" * 32}),
        ("run.json", {"reproduction": {"replay_seed": 9, "start_delay_frames": 0}}),
        ("iteration-0098.json", {"started_unix_ms": 101, "finished_unix_ms": 901}),
    ],
)
def test_saved_soak_checks_final_snapshot_and_each_retained_report(complete, filename, change):
    case, root, bundle, invocation = complete
    check_soak_case(case, bundle, invocation, "soak-100")
    path = root / filename
    path.write_text(json.dumps({**json.loads(path.read_bytes()), **change}))
    with pytest.raises(ValueError):
        check_soak_case(case, bundle, invocation, "soak-100")


@pytest.mark.parametrize("filename", ["process.json", "diagnostics.json"])
def test_soak_external_samples_must_match_shared_publications(complete, filename):
    from cli.utils.play_scenario_player_progress import parse_progress

    case, root, bundle, invocation = complete
    path = root / filename
    record = json.loads(path.read_bytes())
    external = invocation["progress_observations"]
    # Neither stream retains every sequence. Only the earlier shared update conflicts.
    sample = external[49]
    if filename == "process.json":
        record["progress_observations"] = [
            parse_progress(row, 100).sample() for row in (sample, external[89])
        ]
    else:
        record["last_progress"] = sample
    path.write_text(json.dumps(record))
    invocation["progress_observations"] = [sample.copy(), external[-1]]
    check_soak_case(case, bundle, invocation, "soak-100")
    invocation["progress_observations"][0]["step_index"] = 1
    with pytest.raises(ValueError, match="publication"):
        check_soak_case(case, bundle, invocation, "soak-100")
    # Independent streams can have legal gaps, but their union must be monotone.
    invocation["progress_observations"] = [external[19].copy(), external[-1]]
    check_soak_case(case, bundle, invocation, "soak-100")
    invocation["progress_observations"][0]["heartbeat_unix_ms"] = 851
    with pytest.raises(ValueError, match="publication.*regressed"):
        check_soak_case(case, bundle, invocation, "soak-100")


@pytest.mark.parametrize("filename", ["process.json", "diagnostics.json"])
def test_soak_checks_native_progress_lifetime(complete, filename):
    from cli.utils.play_scenario_player_progress import parse_progress

    case, root, bundle, invocation = complete
    path = root / filename
    record = json.loads(path.read_bytes())

    def heartbeat(timestamp):
        sample = {**invocation["progress_observations"][-1], "heartbeat_unix_ms": timestamp}
        if filename == "process.json":
            record["progress_observations"] = [parse_progress(sample, 100).sample()]
        else:
            record["last_progress"] = sample
        path.write_text(json.dumps(record))

    heartbeat(900)
    check_soak_case(case, bundle, invocation, "soak-100")
    heartbeat(901)
    with pytest.raises(ValueError, match="process lifetime"):
        check_soak_case(case, bundle, invocation, "soak-100")


@pytest.mark.parametrize("name", ["soak-initial-io", "soak-mid-io", "soak-final-io"])
def test_soak_io_failure_checks_available_progress(complete, name):
    case, root, bundle, invocation = complete
    count, _, policy, runtime = CASES[name]

    def update(filename, **fields):
        path = root / filename
        path.write_text(json.dumps({**json.loads(path.read_bytes()), **fields}))

    update(
        "request.json",
        soak=dict(
            iterations=count, max_runtime_seconds=runtime, failure_policy=policy, retain_reports=3
        ),
    )
    update("process.json", actual_exit_code=2)
    update("client-soak.json", status="incomplete", evidence_state="incomplete", client_error="io")
    invocation.update(
        actual_exit_code=1, progress_observations=invocation["progress_observations"][:1]
    )
    (case / "process.log").write_text('{"success": false}')
    (root / "junit.xml").write_text(
        f'<testsuite tests="{count}"><testcase><error/></testcase>'
        + "<testcase />" * (count - 1)
        + "</testsuite>"
    )
    sample = invocation["progress_observations"][0]
    (root / "progress.json").write_text(json.dumps(sample))
    update("diagnostics.json", last_progress=sample)
    if name == "soak-initial-io":
        (root / "soak.json.tmp").mkdir()
        (root / "soak.json").unlink()
        update(
            "run.json",
            status="failed",
            exit_code=2,
            runner_resources_released=True,
            finalization_state="completed",
            error="soak.json.tmp",
            iteration_results=[dict(status="skipped", started_unix_ms=None)],
        )
        (root / "progress.json").unlink()
        update("diagnostics.json", last_progress=None)
        invocation["progress_observations"] = []
    elif name == "soak-mid-io":
        (root / "iteration-0013.json.tmp").mkdir()
        (root / "iterations.jsonl").write_bytes(b"{}\n" * 12)
    else:
        (root / "run.json.tmp").mkdir()
        (root / "run.json").unlink()
        update("soak.json", journal_rows=3)
    check_soak_case(case, bundle, invocation, name)
    update("diagnostics.json", last_progress={**sample, "heartbeat_unix_ms": 901})
    with pytest.raises(ValueError, match="process lifetime"):
        check_soak_case(case, bundle, invocation, name)


@pytest.mark.parametrize("filename", ["run.json", "iteration-0098.json"])
@pytest.mark.parametrize(
    "fault",
    [
        {"persistence_error": "save failed"},
        {"status": "succeeded", "steps": [{"status": "failed"}]},
    ],
)
def test_soak_rechecks_publication_of_retained_reports(complete, filename, fault):
    case, root, bundle, invocation = complete
    report = json.loads((root / filename).read_bytes())
    (root / filename).write_text(json.dumps({**report, **fault}))
    with pytest.raises(ValueError):
        check_soak_case(case, bundle, invocation, "soak-100")


@pytest.mark.parametrize(
    "fault", ["pid", "reorder", "hash", "unfinished", "retention", "native_exit", "junit"]
)
def test_positive_soak_rejects_inconsistent_underlying_evidence(complete, fault):
    case, root, bundle, invocation = complete
    if fault in {"pid", "reorder"}:
        payload = (root / "iterations.jsonl").read_bytes()
        payload = (
            payload.replace(b'"process_id": 123', b'"process_id": 456', 1)
            if fault == "pid"
            else payload.replace(b'"iteration": 1,', b'"iteration": 2,', 1)
        )
        (root / "iterations.jsonl").write_bytes(payload)
        summary = json.loads((root / "soak.json").read_text())
        summary["journal_sha256"] = sha256(payload).hexdigest()
        (root / "soak.json").write_text(json.dumps(summary), encoding="utf-8")
        report = json.loads((root / "run.json").read_text())
        report["soak"] = summary
        (root / "run.json").write_text(json.dumps(report), encoding="utf-8")
    elif fault in {"hash", "unfinished"}:
        summary = json.loads((root / "soak.json").read_text())
        summary["journal_sha256" if fault == "hash" else "journal_complete"] = (
            "0" * 64 if fault == "hash" else False
        )
        (root / "soak.json").write_text(json.dumps(summary), encoding="utf-8")
        report = json.loads((root / "run.json").read_text())
        report["soak"] = summary
        (root / "run.json").write_text(json.dumps(report), encoding="utf-8")
    elif fault == "retention":
        write_json(root / "iteration-0001.json", {})
    elif fault == "native_exit":
        native = json.loads((root / "process.json").read_text())
        native["actual_exit_code"] = 1
        (root / "process.json").write_text(json.dumps(native), encoding="utf-8")
    else:
        (root / "junit.xml").write_text('<testsuite tests="100"><testcase /></testsuite>')
    with pytest.raises(ValueError):
        check_soak_case(case, bundle, invocation, "soak-100")

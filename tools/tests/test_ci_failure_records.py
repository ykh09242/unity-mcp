"""Retain failure reasons from substituted CI inputs without contacting external services."""

from hashlib import sha256
import io
import json
from pathlib import Path
import subprocess
import sys
from types import SimpleNamespace
from unittest.mock import Mock
from xml.etree import ElementTree
import zipfile
import zlib

import pytest
import yaml

TOOLS = Path(__file__).resolve().parents[1]


@pytest.fixture(autouse=True)
def tools_path(monkeypatch):
    monkeypatch.syspath_prepend(str(TOOLS))


def read(path):
    return json.loads(path.read_text(encoding="utf-8"))


@pytest.mark.parametrize("mode", ["xml", "json", "timeout"])
def test_observations_on_incomplete_replay_or_junit(tmp_path, monkeypatch, mode):
    import collect_change_review_evidence as collector

    monkeypatch.chdir(TOOLS.parent)
    monkeypatch.setattr(sys, "argv", ["collect", str(tmp_path), "fixture-cli"])
    summary = tmp_path / "summary"
    monkeypatch.setenv("GITHUB_STEP_SUMMARY", str(summary))
    (tmp_path / "candidate-sha.txt").write_text("a" * 40)
    (tmp_path / "pytest-junit.xml").write_text("<incomplete")
    (tmp_path / "historical-replay.json").write_text("{" if mode == "json" else "{}")
    error = subprocess.TimeoutExpired("replay", 45) if mode == "timeout" else None
    monkeypatch.setattr(collector.subprocess, "run", Mock(side_effect=error))
    assert collector.main() == 1
    report = read(tmp_path / "observations.json")
    expected = {"xml": "ParseError", "json": "JSONDecodeError", "timeout": "TimeoutExpired"}[mode]
    assert report["state"] == "failed" and expected in report["reason"]
    assert expected in summary.read_text()


def test_nl_summary_reports_invalid_xml(tmp_path, monkeypatch):
    workflow = (TOOLS.parent / ".github/workflows/claude-nl-suite.yml").read_text(encoding="utf-8")
    step = next(
        step
        for job in yaml.safe_load(workflow)["jobs"].values()
        for step in job.get("steps", [])
        if step.get("name") == "Build markdown summary from JUnit"
    )
    body = step["run"].split("\n", 1)[1].split("\nPY\n", 1)[0]
    source, output = tmp_path / "junit", tmp_path / "summary"
    monkeypatch.setenv("JUNIT_OUT", str(source))
    monkeypatch.setenv("MD_OUT", str(output))
    source.write_text("<testsuite>")
    with pytest.raises(SystemExit) as failed:
        exec(compile(body, "nl-summary", "exec"), {})
    assert failed.value.code == 1 and "ParseError" in output.read_text(encoding="utf-8")
    source.write_text('<testsuite><testcase name="NL-0"/></testsuite>')
    exec(compile(body, "nl-summary", "exec"), {})
    assert "1 passed" in output.read_text(encoding="utf-8")
    assert "s.sendall(" not in workflow


@pytest.mark.parametrize(
    "error",
    [
        AssertionError("not ready"),
        pytest.fail.Exception("fixture failed"),
        ExceptionGroup("outer", [ExceptionGroup("inner", [TimeoutError("case deadline")])]),
    ],
)
def test_interop_tracks_case_and_nested_error(tmp_path, monkeypatch, error):
    import check_codex_interop as interop

    async def fail(*args, **kwargs):
        raise error

    def run(command, **kwargs):
        output = "a" * 40 if command[0] == "git" else f"codex-cli {interop.PINNED_CODEX_VERSION}"
        return SimpleNamespace(stdout=output)

    monkeypatch.setattr(interop.subprocess, "run", run)
    monkeypatch.setattr(interop, "run_case", fail)
    with pytest.raises(type(error)):
        interop.main(["--output", str(tmp_path), "--codex", "fixture"])
    receipt = read(tmp_path / "report.json")
    assert receipt["case"] == "legacy-stdio" and receipt["status"] == "failed"
    assert (
        "TimeoutError: case deadline" if isinstance(error, ExceptionGroup) else str(error)
    ) in receipt["error"]


def test_comparison_retains_archive_error(tmp_path, monkeypatch):
    import check_published_upm_tag as tags

    monkeypatch.chdir(tmp_path)
    monkeypatch.setattr(sys, "argv", ["tags", "--compare-current"])
    for key, value in {
        "GITHUB_EVENT_PATH": "event.json",
        "GITHUB_EVENT_NAME": "workflow_dispatch",
        "GITHUB_REF": "refs/heads/beta",
        "RUNNER_TEMP": str(tmp_path),
    }.items():
        monkeypatch.setenv(key, value)
    Path("event.json").write_text(
        json.dumps({"repository": {"full_name": tags.REPOSITORY}, "inputs": {"tag": "sample"}})
    )
    Path("current-upm-release.json").write_text('{"tag_name":"sample"}')
    proof = Path("current-archives.json")
    proof.write_text('{"original":true}')
    monkeypatch.setattr(
        tags, "compare_publication_receipt", Mock(side_effect=zlib.error("bad stream"))
    )
    with pytest.raises(SystemExit):
        tags.main()
    assert read(proof) == {
        "original": True,
        "publication_comparison": {"status": "failed", "reason": "bad stream"},
    }


def test_player_records_xml_failure_and_runs_following_case(tmp_path, monkeypatch):
    import run_play_scenario_player_e2e as player

    profile = player.get_profile("quick")
    calls = []

    def run_case(args, case, *rest):
        calls.append(case)
        if len(calls) == 1:
            raise ElementTree.ParseError("incomplete XML")

    monkeypatch.setattr(player, "run_case", run_case)
    assert not player.run_profile(
        SimpleNamespace(output=tmp_path, session_id="test"), profile, {}, ()
    )
    assert calls == list(profile.cases)
    assert read(tmp_path / "results.json")["failures"] == [
        {"case": calls[0], "error": "incomplete XML"}
    ]


def test_order_records_timeout(tmp_path, monkeypatch):
    import run_test_order as order

    output = tmp_path / "evidence"
    monkeypatch.setattr(
        sys,
        "argv",
        [
            "order",
            "--a",
            "one",
            "--b",
            "two",
            "--output",
            str(output),
            "--prepared",
            str(tmp_path / "prepared"),
            "--editor",
            str(tmp_path / "editor"),
        ],
    )
    monkeypatch.setattr(order, "baseline", lambda _: {})
    monkeypatch.setattr(order, "digest", lambda _: "a" * 64)
    monkeypatch.setattr(order, "run_cell", Mock(side_effect=subprocess.TimeoutExpired("order", 10)))
    assert order.main() == 2
    cells = read(output / "order-report.json")["cells"]
    assert len(cells) == len(order.ORDERS) * 2 and all(
        "timed out" in cell["unavailable"] for cell in cells
    )


def test_fork_validation_records_timeout(tmp_path, monkeypatch):
    import fork_compatibility as compat

    path = tmp_path / "validation.json"
    monkeypatch.setattr(
        sys, "argv", ["fork", "--base", "a", "--head", "b", "--output", str(path), "--run-checks"]
    )
    monkeypatch.setattr(compat, "load_inventory", lambda: {})
    monkeypatch.setattr(compat, "inspect_range", lambda *a, **kw: {"validation": {"checks": []}})
    monkeypatch.setattr(
        compat, "run_checks", Mock(side_effect=subprocess.TimeoutExpired("fixture", 10))
    )
    assert compat.main() == 1
    result = read(path)["validation"]
    assert result["status"] == "failed" and "timed out" in result["reason"]


def timing_archive(payload):
    stream = io.BytesIO()
    with zipfile.ZipFile(stream, "w", compression=zipfile.ZIP_DEFLATED) as archive:
        archive.writestr("timings.json", json.dumps(payload))
    return stream.getvalue()


def test_deflate_damage_is_local_to_one_history_archive(tmp_path, monkeypatch):
    import prospective_github as prospective
    from tools import ci_test_performance as timing

    xml = tmp_path / "junit.xml"
    xml.write_text(
        '<testsuites><testsuite time="2" failures="0" errors="0"><testcase classname="test" name="one" time="1"/></testsuite></testsuites>'
    )
    sample = timing.snapshot(
        xml, python="3.15", suite="tools", runner="Linux-X64", workers=0, coverage=False
    )
    valid = timing_archive({"schema": timing.SCHEMA, "snapshots": [sample]})
    bad = bytearray(valid)
    bad[30 + len("timings.json")] |= 6
    archives = {7: bytes(bad), 8: valid}
    current = {
        "id": 9,
        "workflow_id": 2,
        "head_branch": "beta",
        "event": "push",
        "conclusion": "success",
    }

    def api(endpoint):
        if endpoint.endswith("/runs/9"):
            return json.dumps(current).encode()
        if "/workflows/" in endpoint:
            return json.dumps(
                {"workflow_runs": [{**current, "id": index} for index in archives]}
            ).encode()
        if "/artifacts?" in endpoint:
            return json.dumps(
                {
                    "artifacts": [
                        {
                            "id": int(endpoint.split("/")[-2]),
                            "name": timing.ARTIFACT,
                            "expired": False,
                            "size_in_bytes": len(valid),
                        }
                    ]
                }
            ).encode()
        return archives[int(endpoint.split("/")[-2])]

    monkeypatch.setattr(timing, "github_api", api)
    monkeypatch.setattr(timing, "github_jobs", Mock(side_effect=ValueError("no jobs")))
    monkeypatch.delenv("GITHUB_STEP_SUMMARY", raising=False)
    history, notes = timing.github_history("o/r", 9)
    assert history == [[sample]] and "run 7" in notes[0]
    source, output = tmp_path / "current", tmp_path / "result"
    source.mkdir()
    (source / "sample.json").write_text(json.dumps(sample))
    assert (
        timing.main(
            [
                "report",
                "--current",
                str(source),
                "--repository",
                "o/r",
                "--run-id",
                "9",
                "--output",
                str(output),
            ]
        )
        == 0
    )
    assert "run 7" in (output / "report.md").read_text(encoding="utf-8")
    assert timing.read_bundle((output / "timings.json").read_bytes()) == [sample]
    monkeypatch.setattr(prospective.subprocess, "check_output", lambda args: api(args[-1]))
    catalog = {
        key: {
            "name": "timing",
            "expired": False,
            "size_in_bytes": len(data),
            "workflow_run": current,
            "digest": "sha256:" + sha256(data).hexdigest(),
        }
        for key, data in archives.items()
    }
    with pytest.raises(ValueError, match="Invalid archive") as caught:
        prospective.load_artifact("o/r", current, catalog, 7, "timing", "timings.json")
    assert isinstance(caught.value.__cause__, zlib.error)
    assert prospective.load_artifact("o/r", current, catalog, 8, "timing", "timings.json")[
        "snapshots"
    ] == [sample]

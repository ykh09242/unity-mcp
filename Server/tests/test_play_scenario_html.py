"""Portable report behavior, including untrusted saved evidence."""

import json
from pathlib import Path

import pytest
from click.testing import CliRunner

from cli.utils.play_scenario_html import HtmlReportError, export_html, render_html


def report() -> dict:
    return {
        "job_id": "run-1",
        "status": "failed",
        "scenario": {"name": "menu-start"},
        "started_unix_ms": 1000,
        "finished_unix_ms": 1500,
        "error": "Button unavailable",
        "reproduction": {"definition_hash": "a" * 64, "source_revision": "abc123"},
        "steps": [
            {
                "stage": "main",
                "iteration": 1,
                "step_index": 0,
                "name": "Start",
                "status": "failed",
                "detail": "Button unavailable",
                "started_unix_ms": 1100,
                "finished_unix_ms": 1400,
                "performance": {"duration_ms": 300, "passed": False, "error": "Limit"},
            }
        ],
        "logs": [{"type": "Error", "message": "Button unavailable"}],
        "metrics": [
            {"iteration": 1, "managed_bytes": 100},
            {"iteration": 2, "managed_bytes": None},
            {"iteration": 3, "managed_bytes": 200},
        ],
    }


@pytest.mark.parametrize("field", ["job_id", "status", "name", "definition_hash"])
def test_suite_exports_reject_contradictory_embedded_child(tmp_path, field):
    from cli.utils.play_scenario_reports import write_suite_artifacts

    child = report()
    case = {
        "name": "menu-start",
        "status": "failed",
        "job_id": "run-1",
        "definition_hash": "a" * 64,
        "report": child,
    }
    case[field] = "b" * 64 if field == "definition_hash" else "different"
    suite = {"suite": {"name": "smoke"}, "scenarios": [case]}
    with pytest.raises(ValueError, match="embedded child"):
        write_suite_artifacts(suite, tmp_path)
    with pytest.raises(HtmlReportError, match="embedded child"):
        render_html(suite)
    assert list(tmp_path.iterdir()) == []


def test_html_preserves_failure_steps_logs_and_measurement_gaps():
    # Given a failed saved execution with a missing measurement.
    raw = report()
    # When it is rendered without a running Unity instance.
    html = render_html(raw)
    # Then the actual outcome and measurements remain inspectable.
    assert "menu-start" in html and "Button unavailable" in html
    assert "abc123" in html and "Performance" in html
    assert "Missing samples break the curve" in html
    assert 'data-samples="2"' in html
    assert "<script" not in html


def test_html_escapes_source_text_and_does_not_interpret_external_attachments():
    # Given markup and an external screenshot reference in untrusted evidence.
    raw = report()
    raw["error"] = '<script>alert("bad")</script>'
    raw["steps"][0]["screenshot"] = {
        "status": "captured",
        "path": "https://example.invalid/secret.png",
    }
    # When a report is rendered.
    html = render_html(raw)
    # Then source text stays text and no network image can be loaded.
    assert "&lt;script&gt;" in html
    assert 'src="https:' not in html and 'href="https:' not in html
    assert "Image unavailable" in html


def test_export_is_exclusive_and_keeps_source_bytes(tmp_path: Path):
    # Given explicit source and output paths.
    source = tmp_path / "run.json"
    payload = json.dumps(report()).encode()
    source.write_bytes(payload)
    output = tmp_path / "report.html"
    # When the source is exported.
    result = export_html(source, output)
    # Then only the requested new file is created, and reruns cannot overwrite it.
    assert result["output"] == str(output)
    assert output.read_text(encoding="utf-8").startswith("<!doctype html>")
    assert source.read_bytes() == payload
    with pytest.raises(HtmlReportError, match="exist"):
        export_html(source, output)


@pytest.mark.parametrize(
    "payload",
    [
        '{"status":"failed","status":"succeeded"}',
        '{"value":NaN}',
        "{}",
        '{"scenario":{"name":"menu"},"status":"succeeded","unknown_extra":1e400}',
        '{"scenario":{"name":"menu"},"status":"succeeded","unknown_extra":[{"value":-1e400}]}',
    ],
)
def test_invalid_saved_input_never_creates_a_report(tmp_path: Path, payload: str):
    # Given malformed or unsupported evidence.
    source = tmp_path / "bad.json"
    source.write_text(payload, encoding="utf-8")
    output = tmp_path / "report.html"
    # When it is exported, then it is rejected before output creation.
    with pytest.raises(HtmlReportError):
        export_html(source, output)
    assert not output.exists()


def test_suite_preserves_parent_infrastructure_failure():
    # Given a passed child and a failed final export.
    raw = {
        "suite": {"name": "smoke"},
        "status": "failed",
        "client_error": "Export failed",
        "scenarios": [
            {
                "name": "menu-start",
                "status": "succeeded",
                "report": {**report(), "status": "succeeded"},
            }
        ],
    }
    # When rendering the suite.
    html = render_html(raw)
    # Then the parent failure is visible independently of its children.
    assert "Export failed" in html
    assert "smoke" in html and "menu" in html


def test_cli_exports_report_with_separately_labeled_analysis(tmp_path: Path):
    # Given a registered real CLI command and an explicit supplementary result.
    from cli.commands.play_scenario_reporting import register_reporting_commands
    import click

    group = click.Group()
    register_reporting_commands(group)
    source = tmp_path / "run.json"
    source.write_text(json.dumps(report()), encoding="utf-8")
    analysis = tmp_path / "analysis.json"
    analysis.write_text('{"status":"analyzed","intermittent":true}', encoding="utf-8")
    output = tmp_path / "report.html"
    # When invoking the user-facing command.
    result = CliRunner().invoke(
        group, ["export-html", str(source), "--output", str(output), "--analysis", str(analysis)]
    )
    # Then the supplementary verdict does not replace the execution outcome.
    assert result.exit_code == 0, result.output
    html = output.read_text(encoding="utf-8")
    assert "Attached failure analysis" in html and "analyzed" in html


def test_verified_local_png_is_embedded_and_tampering_is_visible(tmp_path: Path):
    # Given a saved checkpoint with an exact fingerprint and dimensions.
    from hashlib import sha256
    from PIL import Image

    image = tmp_path / "checkpoint.png"
    Image.new("RGBA", (8, 4), "red").save(image)
    raw = report()
    raw["steps"][0]["screenshot"] = {
        "name": "menu",
        "status": "captured",
        "path": image.name,
        "sha256": sha256(image.read_bytes()).hexdigest(),
        "width": 8,
        "height": 4,
    }
    # When rendering the verified checkpoint.
    html = render_html(raw, artifact_root=tmp_path)
    # Then it remains portable without external file links.
    assert "data:image/png;base64," in html
    assert 'width="8" height="4"' in html
    # When bytes change after capture, the old fingerprint cannot admit the image.
    Image.new("RGBA", (8, 4), "blue").save(image)
    changed = render_html(raw, artifact_root=tmp_path)
    assert "data:image/png;base64," not in changed
    assert "Image unavailable" in changed


def test_image_outside_artifact_root_is_not_embedded(tmp_path: Path):
    # Given an otherwise valid image outside the source artifact folder.
    from hashlib import sha256
    from PIL import Image

    image = tmp_path / "outside.png"
    Image.new("RGBA", (2, 2), "red").save(image)
    root = tmp_path / "evidence"
    root.mkdir()
    raw = report()
    raw["steps"][0]["screenshot"] = {
        "path": str(image),
        "sha256": sha256(image.read_bytes()).hexdigest(),
        "width": 2,
        "height": 2,
    }
    # When exporting only the explicitly selected artifact directory.
    html = render_html(raw, artifact_root=root)
    # Then arbitrary local files cannot enter the shared report.
    assert "data:image/png;base64," not in html
    assert "Image unavailable" in html


def test_main_cli_exposes_offline_export_command():
    # Given the application's actual command group.
    from cli.commands.play_scenario import play_scenario

    # When requesting the offline export help.
    result = CliRunner().invoke(play_scenario, ["export-html", "--help"])
    # Then no server connection is needed to access the command.
    assert result.exit_code == 0
    assert "--comparison" in result.output


def test_parent_soak_timeout_cannot_be_hidden_by_successful_retained_iteration():
    # Given an overall timed-out soak with a successful last ordinary iteration.
    raw = report()
    raw["steps"][0]["status"] = "passed"
    raw.update(
        status="succeeded", soak={"status": "timed_out", "passed_iterations": 2}, exit_code=1
    )
    # When exporting the native run.json directly.
    html = render_html(raw)
    # Then the parent outcome is shown before the explicitly labeled iteration outcome.
    assert "timed_out" in html
    assert html.index("timed_out") < html.index("Retained iteration outcome")
    assert 'Retained iteration outcome: <span class="status good">succeeded' in html
    assert "Player exit code: 1" in html


@pytest.mark.parametrize("overall", ["timed_out", "succeeded"])
@pytest.mark.parametrize(
    "change,reason",
    [
        ({}, "non-passed step"),
        ({"failure": {"message": "gate missing"}}, "primary failure"),
        ({"cleanup_failures": [{"message": "cleanup failed"}]}, "cleanup failures"),
    ],
)
def test_soak_selected_step_conflict_cannot_certify_success(overall, change, reason):
    raw = report()
    raw.update(status="succeeded", soak={"status": overall}, **change)
    if change:
        raw["steps"][0]["status"] = "passed"
    html = render_html(raw)
    expected = "timed_out" if overall == "timed_out" else "failed"
    assert f'class="status bad">{expected}' in html.split("Retained iteration outcome")[0]
    assert 'Retained iteration outcome: <span class="status bad">failed' in html
    assert reason in html


def test_persistence_failure_is_visible_despite_recorded_execution_success():
    # Given successful execution followed by failed evidence persistence.
    raw = report()
    raw.update(status="succeeded", persistence_error="Journal write failed", exit_code=2)
    # When rendering saved diagnostics.
    html = render_html(raw)
    # Then the top-level outcome cannot be a green success.
    assert '<span class="status bad">failed</span>' in html
    assert "Journal write failed" in html


def test_comparative_curve_draws_both_histories_without_joining_missing_samples():
    # Given explicit aligned baseline/candidate measurements with a gap.
    raw = report()
    baseline = [
        {"iteration": 1, "managed_bytes": 90},
        {"iteration": 2},
        {"iteration": 3, "managed_bytes": 95},
    ]
    # When plotting the admitted histories.
    html = render_html(raw, baseline_samples=baseline)
    # Then both distinguishable series exist and each side of the gap is separate.
    assert "Saved soak comparison" in html
    assert 'data-samples="4"' in html
    assert html.count('class="chart-line baseline"') == 2
    assert "Blue: candidate; brown: baseline" in html


def test_direct_native_comparison_keeps_summary_values_visible():
    # Given the tuple sequence returned by the saved-soak comparison dataclass.
    from cli.utils.play_scenario_soak_compare import (
        MetricComparison,
        MetricStatistics,
        SampleCounts,
        SoakComparison,
    )

    baseline = MetricStatistics(10, 20, 10, 20, 10, 1.0)
    candidate = MetricStatistics(10, 30, 10, 30, 20, 2.0)
    counts = SampleCounts(3, 0, 0, 0, 0)
    metric = MetricComparison(
        "managed_bytes", "compared", 3, counts, counts, baseline, candidate, 1.0, 10, 1, 0, ()
    )
    comparison = SoakComparison("compared", {}, {}, [], (metric,)).to_dict()
    # When exporting the direct in-process result rather than reloading its JSON.
    html = render_html(report(), comparison=comparison)
    # Then the comparison table is visible as well as the expandable raw evidence.
    assert "managed_bytes / net_change</td><td>10</td><td>20</td><td>10</td>" in html
    assert "managed_bytes / slope_per_iteration</td><td>1.0</td><td>2.0</td><td>1.0</td>" in html


def test_suite_images_follow_matching_job_directories_and_share_the_attachment_budget(tmp_path):
    import base64
    from hashlib import sha256
    from PIL import Image

    cases = []
    expected = []
    for char, color in (("a", "red"), ("b", "blue")):
        job = char * 32
        child = tmp_path / job
        child.mkdir()
        image = child / "checkpoint.png"
        Image.new("RGBA", (2, 2), color).save(image)
        image_bytes = image.read_bytes()
        expected.append(base64.b64encode(image_bytes).decode("ascii"))
        detail = report()
        detail.update(job_id=job, scenario={"name": color}, execution_environment="player")
        detail["steps"][0]["screenshot"] = {
            "path": image.name,
            "sha256": sha256(image_bytes).hexdigest(),
            "width": 2,
            "height": 2,
        }
        cases.append(
            {
                "name": color,
                "status": "failed",
                "job_id": job,
                "report_directory": job,
                "report": detail,
            }
        )
    raw = {"suite": {"name": "captures"}, "scenarios": cases}
    html = render_html(raw, artifact_root=tmp_path)
    assert all(value in html for value in expected)
    cases[1]["report_directory"] = cases[0]["job_id"]
    assert expected[1] not in render_html(raw, artifact_root=tmp_path)
    cases[1]["report_directory"] = cases[1]["job_id"]
    cases[1]["report"]["job_id"] = cases[0]["job_id"]
    with pytest.raises(HtmlReportError, match="embedded child"):
        render_html(raw, artifact_root=tmp_path)
    cases[1]["report"]["job_id"] = cases[1]["job_id"]
    # Exercise the attachment budget with independent, valid child identities.
    from copy import deepcopy
    from shutil import copyfile

    for index in range(16):
        source = cases[index % 2]
        case = deepcopy(source)
        job = f"{index:032x}"
        (tmp_path / job).mkdir()
        copyfile(tmp_path / source["job_id"] / "checkpoint.png", tmp_path / job / "checkpoint.png")
        case["report_directory"] = case["job_id"] = case["report"]["job_id"] = job
        case["name"] = case["report"]["scenario"]["name"] = f"capture-{index}"
        cases.append(case)
    html = render_html(raw, artifact_root=tmp_path)
    assert html.count("data:image/png;base64,") == 16
    assert html.count("report attachment limit reached") == 2


@pytest.mark.parametrize("legacy_pretty", [False, True])
def test_large_standalone_suite_keeps_all_results_and_junit(tmp_path, legacy_pretty):
    from xml.etree import ElementTree
    from cli.utils.play_scenario_reports import write_suite_artifacts
    from cli.utils.play_scenario_html import INPUT_LIMIT

    cases = []
    for index in range(48):
        name = f"large-child-{index:02d}"
        evidence = report()
        evidence["scenario"] = {"name": name}
        evidence["job_id"] = f"{index:032x}"
        evidence["logs"] = [{"message": "m" * 4096, "stack_trace": "s" * 4096}] * 50
        cases.append({"name": name, "status": "failed", "report": evidence})
    raw = {
        "suite": {"name": "large suite"},
        "scenarios": cases,
        "status": "failed",
        "client_error": "parent error after scenarios",
    }
    if legacy_pretty:
        source = tmp_path / "legacy.json"
        source.write_bytes((json.dumps(raw, indent=2) + "\n").encode())
    else:
        source, xml = write_suite_artifacts(raw, tmp_path)
        assert json.loads(source.read_bytes()) == raw
        assert ElementTree.parse(xml).getroot().attrib["failures"] == "48"
    assert source.stat().st_size > INPUT_LIMIT
    output = tmp_path / "report.html"
    export_html(source, output)
    html = output.read_text(encoding="utf-8")
    assert all(case["name"] in html for case in cases)
    assert html.count("<summary>Logs</summary>") == 48
    assert "parent error after scenarios" in html
    assert "consult the source JSON" in html


@pytest.mark.parametrize(
    "rows",
    [
        b'{"name":"x","status":"failed"},\n]}\n',
        b'{"name":"x","status":"failed"}\n{"name":"y","status":"failed"}\n]}\n',
        b'{"name":"x","name":"y","status":"failed"}\n]}\n',
        b'{"name":"x","status":"failed","v":1e999}\n]}\n',
        b'{"name":"x","status":"failed"}\n]}\nx',
        (b'{"name":"x","status":"failed"},\n' * 64) + b'{"name":"y","status":"failed"}\n]}\n',
    ],
)
def test_streamed_suite_rejects_invalid_rows_without_creating_html(tmp_path, monkeypatch, rows):
    from cli.utils import play_scenario_html as renderer

    monkeypatch.setattr(renderer, "INPUT_LIMIT", 16)
    path = tmp_path / "suite.json"
    path.write_bytes(b'{"suite":{"name":"s"},"scenarios":[\n' + rows)
    output = tmp_path / "view.html"
    with pytest.raises(HtmlReportError):
        export_html(path, output)
    assert not output.exists()


@pytest.mark.parametrize("large", [False, True])
def test_html_export_rejects_mismatched_retained_child_identity(tmp_path, large):
    from cli.utils.play_scenario_html import INPUT_LIMIT
    from cli.utils.play_scenario_suite_json import encode_suite

    suite_id, job_id, definition_hash = "a" * 32, "b" * 32, "d" * 64
    case = {
        "name": "child",
        "status": "succeeded",
        "job_id": job_id,
        "definition_hash": definition_hash,
        "report_ref": f"Library/MCPForUnity/PlayScenarioSuiteRuns/{suite_id}/{job_id}.json",
        "report_summary": {
            "job_id": "c" * 32,
            "scenario": {"name": "child"},
            "status": "succeeded",
            "reproduction": {"definition_hash": definition_hash},
        },
    }
    cases = [case]
    if large:
        cases.insert(0, {"name": "padding", "status": "succeeded", "padding": "x" * INPUT_LIMIT})
    source = tmp_path / "suite.json"
    source.write_bytes(encode_suite({"suite_id": suite_id, "scenarios": cases}))
    assert (source.stat().st_size > INPUT_LIMIT) == large
    output = tmp_path / "report.html"
    with pytest.raises(HtmlReportError, match="does not match"):
        export_html(source, output)
    assert not output.exists()


def test_html_explains_omitted_passed_step_details_and_keeps_every_step():
    raw = report()
    raw["steps"].append({"name": "Next", "status": "passed", "detail": None})
    raw["omitted_passed_step_details"] = 1
    html = render_html(raw)
    assert "1 passed-step details omitted by the report size budget" in html
    assert html.count("<tr><td>Start</td>") == 1
    for older in (report(), {**report(), "omitted_passed_step_details": 0}):
        assert "omitted by the report size budget" not in render_html(older)


def test_retained_omission_count_is_not_native_summary_evidence():
    from cli.utils.play_scenario_reports import junit_xml

    suite_id, job_id, digest = "a" * 32, "b" * 32, "c" * 64
    child = {
        "name": "child",
        "status": "succeeded",
        "job_id": job_id,
        "definition_hash": digest,
        "report_ref": f"Library/MCPForUnity/PlayScenarioSuiteRuns/{suite_id}/{job_id}.json",
        "report_summary": {
            "scenario": {"name": "child"},
            "status": "succeeded",
            "job_id": job_id,
            "reproduction": {"definition_hash": digest},
            "omitted_passed_step_details": 1,
        },
    }
    suite = {"suite_id": suite_id, "scenarios": [child]}
    with pytest.raises(HtmlReportError):
        render_html(suite)
    with pytest.raises(ValueError):
        junit_xml(suite)
    del child["report_summary"]["omitted_passed_step_details"]
    assert "Execution details" in render_html(suite)
    assert b"omitted_passed_step_details" not in junit_xml(suite)
    child["report_summary"]["steps"] = [{"name": "invented", "status": "failed"}]
    with pytest.raises(ValueError):
        junit_xml(suite)
    del child["report_summary"]["steps"]
    duplicate = [child, child]
    with pytest.raises(HtmlReportError):
        render_html({**suite, "scenarios": duplicate})
    with pytest.raises(HtmlReportError):
        render_html({**suite, "scenarios": []}, streamed_cases=iter(duplicate))
    with pytest.raises(ValueError):
        junit_xml({**suite, "scenarios": duplicate})


def test_skipped_case_error_is_bounded_and_escaped_separately():
    from cli.utils.play_scenario_reports import junit_xml
    from xml.etree import ElementTree

    raw = {
        "suite": {"name": "smoke"},
        "status": "failed",
        "client_error": "launch failed",
        "scenarios": [
            {
                "name": "first",
                "status": "skipped",
                "skip_reason": "Not started",
                "client_error": "Changed <exe> & fingerprint" + "x" * 3000 + "omitted-tail-marker",
            },
            {"name": "next", "status": "skipped", "skip_reason": "Earlier failure"},
        ],
    }
    html = render_html(raw)
    assert "Changed &lt;exe&gt; &amp; fingerprint" in html and "omitted-tail-marker" not in html
    xml = ElementTree.fromstring(junit_xml(raw))
    skipped = xml.findall(".//skipped")
    assert len(skipped) == 2 and "Not started" in skipped[0].text
    assert (
        "Changed <exe> & fingerprint" in skipped[0].text
        and "omitted-tail-marker" not in skipped[0].text
    )
    assert skipped[1].text == "Earlier failure" and int(xml.attrib["errors"]) == 1

"""The Unity test workflow must not float on game-ci's v4 tag or its CLI's latest release."""

import json
from pathlib import Path
import re
import xml.etree.ElementTree as ET

import pytest
import yaml

from tools.check_unity_test_results import check_results


WORKFLOW = Path(__file__).resolve().parents[2] / ".github" / "workflows" / "unity-tests.yml"


def test_every_runner_step_pins_the_action_commit_and_cli_release():
    steps = []
    for path in WORKFLOW.parent.glob("*.y*ml"):
        text = path.read_text(encoding="utf-8")
        if "game-ci/unity-test-runner@" not in text:
            continue
        for job in yaml.safe_load(text)["jobs"].values():
            steps.extend(
                step
                for step in job.get("steps", [])
                if step.get("uses", "").startswith("game-ci/unity-test-runner@")
            )
    assert len(steps) == 5  # Domain reload, base, optional integration, untouched UPM and AssetGen.
    for step in steps:
        # The XML gate checks the raw outcome. Keep the selected immutable or derived
        # image authoritative even though the runner can now choose a generation.
        assert step["continue-on-error"] is True
        assert step["uses"] == "game-ci/unity-test-runner@bc6f9fd0366fedf9f18b938c5e7a8e9d9714269a"
        assert step["with"]["cliVersion"] == "v0.1.86"
        assert step["with"]["customImage"] in {
            "${{ steps.editor.outputs.image }}",
            "${{ steps.owned-image.outputs.image }}",
        }
        # The read-only job cannot create a check run; the local gate reads the XML instead.
        assert step["with"]["githubToken"] == ""


def test_native_actions_have_fresh_distinct_reservation_and_observation_lineage():
    config = yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))
    upm = yaml.safe_load(WORKFLOW.with_name("unity-upm-install.yml").read_text(encoding="utf-8"))
    config["jobs"]["untouchedUpmInstall"] = upm["jobs"]["untouchedUpmInstall"]
    for job_name in ("testAllModes", "optionalIntegrations", "untouchedUpmInstall"):
        steps = config["jobs"][job_name]["steps"]
        runners = [step for step in steps if "game-ci/unity-test-runner@" in step.get("uses", "")]
        roots = set()
        for runner in runners:
            root = runner["with"]["artifactsPath"]
            assert root not in roots
            roots.add(root)
            reserve_id = re.fullmatch(r"\$\{\{ steps\.([\w-]+)\.outputs.root }}", root)[1]
            reserve = next(step for step in steps if step.get("id") == reserve_id)
            observer = next(
                step
                for step in steps
                if step.get("env", {}).get("RESERVATION")
                == f"${{{{ steps.{reserve_id}.outputs.reservation }}}}"
            )
            assert steps.index(reserve) < steps.index(runner) < steps.index(observer)
            assert reserve["env"]["RUNNER_STEP"] == runner["name"]
            assert reserve["env"]["RESERVE_STEP"] == reserve["name"]
            assert reserve["env"]["OBSERVE_STEP"] == observer["name"]
            assert f"[{job_name}:" in runner["name"]
            assert "release_execution.py reserve" in reserve["run"]
            assert "release_execution.py observe" in observer["run"]
            assert observer["if"].startswith("always()")
            assert observer["env"]["RUNNER_OUTCOME"] == f"${{{{ steps.{runner['id']}.outcome }}}}"
            assert "exit_code" not in observer["run"]
        evidence_name = {
            "testAllModes": "Test results for ",
            "optionalIntegrations": "optional-results-",
            "untouchedUpmInstall": "untouched-upm-",
        }[job_name]
        (artifacts,) = [
            step
            for step in steps
            if step.get("uses", "").startswith("actions/upload-artifact@")
            and step["with"]["name"].startswith(evidence_name)
        ]
        assert ".release-evidence/" in artifacts["with"]["path"]
        assert artifacts["with"]["include-hidden-files"] is True


@pytest.mark.parametrize("step_name", ["Check domain reload test results", "Check test results"])
@pytest.mark.parametrize("missing_result", [None, "Skipped", "Failed", "Passed"])
def test_critical_native_body_inventory_rejects_missing_or_unexecuted_bodies(
    tmp_path, step_name, missing_result
):
    config = yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))
    step = next(
        step for step in config["jobs"]["testAllModes"]["steps"] if step.get("name") == step_name
    )
    required = re.findall(r"--require-test\s+([\w.]+)", step["run"])
    assert required, "The native gate must identify critical test bodies, not only totals"
    assert len(set(required)) == len(required)
    if step_name == "Check test results":
        assert step["env"]["TEST_MODE"] == "${{ matrix.testMode }}"
        assert 'if [[ "$TEST_MODE" == "editmode" ]]' in step["run"]
    for missing in required:
        cases = [(name, "Passed") for name in required if name != missing]
        cases.append(("Other.Suite.UnrelatedPassingBody", "Passed"))
        if missing_result is not None:
            cases.append((missing, missing_result))
        counts = {
            "total": str(len(cases)),
            "passed": str(sum(result == "Passed" for _, result in cases)),
            "failed": str(sum(result == "Failed" for _, result in cases)),
            "skipped": str(sum(result == "Skipped" for _, result in cases)),
            "inconclusive": "0",
            "result": "Failed" if missing_result == "Failed" else "Passed",
        }
        root = ET.Element("test-run", counts)
        for name, result in cases:
            ET.SubElement(root, "test-case", fullname=name, result=result)
        path = tmp_path / "results.xml"
        ET.ElementTree(root).write(path, encoding="unicode")
        assert check_results(path, "success", required) == (0 if missing_result == "Passed" else 1)


def test_unity_test_project_uses_the_packages_test_framework():
    root = WORKFLOW.parents[2]
    package = json.loads((root / "MCPForUnity" / "package.json").read_text(encoding="utf-8"))
    project = json.loads(
        (root / "TestProjects" / "UnityMCPTests" / "Packages" / "manifest.json").read_text(
            encoding="utf-8"
        )
    )
    assert (
        project["dependencies"]["com.unity.test-framework"]
        == package["dependencies"]["com.unity.test-framework"]
    )


@pytest.mark.parametrize("filename", ["unity-tests.yml", "e2e-bridge.yml"])
def test_native_gate_requires_opt_in_before_reading_license_secrets(filename):
    config = yaml.safe_load(WORKFLOW.with_name(filename).read_text(encoding="utf-8"))
    gate = config["jobs"]["license"]
    # Existing credentials must not turn an opted-out workflow into an activation attempt.
    assert gate["outputs"]["unity_ok"] == "${{ steps.detect.outputs.unity_ok || 'false' }}"
    steps = gate["steps"]
    detect = next(step for step in steps if step.get("id") == "detect")
    assert detect["if"] == "vars.UNITY_RUN_LICENSED_TESTS == 'true'"
    for step in steps:
        if "secrets." in json.dumps(step):
            assert step["if"] == "vars.UNITY_RUN_LICENSED_TESTS == 'true'"
    report = next(step for step in steps if step.get("id") == "license-free")
    assert report["if"] == "vars.UNITY_RUN_LICENSED_TESTS != 'true'"
    assert "secrets." not in json.dumps(report)
    assert "SKIPPED" in report["run"]
    assert "GITHUB_STEP_SUMMARY" in report["run"]
    assert "::warning::" not in report["run"]
    native_jobs = (
        ["testAllModes", "optionalIntegrations"]
        if filename == "unity-tests.yml"
        else ["e2e-bridge"]
    )
    for name in native_jobs:
        assert "license" in config["jobs"][name]["needs"]
        condition = "needs.license.outputs.unity_ok == 'true'"
        if name == "testAllModes":
            condition += " && !inputs.qualification_owns_editor"
        assert config["jobs"][name]["if"] == condition


def test_manual_live_suite_cannot_bypass_license_free_policy():
    config = yaml.safe_load(WORKFLOW.with_name("claude-nl-suite.yml").read_text(encoding="utf-8"))
    assert config["jobs"]["nl-suite"]["if"] == "vars.UNITY_RUN_LICENSED_TESTS == 'true'"
    report = config["jobs"]["license-free"]
    assert report["if"] == "vars.UNITY_RUN_LICENSED_TESTS != 'true'"
    assert "secrets." not in json.dumps(report)
    assert "SKIPPED" in json.dumps(report)


def test_optional_package_preparation_remains_independent_of_native_policy():
    config = yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))
    prepare = config["jobs"]["optionalPackageInputs"]
    assert prepare["needs"] == ["matrix"]
    assert prepare["if"] == "${{ !inputs.editor_only }}"
    assert "secrets." not in json.dumps(prepare)
    assert "game-ci/unity-test-runner" not in json.dumps(prepare)


def test_strict_native_mode_is_opt_in_and_checks_fresh_evidence_after_execution():
    config = yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))
    triggers = config.get("on", config.get(True))
    for trigger in ("workflow_dispatch", "workflow_call"):
        field = triggers[trigger]["inputs"]["require_native_e2e"]
        assert field["type"] == "boolean" and field["default"] is False
    steps = config["jobs"]["testAllModes"]["steps"]
    cache_index = next(
        index
        for index, step in enumerate(steps)
        if step.get("uses", "").startswith("actions/cache@")
    )
    initialize = next(step for step in steps if step.get("id") == "native-session")
    execute = next(step for step in steps if step.get("id") == "tests")
    gate = next(
        step
        for step in steps
        if step.get("name") == "Require native scenario bodies and persisted evidence"
    )
    assert cache_index < steps.index(initialize) < steps.index(execute) < steps.index(gate)
    assert "--initialize" in initialize["run"]
    assert gate["if"] == "always() && inputs.require_native_e2e && matrix.testMode == 'editmode'"
    assert gate["env"]["NATIVE_SESSION_ID"] == "${{ steps.native-session.outputs.session_id }}"
    assert "--session-id" in gate["run"] and "--runner-outcome" in gate["run"]
    assert not gate.get("continue-on-error", False)
    artifact = next(
        step for step in steps if step.get("uses", "").startswith("actions/upload-artifact@")
    )
    assert artifact["if"] == "always()"
    assert "PlayScenarioIntegrationEvidence" in artifact["with"]["path"]
    assert "resolved-packages.json" in artifact["with"]["path"]
    assert artifact["with"]["include-hidden-files"] is True


def test_playmode_reload_rows_require_fresh_bodies_under_existing_license_policy():
    config = yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))
    job = config["jobs"]["testAllModes"]
    assert (
        job["if"] == "needs.license.outputs.unity_ok == 'true' && !inputs.qualification_owns_editor"
    )
    matrix = job["strategy"]["matrix"]
    assert matrix["testMode"] == ["editmode", "playmode"]
    assert matrix["domainReload"] == ["on", "off"]
    assert matrix["exclude"] == [{"testMode": "editmode", "domainReload": "off"}]
    runner = next(step for step in job["steps"] if step.get("id") == "tests")
    assert "-testCategory !manual_cancellation_probe" in runner["with"]["customParameters"]
    assert "-testCategory playmode_evidence" not in runner["with"]["customParameters"]
    assert "--mcp-playmode-reload" in runner["with"]["customParameters"]
    assert "steps.playmode-session.outputs.session_id" in runner["with"]["customParameters"]
    gate = next(
        step
        for step in job["steps"]
        if step.get("name") == "Require actual PlayMode bodies and reload attribution"
    )
    assert gate["if"] == "always() && matrix.testMode == 'playmode'"
    assert "check_unity_playmode_evidence.py" in gate["run"]
    assert not gate.get("continue-on-error", False)


@pytest.mark.parametrize(
    "policy,license_ok,expected",
    [("true", "true", 0), ("false", "true", 1), ("true", "false", 1), ("", "", 1)],
)
def test_required_mode_rejects_missing_prerequisites(policy, license_ok, expected):
    import os
    import shutil
    import subprocess

    config = yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))
    step = next(
        step
        for step in config["jobs"]["license"]["steps"]
        if step.get("name") == "Require licensed native E2E prerequisites"
    )
    assert step["if"] == "inputs.require_native_e2e"
    shell = shutil.which("bash") or "C:/Program Files/Git/bin/bash.exe"
    if not Path(shell).exists():
        pytest.skip("Bash is unavailable")
    result = subprocess.run(
        [shell, "-c", step["run"]],
        env={**os.environ, "LICENSED_POLICY": policy, "UNITY_OK": license_ok},
        capture_output=True,
        timeout=10,
        check=False,
    )
    assert result.returncode == expected


@pytest.mark.parametrize(
    "license_result,unity_ok,native_result,expected",
    [
        ("success", "true", "success", 0),
        ("failure", "true", "success", 1),
        ("skipped", "", "skipped", 1),
        ("success", "true", "skipped", 1),
        ("success", "true", "failure", 1),
        ("success", "true", "cancelled", 1),
        ("success", "false", "success", 1),
    ],
)
def test_always_run_required_gate_fails_skipped_or_unsuccessful_dependencies(
    license_result, unity_ok, native_result, expected
):
    import os
    import shutil
    import subprocess

    config = yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))
    job = config["jobs"]["requiredNativeE2E"]
    assert job["if"] == "always() && inputs.require_native_e2e"
    assert job["needs"] == ["license", "testAllModes"]
    shell = shutil.which("bash") or "C:/Program Files/Git/bin/bash.exe"
    if not Path(shell).exists():
        pytest.skip("Bash is unavailable")
    result = subprocess.run(
        [shell, "-c", job["steps"][0]["run"]],
        env={
            **os.environ,
            "LICENSE_RESULT": license_result,
            "UNITY_OK": unity_ok,
            "NATIVE_RESULT": native_result,
        },
        capture_output=True,
        timeout=10,
        check=False,
    )
    assert result.returncode == expected

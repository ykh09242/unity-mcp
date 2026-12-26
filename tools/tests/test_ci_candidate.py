from pathlib import Path
import re
import xml.etree.ElementTree as ET

import pytest
import yaml

from tools.tests.test_ci_trigger_policy import selected

ROOT = Path(__file__).resolve().parents[2]
WORKFLOWS = (
    "python-tests.yml",
    "compile-check.yml",
    "unity-tests.yml",
    "unity-player-tests.yml",
    "transport-wire-compatibility.yml",
)

WORKFLOW_FIXTURES = {
    "atomic-publication.yml": ["atomic_asset_file/AtomicHarness.csproj"],
    "compile-check.yml": ["script_diagnostics_host/ScriptDiagnosticsHost.Tests.csproj"],
    "credential-assurance.yml": [
        "encrypted_key_store/StoreHarness.csproj",
        "key_store_process/LifecycleHarness.csproj",
        "key_store_process/ProcessHarness.csproj",
    ],
    "generation-journal.yml": ["generation_journal/JournalHarness.csproj"],
    "transport-wire-compatibility.yml": ["transport_wire/WirePeer.csproj"],
}


@pytest.mark.parametrize("event", ["pull_request", "push"])
@pytest.mark.parametrize("name", WORKFLOW_FIXTURES)
def test_workflow_fixture_build_inputs_select_their_own_checks(name, event):
    fixture_root = ROOT / "tools/tests/fixtures"
    unmatched = set()
    for project in WORKFLOW_FIXTURES[name]:
        project_file = fixture_root / project
        project_path = project_file.relative_to(ROOT).as_posix()
        assert selected(name, event, "beta", project_path, "synchronize"), project_path
        xml = ET.parse(project_file)
        properties = {
            "PackageRoot": str(ROOT / "MCPForUnity"),
            "MSBuildThisFileDirectory": str(project_file.parent) + "/",
        }
        properties.update((item.tag, item.text) for item in xml.findall("./PropertyGroup/*"))
        inputs = [
            item.attrib[attribute]
            for tag, attribute in (
                ("Compile", "Include"),
                ("ProjectReference", "Include"),
                ("Import", "Project"),
                ("EmbeddedResource", "Include"),
            )
            for item in xml.iter(tag)
            if attribute in item.attrib
        ]
        for include in inputs:
            path = include
            for _ in properties:
                if "$(" not in path:
                    break
                path = re.sub(
                    r"\$\(([^)]*)\)", lambda match, values=properties: values[match[1]], path
                )
            assert "$(" not in path, include
            source = (project_file.parent / path).resolve()
            assert source.is_file(), source
            relative = source.relative_to(ROOT).as_posix()
            if not selected(name, event, "beta", relative, "synchronize"):
                unmatched.add(relative)
    assert not unmatched, f"Build inputs absent from {name} {event}: {sorted(unmatched)}"


@pytest.mark.parametrize("name", WORKFLOWS)
def test_every_checkout_and_reusable_call_selects_the_same_candidate(name):
    workflow = yaml.safe_load((ROOT / ".github/workflows" / name).read_text())
    triggers = workflow.get("on", workflow.get(True))
    assert "pull_request_target" not in triggers
    for job in workflow["jobs"].values():
        if job.get("uses", "").startswith("./.github/workflows/"):
            assert job["with"]["ref"] == "${{ inputs.ref || github.sha }}"
        for step in job.get("steps", []):
            if step.get("uses", "").startswith("actions/checkout@"):
                assert step["with"]["ref"] == "${{ inputs.ref || github.sha }}"
                assert step["with"]["persist-credentials"] is False


@pytest.mark.parametrize("name", WORKFLOWS)
def test_candidate_is_attested_after_each_checkout(name):
    workflow = yaml.safe_load((ROOT / ".github/workflows" / name).read_text())
    for job in workflow["jobs"].values():
        steps = job.get("steps", [])
        for index, step in enumerate(steps):
            if step.get("uses", "").startswith("actions/checkout@"):
                evidence = next(
                    item
                    for item in steps[index + 1 :]
                    if item.get("name") == "Record checked candidate"
                )
                assert evidence["env"]["CANDIDATE_REF"] == "${{ inputs.ref || github.sha }}"
                assert "git rev-parse HEAD" in evidence["run"]
                assert "GITHUB_STEP_SUMMARY" in evidence["run"]
                assert 'test "$actual" = "$CANDIDATE_REF"' in evidence["run"]


def test_wire_comparison_uses_full_history_and_retains_failed_evidence() -> None:
    name = "transport-wire-compatibility.yml"
    workflow = yaml.safe_load((ROOT / ".github/workflows" / name).read_text(encoding="utf-8"))
    triggers = workflow.get("on", workflow.get(True))
    assert set(triggers["pull_request"]["branches"]) == {"main", "beta"}
    assert triggers["push"]["branches"] == ["beta"]
    assert triggers["push"]["paths"] == triggers["pull_request"]["paths"]
    assert {
        "MCPForUnity/Editor/Services/Transport/**",
        "MCPForUnity/package.json",
        "Server/src/**",
        "Server/uv.lock",
        "tools/check_transport_wire.py",
        "tools/tests/fixtures/transport_wire/**",
        f".github/workflows/{name}",
    } <= set(triggers["push"]["paths"])
    assert {"workflow_dispatch", "workflow_call"} <= set(triggers)
    assert workflow["permissions"] == {"contents": "read"}
    steps = workflow["jobs"]["wire"]["steps"]
    checkout = next(step for step in steps if step.get("uses", "").startswith("actions/checkout@"))
    assert checkout["with"]["fetch-depth"] == 0
    dotnet = next(
        step for step in steps if step.get("uses", "").startswith("actions/setup-dotnet@")
    )
    assert dotnet["with"]["dotnet-version"] == "11.0.101"
    comparison = next(
        step for step in steps if "tools/check_transport_wire.py" in step.get("run", "")
    )
    assert comparison["run"] == (
        "uv run --project Server --locked python tools/check_transport_wire.py "
        '--output "$RUNNER_TEMP/transport-wire"'
    )
    assert not comparison.get("continue-on-error")
    archive = next(
        step for step in steps if step.get("uses", "").startswith("actions/upload-artifact@")
    )
    assert archive["if"] == "always()"
    assert archive["with"]["path"].splitlines() == [
        "${{ runner.temp }}/transport-wire/comparison.json",
        "${{ runner.temp }}/transport-wire/reproducer.json",
    ]


@pytest.mark.parametrize(
    "event,explicit,sha,expected",
    [
        ("pull_request", "", "merge-candidate", "merge-candidate"),
        ("push", "", "push-candidate", "push-candidate"),
        ("workflow_dispatch", "", "dispatch-candidate", "dispatch-candidate"),
        ("workflow_call", "reviewed-ref", "caller-candidate", "reviewed-ref"),
    ],
)
def test_event_candidate_expression_keeps_explicit_ref_and_trigger_sha(
    event, explicit, sha, expected
):
    # Interpret the deliberately small common expression; PR head is never an operand.
    for name in WORKFLOWS:
        workflow = yaml.safe_load((ROOT / ".github/workflows" / name).read_text())
        for job in workflow["jobs"].values():
            for step in job.get("steps", []):
                if step.get("uses", "").startswith("actions/checkout@"):
                    expression = step["with"].get("ref", "${{ github.sha }}")
                    values = {"inputs.ref": explicit, "github.sha": sha}
                    assert (
                        next(
                            values[operand.strip()]
                            for operand in expression[3:-2].split("||")
                            if values[operand.strip()]
                        )
                        == expected
                    )


@pytest.mark.parametrize(
    "requested,success", [("actual", True), ("0" * 40, False), ("reviewed-branch", True)]
)
def test_candidate_attestation_checks_resolved_sha_and_records_actual_commit(
    tmp_path, requested, success
):
    import os
    import shutil
    import subprocess

    bash = "C:/Program Files/Git/bin/bash.exe" if os.name == "nt" else shutil.which("bash")
    if not bash or not Path(bash).is_file():
        pytest.skip("bash unavailable")
    actual = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    workflow = yaml.safe_load((ROOT / ".github/workflows/compile-check.yml").read_text())
    step = next(
        item
        for item in workflow["jobs"]["compile"]["steps"]
        if item.get("name") == "Record checked candidate"
    )
    summary = tmp_path / "summary.md"
    output = tmp_path / "output.txt"
    result = subprocess.run(
        [bash, "-c", step["run"]],
        cwd=ROOT,
        env={
            **os.environ,
            "CANDIDATE_REF": actual if requested == "actual" else requested,
            "GITHUB_STEP_SUMMARY": summary.as_posix(),
            "GITHUB_OUTPUT": output.as_posix(),
        },
        capture_output=True,
        text=True,
        check=False,
    )
    assert (result.returncode == 0) is success, result.stderr
    if success:
        assert actual in summary.read_text()
        assert output.read_text().strip() == f"checked_sha={actual}"
    else:
        assert not summary.exists() and not output.exists()

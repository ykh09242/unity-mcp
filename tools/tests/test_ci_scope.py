"""Unknown changes and incomplete validation must never produce a reduced green gate."""

import json
from pathlib import Path
import subprocess
from urllib.parse import parse_qs, urlsplit

import pytest

from tools import ci_scope


def workflow_run(sha, workflow, *, run_id, result="success", event="push"):
    return {
        "id": run_id,
        "run_attempt": 2,
        "head_sha": sha,
        "head_branch": "beta",
        "head_repository": {"full_name": "owner/repo"},
        "path": f".github/workflows/{workflow}@refs/heads/beta",
        "event": event,
        "status": "in_progress" if result == "in_progress" else "completed",
        "conclusion": None if result == "in_progress" else result,
    }


def workflow_job(run, name, steps, result="success"):
    return {
        "id": run["id"] * 10,
        "run_id": run["id"],
        "run_attempt": run["run_attempt"],
        "head_sha": run["head_sha"],
        "name": name,
        "status": "completed",
        "conclusion": result,
        "steps": [
            {"name": step, "status": "completed", "conclusion": conclusion}
            for step, conclusion in steps
        ],
    }


@pytest.mark.parametrize("path", sorted(ci_scope.TOOLS_ONLY))
def test_allowlisted_modified_files_select_tools(path):
    assert ci_scope.classify(f"M\0{path}\0") == "tools-only"


@pytest.mark.parametrize(
    "changes",
    [
        "",
        "M\0tools/ci_test_performance.py",
        "M\0tools/ci_test_performance.py\0extra\0",
        "A\0tools/ci_test_performance.py\0",
        "D\0tools/ci_test_performance.py\0",
        "R100\0old\0tools/ci_test_performance.py\0",
        "M\0Server/src/file.py\0",
        "M\0MCPForUnity/Editor/File.cs\0",
        "M\0CustomTools/RoslynRuntimeCompilation/File.cs\0",
        "M\0website/docs/reference/tools/tool.md\0",
        "M\0tools/tests/fixtures/file.py\0",
        "M\0tools/ci_scope.py\0",
        "M\0tools/lint_python.py\0",
        "M\0.github/workflows/python-tests.yml\0",
        "M\0unknown\0",
        "M\0tools/ci_test_performance.py\0M\0Server/src/file.py\0",
        "M\0tools/ci_test_performance.py\0M\0tools/ci_test_performance.py\0",
    ],
)
def test_unknown_mixed_or_structural_changes_require_full_validation(changes):
    assert ci_scope.classify(changes) == "full"


@pytest.mark.parametrize(
    "profile,classification,python,unity,expected",
    [
        ("full", "success", "success", "success", True),
        ("tools-only", "success", "success", "skipped", True),
        ("full", "success", "success", "skipped", False),
        ("tools-only", "success", "skipped", "skipped", False),
        ("tools-only", "failure", "success", "skipped", False),
        ("tools-only", "cancelled", "success", "skipped", False),
        ("full", "success", "failure", "success", False),
        ("full", "success", "cancelled", "success", False),
        ("full", "success", "success", "cancelled", False),
        ("unknown", "success", "success", "success", False),
        ("", "success", "success", "skipped", False),
    ],
)
def test_gate_requires_every_selected_workflow(profile, classification, python, unity, expected):
    interop = "success" if profile == "full" else "skipped"
    assert ci_scope.gate(profile, classification, python, unity, interop) is expected


@pytest.mark.parametrize("interop", ["", "skipped", "failure", "cancelled", "missing", "pending"])
def test_full_gate_rejects_absent_or_unsuccessful_actual_codex(interop):
    # Given: every other selected check succeeded.
    # When/Then: actual Codex must also have succeeded.
    assert not ci_scope.gate("full", "success", "success", "success", interop)


@pytest.mark.parametrize("interop", ["success", "failure", "cancelled", ""])
def test_tools_only_gate_requires_actual_codex_to_be_unselected(interop):
    # Given: the allowlisted tools profile omits product validation.
    # When/Then: unexpected execution or missing status does not certify that profile.
    assert not ci_scope.gate("tools-only", "success", "success", "skipped", interop)


@pytest.mark.parametrize("prior", ["success", "failure", "cancelled", "in_progress", "missing"])
def test_real_git_range_and_missing_base_fail_closed(tmp_path, monkeypatch, prior):
    def git(*args):
        return subprocess.run(
            ["git", *args], cwd=tmp_path, capture_output=True, text=True, check=True, timeout=10
        ).stdout.strip()

    git("init")
    git("config", "user.name", "CI test")
    git("config", "user.email", "ci@example.invalid")
    path = tmp_path / "tools" / "ci_test_performance.py"
    path.parent.mkdir()
    path.write_text("before\n", encoding="utf-8")
    git("add", "tools/ci_test_performance.py")
    git("-c", "commit.gpgsign=false", "commit", "-m", "initial")
    before = git("rev-parse", "HEAD")
    path.write_text("after\n", encoding="utf-8")
    git("add", "tools/ci_test_performance.py")
    git("-c", "commit.gpgsign=false", "commit", "-m", "change")
    after = git("rev-parse", "HEAD")
    event = tmp_path / "event.json"
    event.write_text(json.dumps({"before": before, "after": after}), encoding="utf-8")
    run = workflow_run(before, "fork-beta-tools.yml", run_id=41, result=prior)
    wrapper = workflow_job(
        run,
        "Selected validation",
        [
            ("Require selected checks", "success"),
            ("Native validation delegated to release qualification", "skipped"),
        ],
    )
    real_run = subprocess.run

    def process(command, **kwargs):
        if command[0] != "gh":
            return real_run(command, **kwargs)
        if "/workflows/" in command[-1]:
            assert f"head_sha={before}" in command[-1]
            document = {"workflow_runs": [] if prior == "missing" else [run]}
        else:
            assert "/runs/41/attempts/2/jobs" in command[-1]
            document = {"total_count": 1, "jobs": [wrapper]}
        return subprocess.CompletedProcess(command, 0, json.dumps(document).encode())

    monkeypatch.setattr(ci_scope.subprocess, "run", process)
    assert ci_scope.select(event, tmp_path, "owner/repo")[0] == (
        "tools-only" if prior == "success" else "full"
    )
    assert ci_scope.select_scope(event, tmp_path, "owner/repo")[2] is True
    for base, head in [("0" * 40, after), ("1" * 40, after), (before, before), (after, after)]:
        event.write_text(json.dumps({"before": base, "after": head}), encoding="utf-8")
        assert ci_scope.select(event, tmp_path, "owner/repo")[0] == "full"
        assert ci_scope.select_scope(event, tmp_path, "owner/repo")[2] is False


@pytest.mark.parametrize(
    "field,value",
    [("head_sha", "b" * 40), ("head_branch", "other"), ("event", "workflow_dispatch")],
)
def test_other_validation_provenance_cannot_authorize_reduced_checks(monkeypatch, field, value):
    run = dict(workflow_run("a" * 40, "fork-beta-tools.yml", run_id=41), **{field: value})
    monkeypatch.setattr(
        ci_scope.subprocess,
        "run",
        lambda command, **kwargs: subprocess.CompletedProcess(
            command, 0, json.dumps({"workflow_runs": [run]}).encode()
        ),
    )
    assert not ci_scope.validated_base("owner/repo", "a" * 40)


@pytest.mark.parametrize(
    "delegation,qualification,expected",
    [
        ("skipped", "no lookup", True),
        (None, "no lookup", False),
        ("success", "in_progress", False),
        ("success", "failure", False),
        ("success", "missing", False),
        ("success", "wrong sha", False),
        ("success", "wrong attempt", False),
        ("success", "skipped gate", False),
        ("success", "push", True),
        ("success", "workflow_dispatch", True),
    ],
)
def test_reduced_gate_requires_delegated_native_validation_at_the_predecessor(
    monkeypatch, delegation, qualification, expected
):
    # Given: a successful wrapper with observable lane ownership and native evidence.
    sha = "a" * 40
    steps = [("Require selected checks", "success")]
    if delegation is not None:
        steps.append(("Native validation delegated to release qualification", delegation))
    fork = workflow_run(sha, "fork-beta-tools.yml", run_id=41)
    wrapper = workflow_job(fork, "Selected validation", steps)
    result = qualification if qualification in {"in_progress", "failure"} else "success"
    native = workflow_run(
        "b" * 40 if qualification == "wrong sha" else sha,
        "release-qualification.yml",
        run_id=42,
        result=result,
        event="workflow_dispatch" if qualification == "workflow_dispatch" else "push",
    )
    gate = workflow_job(
        native,
        "Require complete release qualification",
        [("Require every exact-SHA evidence job", "success")],
        "skipped" if qualification == "skipped gate" else "success",
    )
    if qualification == "wrong attempt":
        gate["run_attempt"] -= 1

    def process(command, **_):
        url = urlsplit(command[-1])
        path = url.path.removeprefix("repos/owner/repo/actions/")
        responses = {
            "workflows/fork-beta-tools.yml/runs": {"workflow_runs": [fork]},
            "runs/41/attempts/2/jobs": {"total_count": 1, "jobs": [wrapper]},
        }
        if qualification != "no lookup":
            responses.update(
                {
                    "workflows/release-qualification.yml/runs": {
                        "workflow_runs": [] if qualification == "missing" else [native],
                    },
                    "runs/42/attempts/2/jobs": {"total_count": 1, "jobs": [gate]},
                }
            )
        if path.startswith("workflows/"):
            assert parse_qs(url.query)["head_sha"] == [sha]
        return subprocess.CompletedProcess(command, 0, json.dumps(responses[path]).encode())

    monkeypatch.setattr(ci_scope.subprocess, "run", process)

    # When: an allowlisted successor tries to skip Unity and Codex.
    profile = "tools-only" if ci_scope.validated_base("owner/repo", sha) else "full"

    # Then: the reduced gate passes only with complete predecessor evidence.
    assert ci_scope.gate(profile, "success", "success", "skipped", "skipped") is expected


def test_unavailable_event_selects_full_and_emits_output(tmp_path, monkeypatch):
    output = tmp_path / "output.txt"
    monkeypatch.setenv("GITHUB_OUTPUT", str(output))
    monkeypatch.delenv("GITHUB_EVENT_PATH", raising=False)
    assert ci_scope.main(["select", "--event", str(tmp_path / "missing")]) == 0
    assert output.read_text(encoding="utf-8") == "profile=full\nqualification_selected=false\n"
    assert ci_scope.select(None, Path.cwd())[0] == "full"


@pytest.mark.parametrize(
    "changes,expected",
    [
        ("M\0Server/src/file.py\0", True),
        ("D\0.github/workflows/example.yml\0", True),
        ("M\0manifest.json\0", True),
        ("M\0docker-compose.yml\0", False),
        ("M\0website/docs/reference/tools/example.md\0", False),
        ("M\0docker-compose.yml\0A\0Server/src/file.py\0", True),
        ("M\0Server/src/file.py", False),
        ("R100\0old\0Server/src/file.py\0", False),
        ("".join(f"M\0Server/src/file{i}.py\0" for i in range(301)), False),
    ],
)
def test_qualification_selection_fails_closed_for_uncovered_or_ambiguous_diff(changes, expected):
    assert ci_scope.qualification_selected(changes) is expected


def test_check_cli_failure_is_nonzero():
    assert (
        ci_scope.main(
            [
                "check",
                "--profile",
                "full",
                "--classification",
                "success",
                "--python",
                "success",
                "--unity",
                "skipped",
                "--codex",
                "success",
            ]
        )
        == 1
    )

"""History preparation fetches only validated missing pins; the checker stays offline."""

import json
import os
from pathlib import Path
import shutil
import subprocess

import pytest
import yaml

import check_source_pin_drift as drift
import prepare_source_pin_history as preparation
from check_release_evidence import EvidenceError
from tests.test_check_source_pin_drift import commit, history, set_pin
from tests.test_update_source_pins import git, put


def missing_history(history, tmp_path):
    source, pin, checked = history
    repo = tmp_path / "checkout"
    repo.mkdir()
    git(repo, "init", "-q")
    git(repo, "fetch", "--depth=1", "--no-tags", source.as_uri(), checked)
    assert drift.inspect(repo, checked)["state"] == "unavailable"
    return repo, source, pin, checked


def test_available_pin_skips_network_and_ignores_uncommitted_metadata(history, monkeypatch):
    repo, pin, checked = history
    put(repo, "manifest.json", "{}")
    monkeypatch.setattr(preparation, "fetch_pin", lambda *_: pytest.fail("unexpected network"))
    assert preparation.prepare(repo) == preparation.PreparedHistory(checked, pin, False)


def test_missing_pin_restores_offline_comparison_without_changing_refs(
    history, tmp_path, monkeypatch
):
    repo, source, pin, checked = missing_history(history, tmp_path)
    refs = git(repo, "for-each-ref")
    fetch_head = (repo / ".git/FETCH_HEAD").read_bytes()
    monkeypatch.setattr(preparation, "FORK_GIT_URL", source.as_uri())
    assert preparation.prepare(repo, checked) == preparation.PreparedHistory(checked, pin, True)
    assert git(repo, "rev-parse", "--is-shallow-repository") == "true"
    report = drift.inspect(repo, checked, checked)
    assert report["state"] == "current" and drift.exit_status(report) == 0
    assert git(repo, "for-each-ref") == refs
    assert (repo / ".git/FETCH_HEAD").read_bytes() == fetch_head
    assert sorted(p.name for p in repo.iterdir()) == [".git"]


@pytest.mark.parametrize(
    "path", ["MCPForUnity/package.json", "manifest.json", "release-source-inputs.json"]
)
def test_inconsistent_metadata_never_fetches(history, monkeypatch, path):
    repo, _, _ = history
    put(repo, path, "{}")
    commit(repo)
    monkeypatch.setattr(preparation, "fetch_pin", lambda *_: pytest.fail("unexpected network"))
    with pytest.raises(EvidenceError):
        preparation.prepare(repo)


@pytest.mark.parametrize("pin", ["beta", "0" * 40, "../credential-bearing-input"])
def test_noncanonical_pins_never_fetch(history, monkeypatch, pin):
    repo, _, _ = history
    set_pin(repo, pin)
    commit(repo)
    monkeypatch.setattr(preparation, "fetch_pin", lambda *_: pytest.fail("unexpected network"))
    with pytest.raises(EvidenceError):
        preparation.prepare(repo)


def test_existing_noncommit_pin_is_rejected_without_network(history, monkeypatch):
    repo, _, _ = history
    blob = git(repo, "rev-parse", "HEAD:Server/src/main.py")
    set_pin(repo, blob)
    commit(repo)
    monkeypatch.setattr(preparation, "fetch_pin", lambda *_: pytest.fail("unexpected network"))
    with pytest.raises(EvidenceError):
        preparation.prepare(repo)


@pytest.mark.parametrize("failure", ["failed", "timeout", "missing_after_fetch"])
def test_network_failure_stays_unavailable_with_sanitized_diagnostics(
    history, tmp_path, monkeypatch, capsys, failure
):
    repo, _, _, checked = missing_history(history, tmp_path)

    def fail_fetch(*_):
        if failure == "failed":
            raise EvidenceError("credential-bearing-private-output " + str(repo))
        if failure == "timeout":
            raise subprocess.TimeoutExpired("private-command", 60)

    monkeypatch.setattr(preparation, "fetch_pin", fail_fetch)
    assert preparation.main(["--repo", str(repo), "--revision", checked]) == 2
    output = capsys.readouterr().out
    assert json.loads(output)["state"] == "unavailable"
    assert str(repo) not in output and "private" not in output
    assert drift.inspect(repo, checked)["state"] == "unavailable"


@pytest.mark.parametrize("shallow", [True, False])
def test_fetch_uses_fixed_fork_exact_sha_no_credentials_and_bounded_timeout(
    tmp_path, monkeypatch, shallow
):
    monkeypatch.setattr(preparation, "git", lambda *_: b"true" if shallow else b"false")
    calls = []

    def run(command, **kwargs):
        calls.append((command, kwargs))
        return subprocess.CompletedProcess(command, 0)

    monkeypatch.setattr(preparation.subprocess, "run", run)
    pin = "a" * 40
    preparation.fetch_pin(tmp_path, pin)
    command, kwargs = calls[0]
    assert command[-2:] == ["https://github.com/ykh09242/unity-mcp.git", pin]
    assert ("--depth=1" in command) is shallow
    for flag in ("--no-tags", "--no-write-fetch-head", "--no-recurse-submodules"):
        assert flag in command
    assert "credential.helper=" in command and "http.extraHeader=" in command
    assert kwargs["timeout"] == 60 and kwargs["capture_output"]
    assert kwargs["env"]["GIT_TERMINAL_PROMPT"] == "0"
    assert kwargs["env"]["GCM_INTERACTIVE"] == "Never"


def test_missing_pin_preserves_complete_clone_and_fetches_parent(history, tmp_path, monkeypatch):
    source, parent, commit_id = history
    repo = tmp_path / "target"
    repo.mkdir()
    git(repo, "init", "-q")
    git(repo, "fetch", "--no-tags", source.as_uri(), parent)
    previous = (repo / ".git/FETCH_HEAD").read_bytes()
    refs = git(repo, "for-each-ref")
    monkeypatch.setattr(preparation, "FORK_GIT_URL", source.as_uri())
    assert preparation.ensure_pin(repo, commit_id)
    assert git(repo, "rev-parse", "--is-shallow-repository") == "false"
    assert git(repo, "rev-parse", commit_id + "^") == parent
    assert git(repo, "for-each-ref") == refs
    assert (repo / ".git/FETCH_HEAD").read_bytes() == previous


@pytest.mark.parametrize("shallow", [False, True])
def test_public_api_baseline_fetch_keeps_history_depth(history, tmp_path, shallow):
    bash = "C:/Program Files/Git/bin/bash.exe" if os.name == "nt" else shutil.which("bash")
    if not bash or not Path(bash).is_file():
        pytest.skip("Bash required for public API preparation")
    source, parent, commit_id = history
    repo = tmp_path / "api"
    repo.mkdir()
    git(repo, "init", "-q")
    git(repo, "remote", "add", "origin", source.as_uri())
    git(repo, "fetch", *(["--depth=1"] if shallow else []), "--no-tags", "origin", parent)
    previous = (repo / ".git/FETCH_HEAD").read_bytes()
    refs = git(repo, "for-each-ref")
    script = (Path(__file__).parents[1] / "public-api/prepare.sh").read_text(encoding="utf-8")
    fragment = script[script.index("if ! git") : script.index('git -C "$repo" archive')]
    subprocess.run(
        [bash, "-euc", "repo=.; revision=$1\n" + fragment, "prepare", commit_id],
        cwd=repo,
        check=True,
        timeout=30,
    )
    assert git(repo, "rev-parse", "--is-shallow-repository") == str(shallow).lower()
    if not shallow:
        assert git(repo, "rev-parse", commit_id + "^") == parent
    assert git(repo, "for-each-ref") == refs
    assert (repo / ".git/FETCH_HEAD").read_bytes() == previous


def test_failed_git_fetch_is_rejected(tmp_path, monkeypatch):
    monkeypatch.setattr(preparation, "git", lambda *_: b"false")
    monkeypatch.setattr(
        preparation.subprocess,
        "run",
        lambda command, **_: subprocess.CompletedProcess(command, 1, stderr=b"private"),
    )
    with pytest.raises(EvidenceError, match="Pinned history fetch failed"):
        preparation.fetch_pin(tmp_path, "a" * 40)


def test_workflow_prepares_history_before_offline_comparison():
    workflow = (
        Path(__file__).resolve().parents[2] / ".github/workflows/source-pin-drift.yml"
    ).read_text()
    assert workflow.index("python3 tools/prepare_source_pin_history.py") < workflow.index(
        "python3 tools/check_source_pin_drift.py"
    )
    assert workflow.count("- tools/prepare_source_pin_history.py") == 2
    assert workflow.count("- tools/tests/test_prepare_source_pin_history.py") == 2
    assert "persist-credentials: false" in workflow


@pytest.mark.parametrize(
    ("event", "state", "baseline_state", "requires_current", "should_test"),
    [
        ("pull_request", "current", "valid", True, True),
        ("pull_request", "current", "invalid_metadata", True, True),
        ("pull_request", "current", "valid", False, False),
        ("push", "current", "not_provided", False, True),
        ("workflow_dispatch", "current", "not_provided", True, True),
        ("workflow_dispatch", "current", "not_provided", False, False),
        ("pull_request", "stale", "valid", True, False),
        ("pull_request", "unavailable", "unavailable", False, False),
    ],
)
def test_workflow_routes_validated_pins_to_the_focused_suite(
    monkeypatch, tmp_path, event, state, baseline_state, requires_current, should_test
):
    # Given a source freshness decision for a committed package with a distinct server SHA.
    path = Path(__file__).resolve().parents[2] / ".github/workflows/source-pin-drift.yml"
    steps = yaml.safe_load(path.read_text(encoding="utf-8"))["jobs"]["source_pin"]["steps"]
    reporter = next(step["run"] for step in steps if step.get("id") == "summary")
    server = "b" * 40
    report = {
        "state": state,
        "checked_commit": "a" * 40,
        "server_commit": server,
        "pin_changed": requires_current,
        "requires_current": requires_current,
        "baseline_state": baseline_state,
        "changed_path_count": int(state == "stale"),
        "next_action": "none",
    }
    (tmp_path / "source-pin-drift.json").write_text(json.dumps(report), encoding="utf-8")
    outputs = tmp_path / "outputs"
    monkeypatch.setenv("GITHUB_EVENT_NAME", event)
    monkeypatch.setenv("RUNNER_TEMP", str(tmp_path))
    monkeypatch.setenv("GITHUB_STEP_SUMMARY", str(tmp_path / "summary.md"))
    monkeypatch.setenv("GITHUB_OUTPUT", str(outputs))
    # When the real workflow emits the selection for the dependent checkout job.
    exec(compile(reporter, "source-pin-workflow-summary", "exec"), {})
    # Then only eligible current pins are forwarded as the actual server SHA.
    if should_test:
        assert outputs.read_text(encoding="utf-8") == f"selected_sha={server}\n"
    else:
        assert not outputs.exists()

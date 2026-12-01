"""Check release tag peeling and exact-SHA qualification against local evidence."""

import json

import pytest
from check_published_upm_tag import BASE, QUALIFICATION, REPOSITORY, verify_release
from check_release_evidence import EvidenceError

from tests.test_check_source_pin_drift import commit
from tests.test_check_source_pin_drift import history as history  # noqa: PLC0414 - pytest fixture
from tests.test_update_source_pins import git, put


def release_fixture(tag, commit):
    return {
        "tag_name": tag,
        "draft": False,
        "prerelease": False,
        "published_at": "2026-12-01T00:00:00Z",
        "body": f"""Package release

<!-- release-evidence:start -->
| Component | Version | Immutable input |
| --- | --- | --- |
| Unity package | 1.0.0 | [{commit}]({BASE}/commit/{commit}) |

| Capability / scope | Component | Verification kind | Actual result | Tested input | Evidence |
<!-- release-evidence:end -->
""",
    }


@pytest.mark.parametrize("annotated", [True, False])
def test_published_tag_resolves_to_the_successfully_qualified_package(history, annotated):
    repo, _, sha = history
    tag = "ykh09242-v1.0.0"
    flags = ("--no-sign", "-am", "stable package") if annotated else ()
    git(repo, "tag", *flags, tag, sha)
    release = release_fixture(tag, sha)

    proof = verify_release(release, remote=repo.as_uri(), fetch=provider(sha))

    assert proof == {
        "tag": tag,
        "package_commit": sha,
        "qualified_commit": sha,
        "qualification_run_id": 123,
        "qualification_run_attempt": 2,
        "windows_upm_job_id": 456,
        "upm_url": f"{BASE}.git?path=/MCPForUnity#{tag}",
    }


def test_published_tag_rejects_a_different_commit_from_the_qualified_release_input(history):
    repo, _, claimed = history
    put(repo, "after-qualification", "another commit")
    actual = commit(repo)
    tag = "ykh09242-v1.0.0"
    git(repo, "tag", tag, actual)

    with pytest.raises(EvidenceError, match=f"{actual}.*{claimed}"):
        verify_release(release_fixture(tag, claimed), remote=repo.as_uri(), fetch=provider(claimed))


@pytest.mark.parametrize(
    "gate", [{"conclusion": "skipped"}, {"head_sha": "b" * 40}, {"run_attempt": 1}, {"steps": []}]
)
def test_published_tag_rejects_missing_exact_successful_gate(history, gate):
    repo, _, sha = history
    tag = "ykh09242-v1.0.0"
    git(repo, "tag", tag, sha)

    with pytest.raises(EvidenceError, match="No successful exact beta qualification"):
        verify_release(
            release_fixture(tag, sha), remote=repo.as_uri(), fetch=provider(sha, gate_changes=gate)
        )


def test_published_tag_rejects_legacy_linux_only_qualification_at_same_commit(history):
    repo, _, sha = history
    tag = "ykh09242-v1.0.0"
    git(repo, "tag", tag, sha)

    with pytest.raises(EvidenceError, match="public Windows UPM"):
        verify_release(
            release_fixture(tag, sha), remote=repo.as_uri(), fetch=provider(sha, legacy=True)
        )


@pytest.mark.parametrize(
    "windows_changes, skipped_step",
    [
        ({"conclusion": "failure"}, None),
        ({"head_sha": "b" * 40}, None),
        ({"run_id": 124}, None),
        ({"run_attempt": 1}, None),
        ({}, "Provision signed Windows Editor"),
        ({}, "Import public HTTPS package and require native tests"),
        ({}, "Verify locked direct Git dependency at the public URL and exact SHA"),
    ],
)
def test_published_tag_requires_same_attempt_windows_execution(
    history, windows_changes, skipped_step
):
    repo, _, sha = history
    tag = "ykh09242-v1.0.0"
    git(repo, "tag", tag, sha)

    with pytest.raises(EvidenceError, match="public Windows UPM"):
        verify_release(
            release_fixture(tag, sha),
            remote=repo.as_uri(),
            fetch=provider(sha, windows_changes=windows_changes, skipped_step=skipped_step),
        )


def provider(sha, *, gate_changes=None, windows_changes=None, skipped_step=None, legacy=False):
    run = {
        "id": 123,
        "run_attempt": 2,
        "head_sha": sha,
        "head_branch": "beta",
        "head_repository": {"full_name": REPOSITORY},
        "path": QUALIFICATION + "@beta",
        "event": "workflow_dispatch",
        "status": "completed",
        "conclusion": "success",
    }
    gate = {
        "name": "Require complete release qualification",
        "head_sha": sha,
        "run_id": 123,
        "run_attempt": 2,
        "status": "completed",
        "conclusion": "success",
        "steps": [{"name": "Require every exact-SHA evidence job", "conclusion": "success"}],
        **(gate_changes or {}),
    }
    windows = {
        "id": 456,
        "name": "upm / Cold Windows UPM install from public HTTPS",
        "head_sha": sha,
        "run_id": 123,
        "run_attempt": 2,
        "status": "completed",
        "conclusion": "success",
        "steps": [
            {"name": name, "conclusion": "skipped" if name == skipped_step else "success"}
            for name in (
                "Verify immutable beta revision",
                "Provision signed Windows Editor",
                "Stage clean project with the public UPM URL",
                "Import public HTTPS package and require native tests",
                "Verify locked direct Git dependency at the public URL and exact SHA",
            )
        ],
        **(windows_changes or {}),
    }
    base = f"repos/{REPOSITORY}/actions"
    responses = {
        f"{base}/workflows/release-qualification.yml/runs?head_sha={sha}&branch=beta&status=success&per_page=100": {
            "workflow_runs": [run]
        },
        f"{base}/runs/123/attempts/2/jobs?per_page=100": {
            "jobs": [gate] if legacy else [windows, gate]
        },
    }

    def fetch(endpoint):
        return json.dumps(responses[endpoint]).encode()

    return fetch

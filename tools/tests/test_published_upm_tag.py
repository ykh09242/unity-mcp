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
        "windows_upm_attempt": 2,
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
        ({"run_attempt": 3}, None),
        ({}, "Provision signed Windows Editor"),
        ({}, "Import public HTTPS package and require native tests"),
        ({}, "Verify locked direct Git dependency at the public URL and exact SHA"),
    ],
)
def test_published_tag_rejects_invalid_latest_windows_execution(
    history, windows_changes, skipped_step
):
    repo, _, sha = history
    tag = "ykh09242-v1.0.0"
    git(repo, "tag", tag, sha)

    with pytest.raises(EvidenceError, match="public Windows UPM"):
        verify_release(
            release_fixture(tag, sha),
            remote=repo.as_uri(),
            fetch=provider(
                sha,
                windows_jobs=[
                    windows_job(sha, 1, 455),
                    {**windows_job(sha, 2, 456, skipped_step), **windows_changes},
                ],
            ),
        )


@pytest.mark.parametrize("rerun", ["omitted", "copied", "new"])
def test_rerun_links_actual_windows_execution(history, rerun):
    repo, _, sha = history
    tag = "ykh09242-v1.0.0"
    git(repo, "tag", tag, sha)
    initial = windows_job(sha, 1, 455)
    if rerun == "copied":
        windows = [initial, dict(initial, id=456, run_attempt=2)]
    elif rerun == "new":
        windows = [initial, windows_job(sha, 2, 456)]
    else:
        windows = [initial]

    proof = verify_release(
        release_fixture(tag, sha), remote=repo.as_uri(), fetch=provider(sha, windows_jobs=windows)
    )

    assert proof["qualification_run_attempt"] == 2
    assert (proof["windows_upm_attempt"], proof["windows_upm_job_id"]) == (
        (2, 456) if rerun == "new" else (1, 455)
    )


@pytest.mark.parametrize("latest", ["failure", "skipped", "duplicate", "unverified-lock"])
def test_later_windows_result_supersedes_old_success_even_if_github_copies_it(history, latest):
    repo, _, sha = history
    tag = "ykh09242-v1.0.0"
    git(repo, "tag", tag, sha)
    initial = windows_job(sha, 1, 455)
    later = windows_job(sha, 2, 456)
    attempted = [dict(later, conclusion=latest)]
    if latest == "duplicate":
        attempted = [later, dict(later, id=457)]
    elif latest == "unverified-lock":
        attempted = [
            windows_job(
                sha, 2, 456, "Verify locked direct Git dependency at the public URL and exact SHA"
            )
        ]
    windows = [initial, *attempted, dict(initial, id=458, run_attempt=3)]

    with pytest.raises(EvidenceError, match="public Windows UPM"):
        verify_release(
            release_fixture(tag, sha),
            remote=repo.as_uri(),
            fetch=provider(sha, final_attempt=3, windows_jobs=windows),
        )


def windows_job(sha, attempt, job_id, skipped_step=None):
    started = f"2026-12-{attempt:02}T00:00:00Z"
    completed = f"2026-12-{attempt:02}T00:30:00Z"
    return {
        "id": job_id,
        "name": "upm / Cold Windows UPM install from public HTTPS",
        "head_sha": sha,
        "run_id": 123,
        "run_attempt": attempt,
        "runner_id": 999 + attempt,
        "started_at": started,
        "completed_at": completed,
        "status": "completed",
        "conclusion": "success",
        "steps": [
            {
                "name": name,
                "conclusion": "skipped" if name == skipped_step else "success",
                "status": "completed",
                "number": i,
                "started_at": started,
                "completed_at": completed,
            }
            for i, name in enumerate(
                (
                    "Verify immutable beta revision",
                    "Provision signed Windows Editor",
                    "Stage clean project with the public UPM URL",
                    "Import public HTTPS package and require native tests",
                    "Verify locked direct Git dependency at the public URL and exact SHA",
                ),
                start=1,
            )
        ],
    }


def provider(sha, *, gate_changes=None, final_attempt=2, windows_jobs=None, legacy=False):
    run = {
        "id": 123,
        "run_attempt": final_attempt,
        "head_sha": sha,
        "head_branch": "beta",
        "head_repository": {"full_name": REPOSITORY},
        "path": QUALIFICATION + "@beta",
        "event": "workflow_dispatch",
        "status": "completed",
        "conclusion": "success",
    }
    gate = {
        "id": 888,
        "name": "Require complete release qualification",
        "head_sha": sha,
        "run_id": 123,
        "run_attempt": final_attempt,
        "status": "completed",
        "conclusion": "success",
        "steps": [{"name": "Require every exact-SHA evidence job", "conclusion": "success"}],
        **(gate_changes or {}),
    }
    windows = [windows_job(sha, final_attempt, 456)] if windows_jobs is None else windows_jobs
    jobs = [gate] if legacy else [gate, *windows]
    # Keep the original Windows row on a second page so carry-forward relies on all-job pagination.
    padding = [dict(gate, id=i, name=f"unrelated job {i}") for i in range(900, 910)]
    jobs = [*padding, *jobs]
    base = f"repos/{REPOSITORY}/actions"
    responses = {
        f"{base}/workflows/release-qualification.yml/runs?head_sha={sha}&branch=beta&status=success&per_page=100": {
            "workflow_runs": [run]
        },
        f"{base}/runs/123/attempts/{final_attempt}/jobs?per_page=100": {
            "jobs": [job for job in jobs if job["run_attempt"] == final_attempt]
        },
        f"{base}/runs/123/jobs?filter=all&per_page=10&page=1": {
            "total_count": len(jobs),
            "jobs": jobs[:10],
        },
        f"{base}/runs/123/jobs?filter=all&per_page=10&page=2": {
            "total_count": len(jobs),
            "jobs": jobs[10:],
        },
    }

    def fetch(endpoint):
        return json.dumps(responses[endpoint]).encode()

    return fetch

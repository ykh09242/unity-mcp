"""Check release tag peeling and exact-SHA qualification against local evidence."""

import base64
import json
import sys
from io import BytesIO
from pathlib import Path
from zipfile import ZipFile

import check_published_upm_tag as verifier
import pytest
import yaml
from check_published_upm_tag import (
    BASE,
    QUALIFICATION,
    REPOSITORY,
    qualification_run,
    verify_release,
)
from check_release_evidence import EvidenceError

from tests.test_check_source_pin_drift import commit
from tests.test_check_source_pin_drift import history as history  # noqa: PLC0414 - pytest fixture
from tests.test_update_source_pins import git, put

COMPILE_VERSIONS = ("2021.3.45f2", "6000.0.86f1")


def test_current_lookup_binds_exact_stable_tag_before_using_response():
    tag = "ykh09242-v1.0.0"
    release = dict(release_fixture(tag, "a" * 40), id=42, assets=[])

    def fetch(endpoint):
        assert endpoint == f"repos/{REPOSITORY}/releases/tags/{tag}"
        return json.dumps(release).encode()

    assert verifier.current_release(tag, fetch=fetch) == release
    with pytest.raises(EvidenceError, match="stable fork release tag"):
        verifier.current_release("../beta", fetch=fetch)
    for changes in ({"tag_name": "ykh09242-v1.0.1"}, {"prerelease": True}, {"draft": True}):
        with pytest.raises(EvidenceError, match="requested published stable release"):
            verifier.current_release(
                tag, fetch=lambda _, data=dict(release, **changes): json.dumps(data)
            )


def test_dispatch_archives_use_fresh_snapshot_and_preserve_published_event_receipt(
    tmp_path, monkeypatch
):
    tag = "ykh09242-v1.0.0"
    sha = "a" * 40
    event_file = tmp_path / "event.json"
    event = {"repository": {"full_name": REPOSITORY}, "inputs": {"tag": tag}}
    event_file.write_text(json.dumps(event))
    current = dict(release_fixture(tag, sha), id=42, assets=[{"name": "current wheel"}])
    original = dict(current, assets=[{"name": "original wheel"}])
    monkeypatch.chdir(tmp_path)
    monkeypatch.setenv("GITHUB_EVENT_PATH", str(event_file))
    monkeypatch.setenv("RUNNER_TEMP", str(tmp_path))
    monkeypatch.setenv("GITHUB_EVENT_NAME", "workflow_dispatch")
    monkeypatch.setenv("GITHUB_REF", "refs/heads/beta")
    monkeypatch.setattr(verifier, "current_release", lambda requested: {tag: current}[requested])
    monkeypatch.setattr(verifier, "public_package", lambda release, remote: sha)
    monkeypatch.setattr(
        verifier, "verify_archives", lambda release, *_: {"assets": release["assets"]}
    )
    command = ["check_published_upm_tag.py"]
    monkeypatch.setattr(sys, "argv", command + ["--capture-current"])
    assert verifier.main() == 0
    monkeypatch.setattr(
        sys,
        "argv",
        command + ["--archives", "--upm-resources", ".", "--unity-version", "6000.0.69f1"],
    )
    assert verifier.main() == 0
    current_path = tmp_path / "current-archives.json"
    observed = json.loads(current_path.read_bytes())
    assert observed["assets"] == current["assets"] and observed["release_id"] == 42
    assert observed["observation"] == "current published state"
    event_file.write_text(json.dumps(dict(event, action="published", release=original)))
    monkeypatch.setenv("GITHUB_EVENT_NAME", "release")
    assert verifier.main() == 0
    assert json.loads((tmp_path / "published-archives.json").read_bytes()) == {
        "assets": original["assets"]
    }
    assert json.loads(current_path.read_bytes()) == observed


@pytest.mark.parametrize("variant", ["matched", "changed", "expired", "other workflow"])
def test_current_archive_comparison_uses_retained_publication_evidence(variant):
    release = {"id": 42}
    proof = {
        "tag": "ykh09242-v1.0.0",
        "package_commit": "a" * 40,
        "server_commit": "b" * 40,
        "sha256sums_digest": "c" * 64,
        "assets": {"archive": {"sha256": "d" * 64, "bytes": 10}},
    }
    body = BytesIO()
    with ZipFile(body, "w") as archive:
        archive.writestr("published-archives.json", json.dumps(proof))
    name = "published-archives-42-attempt-1"
    api = f"repos/{REPOSITORY}/actions"
    replies = {
        f"{api}/artifacts?name={name}&per_page=100": json.dumps(
            {
                "total_count": 1,
                "artifacts": [
                    {
                        "id": 12,
                        "name": name,
                        "expired": variant == "expired",
                        "size_in_bytes": len(body.getvalue()),
                        "workflow_run": {"id": 10},
                    }
                ],
            }
        ),
    }
    if variant != "expired":
        replies[f"{api}/runs/10"] = json.dumps(
            {
                "event": "release",
                "repository": {"full_name": REPOSITORY},
                "path": ".github/workflows/"
                + ("other.yml" if variant == "other workflow" else "published-upm-tag.yml"),
            }
        )
    if variant in {"matched", "changed"}:
        replies[f"{api}/artifacts/12/zip"] = body.getvalue()
    if variant == "changed":
        proof["sha256sums_digest"] = "e" * 64
        with pytest.raises(
            EvidenceError, match="sha256sums_digest differs from publication run 10"
        ):
            verifier.compare_publication_receipt(release, proof, fetch=replies.__getitem__)
    else:
        result = verifier.compare_publication_receipt(release, proof, fetch=replies.__getitem__)
        if variant == "matched":
            assert result == {"status": "matched", "run_id": 10, "artifact_id": 12}
        else:
            assert result == {"status": "first-attempt receipt unavailable"}


def test_current_lookup_uses_beta_dispatch_without_replacing_event_evidence():
    workflow = yaml.safe_load(
        (
            Path(__file__).resolve().parents[2] / ".github/workflows/published-upm-tag.yml"
        ).read_text()
    )
    triggers = workflow.get("on", workflow.get(True))
    assert triggers["release"]["types"] == ["published"]
    assert set(triggers["workflow_dispatch"]["inputs"]) == {"tag"}
    job = workflow["jobs"]["archives"]
    assert job["permissions"] == {"contents": "read", "actions": "read"}
    assert (
        "github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/beta'" in job["if"]
    )
    assert (
        job["steps"][0]["with"]["ref"]
        == "${{ github.event_name == 'workflow_dispatch' && github.sha || 'refs/heads/beta' }}"
    )
    assert job["steps"][0]["with"]["persist-credentials"] is False
    uploads = [step for step in job["steps"] if "upload-artifact" in step.get("uses", "")]
    assert len(uploads) == 2
    current, publication = uploads
    assert current["with"]["name"].startswith("current-release-")
    assert publication["if"] == "github.event_name == 'release'"
    assert (
        publication["with"]["name"]
        == "published-archives-${{ github.event.release.id }}-attempt-${{ github.run_attempt }}"
    )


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
        "compile_jobs": {
            f"compile / Compile lts Unity {version} (win/osx/linux)": {
                "job_id": 600 + index,
                "attempt": 2,
            }
            for index, version in enumerate(COMPILE_VERSIONS)
        },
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


@pytest.mark.parametrize(
    "invalid",
    [
        "historical",
        "missing-version",
        "failure",
        "cancelled",
        "skipped",
        "wrong-ref",
        "wrong-run",
        "wrong-job-name",
        "no-checkout",
        "no-compiler",
        "old-summary",
        "wrong-summary",
    ],
)
def test_published_tag_requires_the_actual_compile_of_every_candidate_version(invalid):
    sha = "a" * 40
    first, second = COMPILE_VERSIONS
    row = compile_job(sha, first, 2, 600)
    if invalid in {"failure", "skipped", "cancelled"}:
        row["conclusion"] = invalid
    elif invalid == "wrong-ref":
        row["head_sha"] = "b" * 40
    elif invalid == "wrong-run":
        row["run_id"] += 1
    elif invalid == "wrong-job-name":
        row["name"] = row["name"].removeprefix("compile / ")
    elif invalid == "no-checkout":
        row = compile_job(sha, first, 2, 600, skipped_step="Record checked candidate")
    elif invalid == "no-compiler":
        row = compile_job(sha, first, 2, 600, skipped_step=f"Compile [compile:{first}:main]")
    elif invalid in {"old-summary", "wrong-summary"}:
        row["steps"][-1]["name"] = (
            "Summary" if invalid == "old-summary" else "Compile result at " + "b" * 40
        )
    rows = [] if invalid == "historical" else [row]
    if invalid not in {"historical", "missing-version"}:
        rows.append(compile_job(sha, second, 2, 601))
    with pytest.raises(EvidenceError, match="complete compile evidence"):
        qualification_run(sha, fetch=provider(sha, compile_jobs=rows))


@pytest.mark.parametrize(
    "rerun", ["omitted", "copied", "successful-retry", "stale-copy", "ambiguous"]
)
def test_qualification_uses_the_latest_real_execution_of_each_compile_row(rerun):
    sha = "a" * 40
    first, second = COMPILE_VERSIONS
    original = compile_job(sha, first, 1, 600)
    rows = [original, compile_job(sha, second, 1, 601)]
    if rerun in {"copied", "stale-copy"}:
        rows.append(dict(original, id=603, run_attempt=3))
    if rerun in {"successful-retry", "stale-copy"}:
        rows.append(dict(compile_job(sha, first, 2, 604), conclusion="failure"))
    if rerun == "successful-retry":
        rows.append(compile_job(sha, first, 3, 605))
    if rerun == "ambiguous":
        rows.extend([compile_job(sha, first, 3, job_id) for job_id in (606, 607)])
    fetch = provider(sha, final_attempt=3, compile_jobs=rows)
    if rerun in {"stale-copy", "ambiguous"}:
        with pytest.raises(EvidenceError, match="complete compile evidence"):
            qualification_run(sha, fetch=fetch)
    else:
        *_, compiled = qualification_run(sha, fetch=fetch)
        assert compiled[original["name"]] == (
            {"job_id": 605, "attempt": 3}
            if rerun == "successful-retry"
            else {"job_id": 600, "attempt": 1}
        )


def test_publication_proof_tracks_the_actual_compile_workflow_names():
    root = Path(__file__).resolve().parents[2] / ".github/workflows"
    qualification = yaml.safe_load((root / "release-qualification.yml").read_text(encoding="utf-8"))
    compile_call = qualification["jobs"]["compile"]
    assert compile_call.get("name", "compile") == "compile"
    assert compile_call["with"]["ref"] == "${{ github.sha }}"
    workflow = yaml.safe_load((root / "compile-check.yml").read_text(encoding="utf-8"))
    job = workflow["jobs"]["compile"]
    assert (
        job["name"]
        == "Compile ${{ matrix.unity.channel }} Unity ${{ matrix.unity.version }} (win/osx/linux)"
    )
    steps = {step["name"]: step for step in job["steps"] if "name" in step}
    assert steps["Record checked candidate"]["id"] == "candidate"
    assert steps["Compile [compile:${{ matrix.unity.version }}:main]"]["id"] == "main"
    assert "Compile result at ${{ inputs.ref || github.sha }}" in steps


@pytest.mark.parametrize("second_complete", [True, False])
def test_compile_rows_cannot_be_combined_across_qualification_runs(second_complete):
    sha = "a" * 40
    first, second = COMPILE_VERSIONS
    partial = provider(sha, compile_jobs=[compile_job(sha, first, 2, 600)])
    other = provider(
        sha, compile_jobs=None if second_complete else [compile_job(sha, second, 2, 601)]
    )

    def fetch(endpoint):
        if "/workflows/" in endpoint:
            run = json.loads(partial(endpoint))["workflow_runs"][0]
            return json.dumps({"workflow_runs": [run, dict(run, id=124)]}).encode()
        if "/runs/124/" in endpoint:
            data = json.loads(other(endpoint.replace("/runs/124/", "/runs/123/")))
            for job in data["jobs"]:
                job["run_id"] = 124
            return json.dumps(data).encode()
        return partial(endpoint)

    if second_complete:
        assert qualification_run(sha, fetch=fetch)[0] == 124
    else:
        with pytest.raises(EvidenceError, match="complete compile evidence"):
            qualification_run(sha, fetch=fetch)


def windows_job(sha, attempt, job_id, skipped_step=None):
    return actions_job(
        sha,
        attempt,
        job_id,
        "upm / Cold Windows UPM install from public HTTPS",
        (
            "Verify immutable beta revision",
            "Provision signed Windows Editor",
            "Stage clean project with the public UPM URL",
            "Import public HTTPS package and require native tests",
            "Verify locked direct Git dependency at the public URL and exact SHA",
        ),
        skipped_step,
    )


def compile_job(sha, version, attempt, job_id, skipped_step=None):
    return actions_job(
        sha,
        attempt,
        job_id,
        f"compile / Compile lts Unity {version} (win/osx/linux)",
        (
            "Record checked candidate",
            f"Compile [compile:{version}:main]",
            f"Compile result at {sha}",
        ),
        skipped_step,
    )


def actions_job(sha, attempt, job_id, name, steps, skipped_step=None):
    started = f"2026-12-{attempt:02}T00:00:00Z"
    completed = f"2026-12-{attempt:02}T00:30:00Z"
    return {
        "id": job_id,
        "name": name,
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
            for i, name in enumerate(steps, start=1)
        ],
    }


def provider(
    sha, *, gate_changes=None, final_attempt=2, windows_jobs=None, compile_jobs=None, legacy=False
):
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
    if compile_jobs is None:
        compile_jobs = [
            compile_job(sha, version, final_attempt, 600 + index)
            for index, version in enumerate(COMPILE_VERSIONS)
        ]
    jobs = [gate] if legacy else [gate, *windows, *compile_jobs]
    # Keep the original Windows row on a second page so carry-forward relies on all-job pagination.
    padding = [dict(gate, id=i, name=f"unrelated job {i}") for i in range(900, 910)]
    jobs = [*padding, *jobs]
    base = f"repos/{REPOSITORY}/actions"
    digest = "a" * 64
    manifest = {
        "defaultVersion": COMPILE_VERSIONS[0],
        "previewBaseImage": f"unityci/base:ubuntu-4.0.0@sha256:{digest}",
        "versions": [
            {
                "id": version,
                "channel": "lts",
                "role": "lts",
                "image": f"unityci/editor:ubuntu-{version}-base-3@sha256:{digest}",
            }
            for version in COMPILE_VERSIONS
        ],
    }
    manifest_path = "tools/unity-versions.json"
    responses = {
        f"repos/{REPOSITORY}/contents/{manifest_path}?ref={sha}": {
            "type": "file",
            "path": manifest_path,
            "encoding": "base64",
            "content": base64.b64encode(json.dumps(manifest).encode()).decode(),
        },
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

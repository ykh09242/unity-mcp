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
    monkeypatch.setattr(verifier, "public_package", lambda release, remote, **kwargs: sha)
    monkeypatch.setattr(
        verifier, "verify_archives", lambda release, *_, **kwargs: {"assets": release["assets"]}
    )
    command = ["check_published_upm_tag.py"]
    monkeypatch.setattr(sys, "argv", command + ["--capture-current"])
    assert verifier.main() == 0
    receipt = tmp_path / "current-upm-tag.json"
    receipt.write_text(
        json.dumps({"tag": tag, "release_id": 42, "package_commit": sha, "archive_mode": "inspect"})
    )
    monkeypatch.setattr(
        sys,
        "argv",
        command + ["--archives", "--upm-resources", ".", "--unity-version", "6000.0.69f1"],
    )
    with pytest.raises(SystemExit, match="checked tag provenance"):
        verifier.main()
    receipt.write_text(
        json.dumps({"tag": tag, "release_id": 42, "package_commit": sha, "archive_mode": "install"})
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


@pytest.mark.parametrize(
    "variant,expected_attempt",
    [
        ("both succeeded", 1),
        ("first failed", 2),
        ("first expired", 2),
        ("changed on retry", 2),
        ("only unrelated or expired", None),
    ],
)
def test_current_archive_comparison_uses_earliest_successful_publication_receipt(
    variant, expected_attempt
):
    release = {"id": 42, "published_at": "2026-12-01T00:00:00Z"}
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
    api = f"repos/{REPOSITORY}/actions"
    workflow = "published-upm-tag.yml"
    run = {
        "id": 10,
        "run_number": 2,
        "event": "release",
        "path": f".github/workflows/{workflow}",
        "repository": {"full_name": REPOSITORY},
        "head_sha": proof["package_commit"],
    }
    artifacts = [
        {
            "id": 20 + attempt,
            "name": f"published-archives-42-attempt-{attempt}",
            "expired": variant == "only unrelated or expired"
            or (variant == "first expired" and attempt == 1),
            "size_in_bytes": len(body.getvalue()),
        }
        for attempt in (2, 1)
    ]
    artifacts.append(
        dict(artifacts[0], id=90, name="published-archives-43-attempt-1", expired=False)
    )
    runs = [
        run,
        dict(run, id=5, run_number=1, event="workflow_dispatch"),
        dict(run, id=4, run_number=0, path=".github/workflows/other.yml"),
    ]
    replies = {
        f"{api}/workflows/{workflow}/runs?event=release&created=%3E%3D2026-12-01&per_page=100&page=1": json.dumps(
            {"total_count": len(runs), "workflow_runs": runs}
        ),
        f"{api}/runs/10/artifacts?per_page=100&page=1": json.dumps(
            {"total_count": len(artifacts), "artifacts": artifacts}
        ),
    }
    if expected_attempt:
        jobs = [
            {
                "id": 50 + attempt,
                "run_attempt": attempt,
                "run_id": 10,
                "head_sha": run["head_sha"],
                "status": "completed",
                "name": "Install and probe the exact uploaded UPM and wheel",
                "conclusion": "failure"
                if attempt == 1 and variant in {"first failed", "changed on retry"}
                else "success",
                "steps": [
                    {
                        "name": "Retain exact asset digests and installation proof",
                        "conclusion": "success",
                    }
                ],
            }
            for attempt in (1, 2)
        ]
        replies[f"{api}/runs/10/jobs?filter=all&per_page=10&page=1"] = json.dumps(
            {"total_count": len(jobs), "jobs": jobs}
        )
        replies[f"{api}/artifacts/{20 + expected_attempt}/zip"] = body.getvalue()
    if variant == "changed on retry":
        proof["sha256sums_digest"] = "e" * 64
        with pytest.raises(
            EvidenceError, match="sha256sums_digest differs from publication run 10 attempt 2"
        ):
            verifier.compare_publication_receipt(release, proof, fetch=replies.__getitem__)
    else:
        result = verifier.compare_publication_receipt(release, proof, fetch=replies.__getitem__)
        if expected_attempt:
            assert result == {
                "status": "matched",
                "run_id": 10,
                "attempt": expected_attempt,
                "artifact_id": 20 + expected_attempt,
            }
        else:
            assert result == {"status": "publication receipt unavailable"}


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
    install = next(step for step in job["steps"] if step.get("id") == "install")
    assert (
        install["if"]
        == "success() && (github.event_name == 'release' || (steps.current_tag.outcome == 'success' && steps.current_tag.outputs.archive_mode == 'install'))"
    )
    assert job["steps"].index(install) > next(
        index for index, step in enumerate(job["steps"]) if step.get("id") == "current_tag"
    )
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
        "published_at": "2026-12-03T00:00:00Z",
        "body": f"""Package release

<!-- release-evidence:start -->
| Component | Version | Immutable input |
| --- | --- | --- |
| Unity package | 1.0.0 | [{commit}]({BASE}/commit/{commit}) |

| Capability / scope | Component | Verification kind | Actual result | Tested input | Evidence |
<!-- release-evidence:end -->
""",
    }


def test_published_v270_against_actual_full_git_history():
    repo = Path(__file__).resolve().parents[2]
    if git(repo, "rev-parse", "--is-shallow-repository") == "true":
        pytest.skip("This historical integration case needs the release verifier's full checkout")
    tag = "ykh09242-v2.7.0"
    revision = "a5137b80554abf8393429b4c62ee87e387134f88"
    release = dict(release_fixture(tag, revision), published_at="2026-11-30T01:34:07Z")
    proof = verify_release(
        release,
        remote=repo.as_uri(),
        manual_repo=repo,
        fetch=lambda _: pytest.fail("Unexpected modern qualification request"),
    )
    assert proof["archive_mode"] == "install"
    assert proof["package_commit"] == revision
    assert (
        proof["trusted_selection"]
        == f"f8da352c4a55b1ff09850678b9c36a71c3943357:{verifier.STABLE_SELECTION}"
    )
    assert "qualified_commit" not in proof


def test_historical_manual_check_requires_a_trusted_selection_before_install(history, monkeypatch):
    repo, _, old = history
    tag = "ykh09242-v2.7.0"
    git(repo, "tag", tag, old)
    # The modern qualification contract begins after this published revision.
    monkeypatch.setenv("GIT_COMMITTER_DATE", "2026-12-01T12:00:00Z")
    put(repo, QUALIFICATION, "jobs:\n  compile:\n    runs-on: ubuntu-latest\n")
    modern = commit(repo)
    release = dict(release_fixture(tag, old), published_at="2026-11-30T01:34:07Z")

    def verify(metadata):
        return verify_release(
            metadata, remote=repo.as_uri(), manual_repo=repo, fetch=provider(old, legacy=True)
        )

    assert verify(release)["archive_mode"] == "inspect"
    put(repo, verifier.STABLE_SELECTION, json.dumps({"tag": tag, "package_commit": old}))
    record = commit(repo)
    verified = verify(release)
    assert verified["archive_mode"] == "install"
    assert verified["qualification_policy_commit"] == modern
    assert verified["trusted_selection"] == f"{record}:{verifier.STABLE_SELECTION}"
    assert "qualified_commit" not in verified
    without_claim = verify(dict(release, body="Historical notes"))
    assert without_claim["archive_mode"] == "inspect"
    assert without_claim["release_evidence"] == "package claim not recorded"
    with pytest.raises(EvidenceError, match="release evidence block"):
        verify(dict(release, body="", published_at="2026-12-02T00:00:00Z"))
    with pytest.raises(EvidenceError, match="public Windows UPM"):
        verify(dict(release, published_at="2026-12-02T00:00:00Z"))
    with pytest.raises(EvidenceError, match="public Windows UPM"):
        verify_release(release, remote=repo.as_uri(), fetch=provider(old, legacy=True))
    git(repo, "tag", "-f", tag, modern)
    with pytest.raises(EvidenceError, match="recorded stable package"):
        verify(dict(release_fixture(tag, modern), published_at=release["published_at"]))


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
        "qualification_completed_at": "2026-12-02T00:30:00+00:00",
        "published_at": "2026-12-03T00:00:00+00:00",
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


@pytest.mark.parametrize(
    "gate_completed_at,accepted",
    [
        ("2026-12-02T23:59:59Z", True),
        ("2026-12-03T09:00:00+09:00", True),
        ("2026-12-03T00:00:01Z", False),
        ("2026-12-03T00:00:00", False),
        (None, False),
    ],
)
def test_publication_requires_a_timed_gate_success_by_publication(
    history, gate_completed_at, accepted
):
    # Given: the stable tag and all exact-SHA checks match; the gate time varies.
    repo, _, sha = history
    tag = "ykh09242-v1.0.0"
    git(repo, "tag", tag, sha)
    arguments = {
        "remote": repo.as_uri(),
        "fetch": provider(sha, gate_changes={"completed_at": gate_completed_at}),
    }

    # When/Then: historical proof only admits a gate complete by publication.
    if accepted:
        assert verify_release(release_fixture(tag, sha), **arguments)["qualified_commit"] == sha
    else:
        with pytest.raises(EvidenceError, match="completed by publication"):
            verify_release(release_fixture(tag, sha), **arguments)


def test_current_dispatch_records_later_gate_success_at_its_actual_time(history, monkeypatch):
    # Given: the release uses the modern contract and its qualification completed a day later.
    repo, _, _ = history
    monkeypatch.setenv("GIT_COMMITTER_DATE", "2026-12-02T12:00:00Z")
    put(repo, QUALIFICATION, "jobs:\n  compile:\n    runs-on: ubuntu-latest\n")
    sha = commit(repo)
    tag = "ykh09242-v1.0.0"
    git(repo, "tag", tag, sha)
    release = release_fixture(tag, sha)

    # When: an operator dispatches a current-state verification.
    proof = verify_release(
        release,
        remote=repo.as_uri(),
        manual_repo=repo,
        fetch=provider(sha, gate_changes={"completed_at": "2026-12-04T00:00:00Z"}),
    )

    # Then: the current proof records the later completion alongside the original publication.
    assert (proof["qualification_completed_at"], proof["published_at"]) == (
        "2026-12-04T00:00:00+00:00",
        "2026-12-03T00:00:00+00:00",
    )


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
    sha,
    *,
    gate_changes=None,
    final_attempt=2,
    windows_jobs=None,
    compile_jobs=None,
    legacy=False,
    earlier_gates=(),
    run_changes=None,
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
        "completed_at": f"2026-12-{final_attempt:02}T00:30:00Z",
        **(gate_changes or {}),
    }
    windows = [windows_job(sha, final_attempt, 456)] if windows_jobs is None else windows_jobs
    if compile_jobs is None:
        compile_jobs = [
            compile_job(sha, version, final_attempt, 600 + index)
            for index, version in enumerate(COMPILE_VERSIONS)
        ]
    run.update(run_changes or {})
    jobs = [gate] if legacy else [gate, *earlier_gates, *windows, *compile_jobs]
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
        f"{base}/workflows/release-qualification.yml/runs?head_sha={sha}&branch=beta&per_page=100": {
            "workflow_runs": [run]
        },
        f"{base}/runs/123/attempts/{final_attempt}/jobs?per_page=100": {
            "jobs": [job for job in jobs if job["run_attempt"] == final_attempt]
        },
        **{
            f"{base}/runs/123/jobs?filter=all&per_page=10&page={start // 10 + 1}": {
                "total_count": len(jobs),
                "jobs": jobs[start : start + 10],
            }
            for start in range(0, len(jobs), 10)
        },
    }

    def fetch(endpoint):
        return json.dumps(responses[endpoint]).encode()

    return fetch


@pytest.mark.parametrize("latest", ["success", "failure"])
@pytest.mark.parametrize("stale_list", [False, True])
def test_prepublication_gate_survives_later_rerun(latest, stale_list):
    from datetime import datetime, timezone

    sha = "a" * 40
    earlier = actions_job(
        sha,
        2,
        998,
        "Require complete release qualification",
        ["Require every exact-SHA evidence job"],
    )
    original = provider(
        sha,
        final_attempt=4,
        earlier_gates=[earlier],
        gate_changes={"conclusion": latest},
        run_changes={"conclusion": latest},
        windows_jobs=[windows_job(sha, 2, 501)],
        compile_jobs=[compile_job(sha, v, 2, 600 + i) for i, v in enumerate(COMPILE_VERSIONS)],
    )
    initial_read = True

    def fetch(endpoint):
        nonlocal initial_read
        body = original(endpoint)
        if stale_list and initial_read and "/workflows/" in endpoint:
            initial_read = False
            rows = json.loads(body)
            rows["workflow_runs"][0]["run_attempt"] = 2
            return json.dumps(rows).encode()
        return body

    proof = qualification_run(
        sha, completed_by=datetime(2026, 12, 3, tzinfo=timezone.utc), fetch=fetch
    )
    assert proof.completed_at.day == 2


@pytest.mark.parametrize("drift", ["total", "older_jobs"])
@pytest.mark.parametrize("historical", [False, True])
def test_racing_pages_are_reloaded_for_qualification(drift, historical):
    from datetime import datetime, timezone

    sha = "a" * 40
    current = provider(sha, final_attempt=3)
    old = provider(sha, final_attempt=2)
    first_page_reads = 0

    def fetch(endpoint):
        nonlocal first_page_reads
        if "jobs?filter=all" in endpoint:
            if endpoint.endswith("page=1"):
                first_page_reads += 1
            if first_page_reads == 1:
                if drift == "older_jobs":
                    return old(endpoint)
                if endpoint.endswith("page=2"):
                    body = json.loads(current(endpoint))
                    body["total_count"] += 1
                    return json.dumps(body).encode()
        return current(endpoint)

    cutoff = datetime(2026, 12, 4, tzinfo=timezone.utc) if historical else None
    assert qualification_run(sha, completed_by=cutoff, fetch=fetch).completed_at.day == 3
    assert first_page_reads == 2

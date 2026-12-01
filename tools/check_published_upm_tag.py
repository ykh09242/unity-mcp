"""Verify the published fork UPM tag against the package's completed qualification."""

import json
import os
import re
import subprocess
from pathlib import Path

from check_release_evidence import (
    BASE,
    COMPONENT_HEADER,
    END,
    START,
    EvidenceError,
    link,
    require,
    table,
)
from ci_job_history import same_successful_execution
from ci_test_performance import github_api
from fork_release_tag import REMOTE, resolve_stable_tag

REPOSITORY = "ykh09242/unity-mcp"
QUALIFICATION = ".github/workflows/release-qualification.yml"
QUALIFICATION_GATE = "Require complete release qualification"
WINDOWS_JOB = "Cold Windows UPM install from public HTTPS"
WINDOWS_STEPS = frozenset(
    {
        "Verify immutable beta revision",
        "Provision signed Windows Editor",
        "Stage clean project with the public UPM URL",
        "Import public HTTPS package and require native tests",
        "Verify locked direct Git dependency at the public URL and exact SHA",
    }
)


def claimed_package_commit(notes: str) -> str:
    require(
        len(notes) <= 1024 * 1024 and notes.count(START) == notes.count(END) == 1,
        "Expected one published release evidence block",
    )
    body, separator, _ = notes.partition(START)[2].partition(END)
    require(bool(separator), "Published release evidence markers are out of order")
    sections = re.split(r"\n\s*\n", body.strip())
    require(len(sections) == 2, "Expected the component and verification tables")
    components = table(sections[0].splitlines(), COMPONENT_HEADER)
    packages = [row for row in components if row[0] == "Unity package"]
    require(len(packages) == 1, "Expected one published Unity package input")
    label, url = link(packages[0][2])
    require(
        re.fullmatch(r"[0-9a-f]{40}", label) is not None and url == f"{BASE}/commit/{label}",
        "Published Unity package input must be the full fork commit",
    )
    return label


def all_run_jobs(url: str, fetch) -> list[dict]:
    """Fetch the complete Actions job inventory, including earlier executions."""
    jobs: list[dict] = []
    ids: set[int] = set()
    total = None
    for page in range(1, 51):
        data = json.loads(fetch(f"{url}/jobs?filter=all&per_page=10&page={page}"))
        count, batch = data["total_count"], data["jobs"]
        require(
            type(count) is int
            and 0 <= count <= 500
            and total in (None, count)
            and isinstance(batch, list)
            and len(batch) == min(10, count - len(jobs)),
            "Incomplete public Windows UPM job inventory",
        )
        total = count
        for job in batch:
            job_id = job["id"]
            require(
                type(job_id) is int and job_id > 0 and job_id not in ids,
                "Invalid or duplicate public Windows UPM job inventory identity",
            )
            ids.add(job_id)
            jobs.append(job)
        if len(jobs) == total:
            return jobs
    raise EvidenceError("Public Windows UPM job inventory exceeds limit")


def successful_job(job: dict, run_id: int, sha: str, required_steps: frozenset[str]) -> bool:
    if (
        job["run_id"] != run_id
        or job["head_sha"] != sha
        or job["status"] != "completed"
        or job["conclusion"] != "success"
    ):
        return False
    passed = {step["name"] for step in job["steps"] if step["conclusion"] == "success"}
    return required_steps <= passed


def latest_windows_install(jobs: list[dict], run_id: int, attempt: int, sha: str) -> dict | None:
    by_attempt: dict[int, list[dict]] = {}
    for job in jobs:
        if job["name"].rsplit(" / ", 1)[-1] == WINDOWS_JOB:
            number = job["run_attempt"]
            if type(number) is not int or not 0 < number <= attempt:
                return None
            by_attempt.setdefault(number, []).append(job)

    earlier_successes: list[dict] = []
    latest = None
    for _, rows in sorted(by_attempt.items()):
        successes = [job for job in rows if successful_job(job, run_id, sha, WINDOWS_STEPS)]
        actual = successes[0] if len(rows) == 1 and successes else None
        if actual is None or not any(
            same_successful_execution(actual, earlier) for earlier in earlier_successes
        ):
            # A rerun can carry a success with a fresh job ID. Such a row does not
            # replace a later execution's failed, skipped or ambiguous result.
            latest = actual
        earlier_successes.extend(successes)
    return latest


def qualification_run(sha: str, *, fetch=github_api) -> tuple[int, int, int, int]:
    base = f"repos/{REPOSITORY}/actions"
    runs = json.loads(
        fetch(
            f"{base}/workflows/release-qualification.yml/runs"
            f"?head_sha={sha}&branch=beta&status=success&per_page=100"
        )
    )["workflow_runs"]
    for run in runs:
        if (
            run["head_sha"] != sha
            or run["head_branch"] != "beta"
            or run["head_repository"]["full_name"] != REPOSITORY
            or run["path"].split("@", 1)[0] != QUALIFICATION
            or run["event"] not in {"push", "workflow_dispatch"}
            or run["status"] != "completed"
            or run["conclusion"] != "success"
        ):
            continue
        run_id, attempt = run["id"], run["run_attempt"]
        if type(run_id) is not int or type(attempt) is not int or min(run_id, attempt) < 1:
            continue
        jobs = all_run_jobs(f"{base}/runs/{run_id}", fetch)
        gates = [
            job
            for job in jobs
            if job["run_attempt"] == attempt
            and job["name"].rsplit(" / ", 1)[-1] == QUALIFICATION_GATE
        ]
        if len(gates) != 1 or not successful_job(
            gates[0], run_id, sha, frozenset({"Require every exact-SHA evidence job"})
        ):
            continue
        windows = latest_windows_install(jobs, run_id, attempt, sha)
        if windows:
            return run_id, attempt, windows["run_attempt"], windows["id"]
    raise EvidenceError(
        f"No successful exact beta qualification with public Windows UPM evidence found for {sha}"
    )


def verify_release(release: dict, *, remote: str = REMOTE, fetch=github_api) -> dict:
    require(
        release["draft"] is False and release["prerelease"] is False and release["published_at"],
        "Expected a published stable release",
    )
    tag = release["tag_name"]
    expected = claimed_package_commit(release["body"])
    actual = resolve_stable_tag(tag, remote=remote)
    require(
        actual == expected,
        f"Public Git tag {tag} resolves to {actual}, but release evidence specifies {expected}",
    )
    run_id, attempt, windows_attempt, windows_job_id = qualification_run(expected, fetch=fetch)
    return {
        "tag": tag,
        "package_commit": actual,
        "qualified_commit": expected,
        "qualification_run_id": run_id,
        "qualification_run_attempt": attempt,
        "windows_upm_job_id": windows_job_id,
        "windows_upm_attempt": windows_attempt,
        "upm_url": f"{REMOTE}?path=/MCPForUnity#{tag}",
    }


def main() -> int:
    try:
        event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_bytes())
        require(event["action"] == "published", "Expected a published release event")
        require(event["repository"]["full_name"] == REPOSITORY, "Expected the canonical fork")
        proof = verify_release(event["release"])
        payload = json.dumps(proof, indent=2) + "\n"
        Path("published-upm-tag.json").write_text(payload, encoding="utf-8")
        run = f"{BASE}/actions/runs/{proof['qualification_run_id']}"
        with Path(os.environ["GITHUB_STEP_SUMMARY"]).open("a", encoding="utf-8") as summary:
            summary.write(
                f"Public UPM tag `{proof['tag']}` resolves to qualified package commit "
                f"`{proof['package_commit']}`. "
                f"[Qualification attempt]({run}/attempts/{proof['qualification_run_attempt']}) "
                f"and [public Windows UPM job from attempt {proof['windows_upm_attempt']}]"
                f"({run}/job/{proof['windows_upm_job_id']}).\n"
            )
        print(payload, end="")
    except (
        EvidenceError,
        OSError,
        ValueError,
        KeyError,
        TypeError,
        subprocess.SubprocessError,
    ) as error:
        raise SystemExit(f"Published UPM tag verification failed: {error}") from error
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

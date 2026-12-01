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


def successful_job(jobs: list[dict], name: str, required_steps: frozenset[str]) -> dict | None:
    matches = [job for job in jobs if job["name"].rsplit(" / ", 1)[-1] == name]
    if len(matches) != 1:
        return None
    job = matches[0]
    if job["status"] != "completed" or job["conclusion"] != "success":
        return None
    passed = {step["name"] for step in job["steps"] if step["conclusion"] == "success"}
    return job if required_steps <= passed else None


def qualification_run(sha: str, *, fetch=github_api) -> tuple[int, int, int]:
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
        jobs = json.loads(fetch(f"{base}/runs/{run_id}/attempts/{attempt}/jobs?per_page=100"))[
            "jobs"
        ]
        matching = [
            job
            for job in jobs
            if job["run_id"] == run_id and job["run_attempt"] == attempt and job["head_sha"] == sha
        ]
        if not successful_job(
            matching, QUALIFICATION_GATE, frozenset({"Require every exact-SHA evidence job"})
        ):
            continue
        windows = successful_job(matching, WINDOWS_JOB, WINDOWS_STEPS)
        if windows and type(windows["id"]) is int and windows["id"] > 0:
            return run_id, attempt, windows["id"]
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
    run_id, attempt, windows_job_id = qualification_run(expected, fetch=fetch)
    return {
        "tag": tag,
        "package_commit": actual,
        "qualified_commit": expected,
        "qualification_run_id": run_id,
        "qualification_run_attempt": attempt,
        "windows_upm_job_id": windows_job_id,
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
                f"and [public Windows UPM job]({run}/job/{proof['windows_upm_job_id']}).\n"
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

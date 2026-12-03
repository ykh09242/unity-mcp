"""Verify the published fork UPM tag against the package's completed qualification."""

import argparse
import base64
import json
import os
import re
import subprocess
from datetime import UTC, datetime
from io import BytesIO
from pathlib import Path
from zipfile import BadZipFile, ZipFile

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
from fork_release_tag import REMOTE, STABLE_TAG, resolve_stable_tag
from published_archives import verify_archives
from unity_ci import parse_manifest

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
            "Incomplete qualification job inventory",
        )
        total = count
        for job in batch:
            job_id = job["id"]
            require(
                type(job_id) is int and job_id > 0 and job_id not in ids,
                "Invalid or duplicate qualification job inventory identity",
            )
            ids.add(job_id)
            jobs.append(job)
        if len(jobs) == total:
            return jobs
    raise EvidenceError("Qualification job inventory exceeds limit")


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


def latest_execution(
    jobs: list[dict], run_id: int, attempt: int, sha: str, required_steps: frozenset[str]
) -> dict | None:
    by_attempt: dict[int, list[dict]] = {}
    for job in jobs:
        number = job["run_attempt"]
        if type(number) is not int or not 0 < number <= attempt:
            return None
        by_attempt.setdefault(number, []).append(job)

    earlier_successes: list[dict] = []
    latest = None
    for _, rows in sorted(by_attempt.items()):
        successes = [job for job in rows if successful_job(job, run_id, sha, required_steps)]
        actual = successes[0] if len(rows) == 1 and successes else None
        if actual is None or not any(
            same_successful_execution(actual, earlier) for earlier in earlier_successes
        ):
            # A rerun can carry a success with a fresh job ID. Such a row does not
            # replace a later execution's failed, skipped or ambiguous result.
            latest = actual
        earlier_successes.extend(successes)
    return latest


def compile_jobs(sha: str, fetch) -> dict[str, frozenset[str]]:
    # The trusted verifier may be newer than the published package's version matrix.
    path = "tools/unity-versions.json"
    file = json.loads(fetch(f"repos/{REPOSITORY}/contents/{path}?ref={sha}"))
    require(
        file["type"] == "file" and file["path"] == path and file["encoding"] == "base64",
        "Expected the receiving commit's Unity compile manifest",
    )
    manifest = parse_manifest(json.loads(base64.b64decode(file["content"])))
    return {
        f"compile / Compile {row.channel} Unity {row.id} (win/osx/linux)": frozenset(
            {
                "Record checked candidate",
                f"Compile [compile:{row.id}:main]",
                f"Compile result at {sha}",
            }
        )
        for row in manifest.versions
    }


def qualification_run(sha: str, *, fetch=github_api) -> tuple[int, int, int, int, dict]:
    base = f"repos/{REPOSITORY}/actions"
    expected = compile_jobs(sha, fetch)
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
        windows = latest_execution(
            [job for job in jobs if job["name"].rsplit(" / ", 1)[-1] == WINDOWS_JOB],
            run_id,
            attempt,
            sha,
            WINDOWS_STEPS,
        )
        if not windows:
            continue
        compiled = {}
        for name, steps in expected.items():
            row = latest_execution(
                [job for job in jobs if job["name"] == name], run_id, attempt, sha, steps
            )
            if row:
                compiled[name] = {"job_id": row["id"], "attempt": row["run_attempt"]}
        if len(compiled) == len(expected):
            return run_id, attempt, windows["run_attempt"], windows["id"], compiled
    raise EvidenceError(
        f"No successful exact beta qualification with public Windows UPM and complete compile evidence found for {sha}"
    )


def public_package(release: dict, remote: str) -> str:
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
    return actual


def verify_release(release: dict, *, remote: str = REMOTE, fetch=github_api) -> dict:
    expected = public_package(release, remote)
    tag = release["tag_name"]
    run_id, attempt, windows_attempt, windows_job_id, compiled = qualification_run(
        expected, fetch=fetch
    )
    return {
        "tag": tag,
        "package_commit": expected,
        "qualified_commit": expected,
        "qualification_run_id": run_id,
        "qualification_run_attempt": attempt,
        "compile_jobs": compiled,
        "windows_upm_job_id": windows_job_id,
        "windows_upm_attempt": windows_attempt,
        "upm_url": f"{REMOTE}?path=/MCPForUnity#{tag}",
    }


def current_release(tag, *, fetch=github_api):
    require(
        isinstance(tag, str) and STABLE_TAG.fullmatch(tag), "Expected a stable fork release tag"
    )
    release = json.loads(fetch(f"repos/{REPOSITORY}/releases/tags/{tag}"))
    require(
        release["tag_name"] == tag
        and release["draft"] is False
        and release["prerelease"] is False
        and release["published_at"]
        and type(release["id"]) is int
        and release["id"] > 0,
        "Expected the requested published stable release",
    )
    return release


def compare_publication_receipt(release, proof, *, fetch=github_api):
    """Compare to the original event's first-attempt archive receipt while GitHub retains it."""
    api = f"repos/{REPOSITORY}/actions"
    name = f"published-archives-{release['id']}-attempt-1"
    inventory = json.loads(fetch(f"{api}/artifacts?name={name}&per_page=100"))
    require(inventory["total_count"] == len(inventory["artifacts"]), "Incomplete receipt inventory")
    comparison = {"status": "first-attempt receipt unavailable"}
    for artifact in inventory["artifacts"]:
        if artifact["name"] != name or artifact["expired"]:
            continue
        run_id = artifact["workflow_run"]["id"]
        run = json.loads(fetch(f"{api}/runs/{run_id}"))
        if (run["event"], run["path"].split("@")[0], run["repository"]["full_name"]) != (
            "release",
            ".github/workflows/published-upm-tag.yml",
            REPOSITORY,
        ):
            continue
        require(0 < artifact["size_in_bytes"] <= 1024**2, "Unexpected receipt archive size")
        with ZipFile(BytesIO(fetch(f"{api}/artifacts/{artifact['id']}/zip"))) as archive:
            [member] = archive.infolist()
            require(
                member.filename == "published-archives.json" and member.file_size <= 1024**2,
                "Unexpected publication receipt",
            )
            original = json.loads(archive.read(member))
        for field in ("tag", "package_commit", "server_commit", "sha256sums_digest", "assets"):
            require(
                original[field] == proof[field],
                f"Current {field} differs from publication run {run_id}",
            )
        require(comparison["status"] != "matched", "Multiple publication receipts for this release")
        comparison = {"status": "matched", "run_id": run_id, "artifact_id": artifact["id"]}
    return comparison


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--archives", action="store_true", help="Install and probe the public archives"
    )
    parser.add_argument(
        "--upm-resources", type=Path, help="Unity Editor Data/Resources/PackageManager directory"
    )
    parser.add_argument(
        "--unity-version", help="Version of the installed Unity Package Manager's Editor"
    )
    parser.add_argument(
        "--capture-current", action="store_true", help="Read the dispatch tag from GitHub"
    )
    parser.add_argument(
        "--compare-current",
        action="store_true",
        help="Compare current archives to retained publication evidence",
    )
    args = parser.parse_args()
    try:
        event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_bytes())
        require(event["repository"]["full_name"] == REPOSITORY, "Expected the canonical fork")
        manual = os.environ.get("GITHUB_EVENT_NAME") == "workflow_dispatch"
        if manual:
            require(
                os.environ["GITHUB_REF"] == "refs/heads/beta", "Dispatch the trusted beta workflow"
            )
            snapshot = Path(os.environ["RUNNER_TEMP"]) / "current-upm-release.json"
            if args.capture_current:
                release = current_release(event["inputs"]["tag"])
                snapshot.write_text(json.dumps(release), encoding="utf-8")
                return 0
            release = json.loads(snapshot.read_bytes())
            require(release["tag_name"] == event["inputs"]["tag"], "Current snapshot tag differs")
            if args.compare_current:
                path = Path("current-archives.json")
                proof = json.loads(path.read_bytes())
                try:
                    proof["publication_comparison"] = compare_publication_receipt(release, proof)
                except EvidenceError as error:
                    proof["publication_comparison"] = {"status": "failed", "reason": str(error)}
                    path.write_text(json.dumps(proof, indent=2) + "\n", encoding="utf-8")
                    raise
                path.write_text(json.dumps(proof, indent=2) + "\n", encoding="utf-8")
                print(json.dumps(proof["publication_comparison"]))
                return 0
        else:
            require(
                event["action"] == "published"
                and not (args.capture_current or args.compare_current),
                "Expected a published release event",
            )
            release = event["release"]
        prefix = "current" if manual else "published"
        if args.archives:
            require(
                args.upm_resources and args.unity_version,
                "Specify --upm-resources and --unity-version",
            )
            proof = verify_archives(
                release,
                Path.cwd(),
                public_package(release, REMOTE),
                args.upm_resources.resolve(),
                args.unity_version,
            )
        else:
            proof = verify_release(release)
        if manual:
            proof.update(
                observation="current published state",
                release_id=release["id"],
                observed_at=datetime.now(UTC).isoformat(),
            )
        payload = json.dumps(proof, indent=2) + "\n"
        output = "archives" if args.archives else "upm-tag"
        Path(f"{prefix}-{output}.json").write_text(payload, encoding="utf-8")
        print(payload, end="")
        if args.archives:
            return 0
        run = f"{BASE}/actions/runs/{proof['qualification_run_id']}"
        with Path(os.environ["GITHUB_STEP_SUMMARY"]).open("a", encoding="utf-8") as summary:
            summary.write(
                f"Public UPM tag `{proof['tag']}` resolves to qualified package commit "
                f"`{proof['package_commit']}`. "
                f"[Qualification attempt]({run}/attempts/{proof['qualification_run_attempt']}) "
                f"and [public Windows UPM job from attempt {proof['windows_upm_attempt']}]"
                f"({run}/job/{proof['windows_upm_job_id']}).\n"
            )
    except (
        EvidenceError,
        BadZipFile,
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

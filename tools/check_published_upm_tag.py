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
from typing import NamedTuple
from zipfile import BadZipFile, ZipFile
import zlib

from check_release_evidence import (
    BASE,
    COMPONENT_HEADER,
    END,
    START,
    EvidenceError,
    committed,
    git,
    link,
    require,
    table,
)
from check_stable_install import STABLE_SELECTION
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


class QualifiedRun(NamedTuple):
    run_id: int
    attempt: int
    windows_attempt: int
    windows_job_id: int
    completed_at: datetime
    compile_jobs: dict


def utc_timestamp(value: object) -> datetime | None:
    if not isinstance(value, str):
        return None
    try:
        timestamp = datetime.fromisoformat(value)
        return timestamp.astimezone(UTC) if timestamp.utcoffset() is not None else None
    except (ValueError, OverflowError):
        return None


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


class JobInventoryChanged(EvidenceError):
    """The paginated listing no longer describes one inventory."""


def all_run_jobs(url: str, fetch) -> list[dict]:
    """Fetch the complete Actions job inventory, including earlier executions."""
    jobs: list[dict] = []
    ids: set[int] = set()
    total = None
    for page in range(1, 51):
        data = json.loads(fetch(f"{url}/jobs?filter=all&per_page=10&page={page}"))
        count, batch = data["total_count"], data["jobs"]
        if type(count) is int and 0 <= count <= 500 and total is not None and total != count:
            raise JobInventoryChanged("Incomplete qualification job inventory")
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
    jobs: list[dict],
    run_id: int,
    attempt: int,
    sha: str,
    required_steps: frozenset[str],
    *,
    completed_by: datetime | None = None,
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
        if actual is not None and latest is actual:
            earlier_successes.append(actual)
    if latest and completed_by is not None:
        finished = utc_timestamp(latest.get("completed_at"))
        if finished is None or finished > completed_by:
            return None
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


def qualification_run(
    sha: str, *, completed_by: datetime | None = None, fetch=github_api
) -> QualifiedRun:
    base = f"repos/{REPOSITORY}/actions"
    expected = compile_jobs(sha, fetch)
    status_filter = "" if completed_by is not None else "&status=success"
    inventory_url = (
        f"{base}/workflows/release-qualification.yml/runs"
        f"?head_sha={sha}&branch=beta{status_filter}&per_page=100"
    )

    def eligible(run):
        return (
            run["head_sha"] == sha
            and run["head_branch"] == "beta"
            and run["head_repository"]["full_name"] == REPOSITORY
            and run["path"].split("@", 1)[0] == QUALIFICATION
            and run["event"] in {"push", "workflow_dispatch"}
            and (
                completed_by is not None
                or run["status"] == "completed"
                and run["conclusion"] == "success"
            )
        )

    runs = json.loads(fetch(inventory_url))["workflow_runs"]
    for run in runs:
        if not eligible(run):
            continue
        run_id, attempt = run["id"], run["run_attempt"]
        if type(run_id) is not int or type(attempt) is not int or min(run_id, attempt) < 1:
            continue
        grouped_gates = {}
        for read in range(2):
            try:
                jobs = all_run_jobs(f"{base}/runs/{run_id}", fetch)
            except JobInventoryChanged:
                jobs = None
            numbers = [] if jobs is None else [job.get("run_attempt") for job in jobs]
            if any(type(number) is not int or number < 1 for number in numbers):
                break
            highest = max(numbers, default=0)
            if jobs is not None and (
                highest == attempt or read and completed_by is not None and 0 < highest < attempt
            ):
                break
            if read:
                jobs = None
                break
            fresh = [
                row
                for row in json.loads(fetch(inventory_url))["workflow_runs"]
                if row["id"] == run_id and eligible(row)
            ]
            if (
                len(fresh) != 1
                or type(fresh[0]["run_attempt"]) is not int
                or fresh[0]["run_attempt"] < max(attempt, highest)
            ):
                jobs = None
                break
            attempt = fresh[0]["run_attempt"]
        if jobs is None or any(
            type(number) is not int or not 0 < number <= attempt for number in numbers
        ):
            continue
        for job in jobs:
            if job["name"].rsplit(" / ", 1)[-1] == QUALIFICATION_GATE:
                grouped_gates.setdefault(job["run_attempt"], []).append(job)
        candidates = []
        for number, gates in grouped_gates.items():
            if (completed_by is None and number != attempt) or len(gates) != 1:
                continue
            gate = gates[0]
            finished = utc_timestamp(gate.get("completed_at"))
            if (
                not successful_job(
                    gate, run_id, sha, frozenset({"Require every exact-SHA evidence job"})
                )
                or finished is None
            ):
                continue
            if completed_by is None or finished <= completed_by:
                candidates.append((finished, -number))
        for completed_at, negative_number in sorted(candidates, reverse=True):
            number = -negative_number
            by_gate = [job for job in jobs if job["run_attempt"] <= number]

            cutoff = completed_at if completed_by is not None else None
            windows = latest_execution(
                [job for job in by_gate if job["name"].rsplit(" / ", 1)[-1] == WINDOWS_JOB],
                run_id,
                number,
                sha,
                WINDOWS_STEPS,
                completed_by=cutoff,
            )
            if not windows:
                continue
            compiled = {}
            for name, steps in expected.items():
                row = latest_execution(
                    [job for job in by_gate if job["name"] == name],
                    run_id,
                    number,
                    sha,
                    steps,
                    completed_by=cutoff,
                )
                if row:
                    compiled[name] = {"job_id": row["id"], "attempt": row["run_attempt"]}
            if len(compiled) == len(expected):
                return QualifiedRun(
                    run_id, number, windows["run_attempt"], windows["id"], completed_at, compiled
                )
    deadline = f" completed by publication at {completed_by.isoformat()}" if completed_by else ""
    raise EvidenceError(
        f"No successful exact beta qualification with public Windows UPM and complete compile evidence found for {sha}{deadline}"
    )


def public_package(release: dict, remote: str, *, allow_unrecorded=False) -> str:
    require(
        release["draft"] is False and release["prerelease"] is False and release["published_at"],
        "Expected a published stable release",
    )
    tag = release["tag_name"]
    notes = release.get("body") or ""
    actual = resolve_stable_tag(tag, remote=remote)
    if allow_unrecorded and START not in notes and END not in notes:
        return actual
    expected = claimed_package_commit(notes)
    require(
        actual == expected,
        f"Public Git tag {tag} resolves to {actual}, but release evidence specifies {expected}",
    )
    return actual


def legacy_observation(repo, release, revision):
    tag = release["tag_name"]
    selection = None
    records = (
        git(
            repo,
            "log",
            "--first-parent",
            "--reverse",
            "--diff-filter=AM",
            "--format=%H",
            "HEAD",
            "--",
            STABLE_SELECTION,
        )
        .decode()
        .splitlines()
    )
    for commit in records:
        record = json.loads(committed(repo, commit, STABLE_SELECTION))
        if record["tag"] == tag:
            require(
                revision == record["package_commit"],
                "Public tag differs from the recorded stable package",
            )
            selection = selection or f"{commit}:{STABLE_SELECTION}"
    # The compile matrix was the last addition to the current release qualification contract.
    history = (
        git(
            repo,
            "log",
            "--first-parent",
            "--reverse",
            "--format=%H %ct",
            "-G",
            "^  compile:$",
            "HEAD",
            "--",
            QUALIFICATION,
        )
        .decode()
        .splitlines()
    )
    require(history, "Missing beta qualification policy history")
    boundary, timestamp = history[0].split()
    if datetime.fromisoformat(release["published_at"]).timestamp() >= int(timestamp):
        return None
    if (
        git(repo, "merge-base", boundary, revision).decode().strip() != revision
        or boundary == revision
    ):
        return None

    proof = {
        "tag": tag,
        "package_commit": revision,
        "upm_url": f"{REMOTE}?path=/MCPForUnity#{tag}",
        "qualification_status": "predates the current compile and public Windows UPM qualification contract",
        "qualification_policy_commit": boundary,
        "archive_mode": "inspect",
    }
    notes = release.get("body") or ""
    if START not in notes and END not in notes:
        proof["release_evidence"] = "package claim not recorded"
    elif selection:
        proof.update(trusted_selection=selection, archive_mode="install")
    return proof


def verify_release(
    release: dict, *, remote: str = REMOTE, fetch=github_api, manual_repo: Path | None = None
) -> dict:
    published_at = utc_timestamp(release["published_at"])
    if published_at is None:
        raise EvidenceError("Expected a timezone-aware release publication time")
    expected = public_package(release, remote, allow_unrecorded=manual_repo is not None)
    tag = release["tag_name"]
    if manual_repo is not None:
        legacy = legacy_observation(manual_repo, release, expected)
        if legacy is not None:
            return legacy
        require(START in (release.get("body") or ""), "Expected a published release evidence block")
    run = qualification_run(
        expected, completed_by=published_at if manual_repo is None else None, fetch=fetch
    )
    return {
        "tag": tag,
        "package_commit": expected,
        "qualified_commit": expected,
        "published_at": published_at.isoformat(),
        "qualification_run_id": run.run_id,
        "qualification_run_attempt": run.attempt,
        "qualification_completed_at": run.completed_at.isoformat(),
        "compile_jobs": run.compile_jobs,
        "windows_upm_job_id": run.windows_job_id,
        "windows_upm_attempt": run.windows_attempt,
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


def publication_inventory(endpoint, key, fetch):
    items = []
    separator = "&" if "?" in endpoint else "?"
    for page in range(1, 11):
        data = json.loads(fetch(f"{endpoint}{separator}per_page=100&page={page}"))
        items.extend(data[key])
        if len(items) == data["total_count"]:
            require(
                len({row["id"] for row in items}) == len(items), "Duplicate publication inventory"
            )
            return items
        require(len(data[key]) == 100, "Incomplete publication inventory")
    raise EvidenceError("Publication inventory exceeds limit")


def retained_publication_receipt(release, fetch):
    api = f"repos/{REPOSITORY}/actions"
    workflow = "published-upm-tag.yml"
    day = datetime.fromisoformat(release["published_at"]).date().isoformat()
    runs = publication_inventory(
        f"{api}/workflows/{workflow}/runs?event=release&created=%3E%3D{day}", "workflow_runs", fetch
    )
    name = re.compile(rf"published-archives-{release['id']}-attempt-([1-9][0-9]*)")
    for run in sorted(runs, key=lambda row: row["run_number"]):
        if (run["event"], run["path"].split("@")[0], run["repository"]["full_name"]) != (
            "release",
            f".github/workflows/{workflow}",
            REPOSITORY,
        ):
            continue
        run_id = run["id"]
        url = f"{api}/runs/{run_id}"
        artifacts = publication_inventory(f"{url}/artifacts", "artifacts", fetch)
        candidates = {}
        for artifact in artifacts:
            match = name.fullmatch(artifact["name"])
            if match and not artifact["expired"]:
                attempt = int(match[1])
                require(
                    attempt not in candidates,
                    "Duplicate archive receipt for one publication attempt",
                )
                candidates[attempt] = artifact
        if candidates:
            jobs = all_run_jobs(url, fetch)
            for attempt, artifact in sorted(candidates.items()):
                if any(
                    job["run_attempt"] == attempt
                    and job["name"] == "Install and probe the exact uploaded UPM and wheel"
                    and successful_job(
                        job,
                        run_id,
                        run["head_sha"],
                        {"Retain exact asset digests and installation proof"},
                    )
                    for job in jobs
                ):
                    return run_id, attempt, artifact
    return None


def compare_publication_receipt(release, proof, *, fetch=github_api):
    retained = retained_publication_receipt(release, fetch)
    if retained is None:
        return {"status": "publication receipt unavailable"}
    run_id, attempt, artifact = retained
    require(0 < artifact["size_in_bytes"] <= 1024**2, "Unexpected receipt archive size")
    url = f"repos/{REPOSITORY}/actions/artifacts/{artifact['id']}/zip"
    with ZipFile(BytesIO(fetch(url))) as archive:
        members = archive.infolist()
        require(len(members) == 1, "Expected one publication receipt file")
        member = members[0]
        require(
            member.filename == "published-archives.json" and member.file_size <= 1024**2,
            "Unexpected publication receipt",
        )
        original = json.loads(archive.read(member))
    for field in ("tag", "package_commit", "server_commit", "sha256sums_digest", "assets"):
        require(
            original[field] == proof[field],
            f"Current {field} differs from publication run {run_id} attempt {attempt}",
        )
    return {
        "status": "matched",
        "run_id": run_id,
        "attempt": attempt,
        "artifact_id": artifact["id"],
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--archives", action="store_true", help="Install and probe the public archives"
    )
    parser.add_argument(
        "--inspect-only", action="store_true", help="Check archive bytes without installing"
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
        require(
            not args.inspect_only or (manual and args.archives),
            "Archive inspection requires a current-state dispatch",
        )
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
                except Exception as error:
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
                (manual and args.inspect_only) or (args.upm_resources and args.unity_version),
                "Specify --upm-resources and --unity-version",
            )
            revision = public_package(release, REMOTE, allow_unrecorded=args.inspect_only)
            if manual:
                receipt = json.loads(Path("current-upm-tag.json").read_bytes())
                require(
                    receipt["tag"] == release["tag_name"]
                    and receipt["release_id"] == release["id"]
                    and receipt["package_commit"] == revision
                    and (args.inspect_only or receipt.get("archive_mode", "install") == "install"),
                    "Current archive request differs from the checked tag provenance",
                )
            proof = verify_archives(
                release,
                Path.cwd(),
                revision,
                None if args.inspect_only else args.upm_resources.resolve(),
                args.unity_version,
                inspect_only=args.inspect_only,
            )
            if args.inspect_only:
                proof["installation_status"] = (
                    "not executed; historical release lacks complete trusted installation provenance"
                )
        else:
            proof = verify_release(release, manual_repo=Path.cwd() if manual else None)
            if manual:
                with Path(os.environ["GITHUB_OUTPUT"]).open("a", encoding="utf-8") as output:
                    output.write(f"archive_mode={proof.get('archive_mode', 'install')}\n")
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
        with Path(os.environ["GITHUB_STEP_SUMMARY"]).open("a", encoding="utf-8") as summary:
            if manual:
                summary.write(f"Current published state observed at `{proof['observed_at']}`.\n\n")
            if "qualification_status" in proof:
                summary.write(
                    f"Public tag `{proof['tag']}` resolves to `{proof['package_commit']}`. "
                    f"This release {proof['qualification_status']}. Archive check: {proof['archive_mode']}.\n"
                )
                return 0
            run = f"{BASE}/actions/runs/{proof['qualification_run_id']}"
            summary.write(
                f"Public UPM tag `{proof['tag']}` resolves to `{proof['package_commit']}`. "
                f"Its qualification gate completed at `{proof['qualification_completed_at']}`. "
                f"GitHub records publication at `{proof['published_at']}`. "
                f"[Qualification attempt]({run}/attempts/{proof['qualification_run_attempt']}) "
                f"and [public Windows UPM job from attempt {proof['windows_upm_attempt']}]"
                f"({run}/job/{proof['windows_upm_job_id']}).\n"
            )
    except (
        EvidenceError,
        BadZipFile,
        zlib.error,
        EOFError,
        RuntimeError,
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

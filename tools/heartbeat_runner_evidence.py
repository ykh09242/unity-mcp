"""Observe Apple Silicon runner admission and qualify exact-SHA heartbeat results."""

import json
import os
import subprocess
import sys
import time
from pathlib import Path

POOLS = {"macos_primary": "macos-26", "macos_fallback": "macos-15"}


def workflow_jobs():
    # "latest" includes retained jobs when only failed jobs were re-run for this run/SHA.
    run = f"repos/{os.environ['GITHUB_REPOSITORY']}/actions/runs/{os.environ['GITHUB_RUN_ID']}"
    response = subprocess.check_output(
        ["gh", "api", f"{run}/jobs?filter=latest&per_page=100"], text=True, timeout=10
    )
    return {job["name"]: job for job in json.loads(response)["jobs"]}


def has_runner(job):
    return bool(job.get("runner_id") or job.get("runner_name") or job.get("steps"))


def append(variable, message):
    with Path(os.environ[variable]).open("a", encoding="utf-8") as stream:
        print(message, file=stream)


def observe():
    pool = POOLS["macos_primary"]
    deadline = time.monotonic() + 120
    fallback = True
    while True:
        try:
            job = workflow_jobs().get(f"Heartbeat on {pool}", {})
        except (subprocess.SubprocessError, ValueError) as error:
            print(f"Runner status unavailable: {error}", flush=True)
            job = {}
        if has_runner(job):
            message = f"{pool} runner admission observed (job {job['id']})."
            fallback = False
            break
        if job.get("status") == "completed":
            message = f"{pool} job {job['id']} ended without runner evidence."
            break
        if time.monotonic() >= deadline:
            message = f"No {pool} runner admission was observed within two minutes."
            break
        time.sleep(10)
    if fallback:
        message += f" Requesting macos-15 for the same SHA `{os.environ['GITHUB_SHA']}`."
    append("GITHUB_STEP_SUMMARY", message)
    append("GITHUB_OUTPUT", f"fallback={str(fallback).lower()}")


def report():
    sha = os.environ["GITHUB_SHA"]
    needs = json.loads(os.environ["JOB_RESULTS"])
    passed = False
    failed = False
    lines = [f"### Apple Silicon heartbeat for `{sha}`", ""]
    for key, pool in POOLS.items():
        job = needs[key]
        result = job["result"]
        evidence = job.get("outputs", {})
        if result == "skipped" and key == "macos_fallback":
            lines.append(f"- {pool}: skipped.")
            continue
        if evidence.get("admitted") == "true":
            checked = evidence.get("checked_sha") or "unverified"
            coreclr = evidence.get("coreclr") or "unknown"
            mono = evidence.get("mono") or "unknown"
            lines.append(
                f"- {pool}: admitted, job {result}, checkout `{checked}`, "
                f"CoreCLR {coreclr}, Mono {mono}."
            )
            if result == "success" and checked == sha and coreclr == mono == "success":
                passed = True
            else:
                failed = True
            continue

        # A runner lost during a native test may never publish job outputs. Only a terminal
        # job with no runner or steps can be treated as an unavailable pool.
        try:
            record = workflow_jobs().get(f"Heartbeat on {pool}", {})
        except (subprocess.SubprocessError, ValueError):
            record = {}
        if (
            result in {"failure", "cancelled"}
            and record.get("status") == "completed"
            and not has_runner(record)
        ):
            lines.append(f"- {pool}: completed without runner admission evidence ({result}).")
        else:
            failed = True
            lines.append(f"- {pool}: missing native evidence ({result}, job {record.get('id')}).")
    if failed:
        verdict = "Native execution failed or its evidence could not be verified."
    elif passed:
        verdict = "Apple Silicon CoreCLR and Mono passed at the selected SHA."
    else:
        verdict = "No Apple Silicon runner provided native test results."
    append("GITHUB_STEP_SUMMARY", "\n".join([*lines, "", verdict]))
    if failed or not passed:
        raise SystemExit(verdict)


if __name__ == "__main__":
    {"observe": observe, "report": report}[sys.argv[1]]()

"""Select exact-SHA native evidence without depending on unassigned GitHub-hosted runners."""

import json
import os
import subprocess
import sys
import time
from pathlib import Path

ARM_WORKFLOW = ".github/workflows/heartbeat-publication-arm.yml"
POOLS = ("macos-26", "macos-15")
CORECLR = "Verify native ACLs and recovery with CoreCLR"
MONO = "Verify native ACLs and recovery with Mono"
READ_ERRORS = (OSError, subprocess.SubprocessError, ValueError, KeyError)


def api(endpoint):
    route = f"repos/{os.environ['GITHUB_REPOSITORY']}/actions/{endpoint}"
    response = subprocess.check_output(["gh", "api", route], text=True, timeout=12)
    return json.loads(response)


def find_run():
    # Repository-wide discovery works for workflows introduced on beta before they reach main.
    # REST indexes PR runs by head commit. Their display title carries the actual merge checkout.
    head = os.environ["EVENT_HEAD"]
    event = os.environ["GITHUB_EVENT_NAME"]
    title = f"Native heartbeat {os.environ['GITHUB_SHA']}"
    page = 1
    while True:
        runs = api(f"runs?event={event}&head_sha={head}&per_page=100&page={page}")["workflow_runs"]
        for run in runs:
            if run["path"] == ARM_WORKFLOW and run["display_title"] == title:
                return f"{run['id']}/attempts/{run['run_attempt']}"
        if len(runs) < 100:
            return ""
        page += 1


def jobs_for(run):
    return {job["name"]: job for job in api(f"runs/{run}/jobs")["jobs"]}


def native_state(job, sha):
    steps = {step["name"]: step.get("conclusion") for step in job.get("steps") or ()}
    admitted = (
        job.get("runner_id")
        or job.get("runner_name")
        or any(outcome in {"success", "failure"} for outcome in steps.values())
    )
    if not admitted:
        state = "unassigned" if job.get("status") == "completed" else "queued"
        detail = job.get("status", "job pending")
        if job.get("conclusion"):
            detail += f", {job['conclusion']}"
        if job.get("id"):
            detail += f", job {job['id']}"
        return state, f"no runner admission observed ({detail})"
    if job["status"] != "completed":
        return "running", "runner admitted; native checks in progress"
    required = ["Record runner admission", f"Verify checkout {sha}", CORECLR, MONO]
    detail = f"job {job['conclusion']}, checkout {steps.get(required[1])}, CoreCLR {steps.get(CORECLR)}, Mono {steps.get(MONO)}"
    passed = job["conclusion"] == "success" and all(steps.get(key) == "success" for key in required)
    return ("passed" if passed else "failed"), detail


def append(variable, message):
    with Path(os.environ[variable]).open("a", encoding="utf-8") as stream:
        print(message, file=stream)


def observe():
    run = f"{os.environ['GITHUB_RUN_ID']}/attempts/{os.environ['GITHUB_RUN_ATTEMPT']}"
    sha = os.environ["GITHUB_SHA"]
    deadline = time.monotonic() + 120
    while True:
        try:
            job = jobs_for(run).get("Heartbeat on macos-26", {})
            state, detail = native_state(job, sha)
        except READ_ERRORS as error:
            state, detail = "unknown", f"could not read runner assignment: {error}"
        fallback = state in {"unknown", "queued", "unassigned"}
        if not fallback or state == "unassigned" or time.monotonic() >= deadline:
            break
        time.sleep(10)
    message = f"macos-26: {detail}."
    if fallback:
        message += f" Requesting macos-15 for the same SHA `{sha}`."
    append("GITHUB_STEP_SUMMARY", message)
    append("GITHUB_OUTPUT", f"fallback={str(fallback).lower()}")


def manual_result(sha):
    job = json.loads(os.environ["MANUAL_JOB"])
    outputs = job.get("outputs", {})
    checked = outputs.get("checked_sha") or "unverified"
    coreclr = outputs.get("coreclr") or "unknown"
    mono = outputs.get("mono") or "unknown"
    admitted = outputs.get("admitted") == "true"
    detail = f"- macos-15: job {job['result']}, admitted {admitted}, checkout `{checked}`, CoreCLR {coreclr}, Mono {mono}."
    passed = (
        admitted and job["result"] == "success" and checked == sha and coreclr == mono == "success"
    )
    return passed, [detail]


def hosted_result(sha):
    deadline = time.monotonic() + 18 * 60
    run = ""
    admitted = set()
    while True:
        try:
            run = run or find_run()
            jobs = jobs_for(run) if run else {}
            evidence = {
                pool: native_state(jobs.get(f"Heartbeat on {pool}", {}), sha) for pool in POOLS
            }
        except READ_ERRORS as error:
            evidence = {
                pool: ("unknown", f"could not read runner evidence: {error}") for pool in POOLS
            }
        states = {pool: state for pool, (state, _) in evidence.items()}
        admitted.update(
            pool for pool, state in states.items() if state in {"running", "passed", "failed"}
        )
        # Once a runner starts a check it must finish successfully. A queued peer may start
        # after this decision; its separate workflow keeps that subsequent result visible.
        passed = bool(admitted) and all(states[pool] == "passed" for pool in admitted)
        if (
            passed
            or "failed" in states.values()
            or all(state == "unassigned" for state in states.values())
        ):
            break
        if time.monotonic() >= deadline:
            break
        time.sleep(10)
    lines = [f"- {pool}: {detail}." for pool, (_, detail) in evidence.items()]
    if run:
        url = f"{os.environ['GITHUB_SERVER_URL']}/{os.environ['GITHUB_REPOSITORY']}/actions/runs/{run}"
        lines.append(
            f"Subsequent runner admissions and results remain visible in the [independent native run]({url})."
        )
    if not admitted:
        lines.append(
            "No verified Apple Silicon runner admission was observed by the decision deadline."
        )
    return passed, lines


def report():
    sha = os.environ["GITHUB_SHA"]
    passed, lines = (
        manual_result(sha)
        if os.environ["GITHUB_EVENT_NAME"] == "workflow_dispatch"
        else hosted_result(sha)
    )
    verdict = (
        "Apple Silicon CoreCLR and Mono passed at the selected SHA."
        if passed
        else "No successful exact-SHA native verdict."
    )
    append(
        "GITHUB_STEP_SUMMARY",
        "\n".join([f"### Apple Silicon heartbeat for `{sha}`", "", *lines, "", verdict]),
    )
    if not passed:
        raise SystemExit(verdict)


if __name__ == "__main__":
    {"observe": observe, "report": report}[sys.argv[1]]()

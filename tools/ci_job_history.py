"""Identify successful Actions job timelines carried forward during reruns."""

import re

if __package__:
    from .ci_archive_install_history import positive_int
else:
    from ci_archive_install_history import positive_int


def same_successful_execution(job: dict, previous: dict | None) -> bool:
    """Actions can assign a fresh attempt and job ID to an unchanged runner timeline."""
    if not previous or previous["run_attempt"] >= job["run_attempt"]:
        return False
    fields = ("name", "run_id", "head_sha", "runner_id", "started_at", "completed_at", "steps")
    if (
        job.get("status") != previous.get("status")
        or job.get("status") != "completed"
        or job.get("conclusion") != previous.get("conclusion")
        or job.get("conclusion") != "success"
        or not positive_int(job.get("runner_id"))
        or any(job.get(key) != previous.get(key) for key in fields)
    ):
        return False
    start, end = job.get("started_at"), job.get("completed_at")
    utc_time = r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z"
    if not all(isinstance(t, str) and re.fullmatch(utc_time, t) for t in (start, end)):
        return False
    steps = job.get("steps") or []
    if start >= end or not any(s.get("conclusion") == "success" for s in steps):
        return False
    for step in steps:
        if (
            not positive_int(step.get("number"))
            or not step.get("name")
            or step.get("status") != "completed"
            or step.get("conclusion") not in {"success", "skipped"}
        ):
            return False
        if step["conclusion"] == "success":
            began, finished = step.get("started_at"), step.get("completed_at")
            if not all(isinstance(t, str) and re.fullmatch(utc_time, t) for t in (began, finished)):
                return False
            if not start <= began <= finished <= end:
                return False
    return True

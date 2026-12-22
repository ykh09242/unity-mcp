"""Bounded report lifetime and evidence-based stage verdicts."""

import copy
from collections import OrderedDict
from time import monotonic
from uuid import uuid4

from services.script_quality.pages import encoded_size


_REPORT_BYTES = 512 * 1024


class ReportAdmissionError(ValueError):
    """A run could not reserve a report before scheduling any work."""


def _within_report_limit(report):
    if encoded_size(report) <= _REPORT_BYTES:
        return report
    if "timing" in report:
        without_timing = {key: value for key, value in report.items() if key != "timing"}
        if encoded_size(without_timing) <= _REPORT_BYTES:
            return without_timing
    return None


def _limited_report(identity, report):
    # Keep externally observable ownership even when evidence no longer fits the report.
    limited = {
        "schema": "verification_report@1",
        "run_id": identity,
        "state": "running" if report.get("state") == "running" else "incomplete",
        "interruption": "verification_report_limit",
        "native_settled": report.get("native_settled") is True,
        "stages": [],
        "children": [],
    }

    for key in (
        "cancel_requested",
        "project_scope",
        "preparation_id",
        "profile_id",
        "profile_hash",
        "required_permissions",
        "baseline_id",
        "source_token",
        "started_at_unix_ms",
        "finished_at_unix_ms",
        "cancel_requested",
    ):
        if key in report and encoded_size(report[key]) <= 1024:
            limited[key] = report[key]
    children = report.get("children", [])
    if encoded_size(limited) + encoded_size(children) <= _REPORT_BYTES:
        limited["children"] = children
    else:
        limited["children_omitted"] = True
    return limited


def final_verdict(stages):
    states = {stage["state"] for stage in stages if stage.get("required", True)}
    for state in ("stale", "failed", "canceled", "incomplete"):
        if state in states:
            return state
    return "passed" if states == {"passed"} else "incomplete"


def test_settled(data):
    control = data.get("native_control")
    if (
        data.get("status") not in {"succeeded", "failed", "cancelled", "inconclusive"}
        or not isinstance(control, dict)
        or type(control.get("version")) is not int
        or control["version"] != 1
        or not data.get("job_id")
        or control.get("job_id") != data["job_id"]
        or control.get("released") is not True
        or control.get("observation_lost") is True
        or control.get("ambiguous") is True
    ):
        return False
    if control.get("termination") == "not_started":
        return (
            data["status"] in {"failed", "cancelled"}
            and control.get("native_invoked") is False
            and control.get("final_witness") is False
            and not control.get("native_guid")
        )
    return (
        control.get("termination") == "confirmed"
        and control.get("final_witness") is True
        and control.get("native_invoked") is True
        and isinstance(control.get("native_guid"), str)
        and bool(control["native_guid"])
    )


def test_verdict(data):
    summary = (data.get("result") or {}).get("summary") or {}
    if data.get("status") == "failed" or summary.get("failed", 0) > 0:
        return "failed"
    if data.get("status") == "cancelled":
        return "canceled"
    if not test_settled(data) or type(summary.get("total")) is not int or summary["total"] < 1:
        return "incomplete"
    if data.get("status") != "succeeded" or data.get("completion_kind") != "completed":
        return "incomplete"
    # Legacy merged summaries could infer passes from a partial checkpoint when
    # capture failed. A retained page in that case cannot establish full coverage.
    if "inconclusive" not in summary and data.get("result_availability") not in (None, "available"):
        return "incomplete"
    if (
        summary.get("passed") != summary["total"]
        or summary.get("skipped", 0) != 0
        or summary.get("inconclusive", 0) != 0
        or summary.get("resultState", "Passed") != "Passed"
    ):
        return "incomplete"
    progress = data.get("progress") or {}
    page = data.get("result_page") or {}
    rows = (data.get("result") or {}).get("results") or []
    # A legacy UTF summary may omit inconclusive leaves even under a Passed suite.
    if (
        any(
            type(count) is int and count > summary["total"]
            for count in (
                progress.get("total"),
                progress.get("completed"),
                page.get("total_count"),
                len(rows),
            )
        )
        or progress.get("failures_so_far")
        or progress.get("failures_capped") is True
        or any(
            not isinstance(row, dict) or row.get("state") != "Passed"
            for group in (rows, page.get("items") or [])
            for row in group
        )
    ):
        return "incomplete"
    return "passed"


def console_delta(before, after):
    if not before or not after:
        return {
            "state": "incomplete",
            "coverage": "unknown",
            "reason": "console_observation_unavailable",
        }
    errors = [
        row
        for row in after.get("items", [])
        if row.get("entry", {}).get("type") in {"Error", "Assert", "Exception"}
    ]
    known = bool(
        before.get("generation")
        and before.get("generation") == after.get("generation")
        and before.get("filter_identity") == after.get("filter_identity")
        and after.get("loss_unknown") is False
        and not after.get("has_more")
    )
    findings = []
    for row in errors[:20]:
        finding = {}
        for key in ("type", "message", "file", "line"):
            value = row.get("entry", {}).get(key)
            if type(value) in (str, int):
                finding[key] = value[:1024] if isinstance(value, str) else value
        findings.append(finding)
    return {
        "state": "failed" if errors else "passed" if known else "incomplete",
        "coverage": "complete" if known else "unknown",
        "reason": None if known else "console_loss_or_reset_not_excluded",
        "observed_error_count": len(errors),
        "findings": findings,
        "findings_truncated": len(errors) > 20,
        "observed_interval": after.get("coverage"),
        "generation": after.get("generation"),
        "cursor": after.get("next_cursor"),
    }


class ReportStore:
    def __init__(self, *, clock=monotonic, max_completed=16, ttl=1800, max_active_per_scope=2):
        self.clock, self.max_completed, self.ttl = clock, max_completed, ttl
        self.max_active_per_scope = max_active_per_scope
        self.records = OrderedDict()

    def _expire(self):
        for identity, record in list(self.records.items()):
            if record["settled"] and record["expires"] <= self.clock():
                del self.records[identity]

    def create(self, owner, report):
        identity = uuid4().hex
        initial = _within_report_limit({**report, "run_id": identity})
        if initial is None:
            raise ReportAdmissionError("verification_report_limit")
        snapshot = copy.deepcopy(initial)
        active = [row for row in self.records.values() if not row["settled"]]
        if (
            len(active) >= 16
            or sum(row["owner"] == owner for row in active) >= self.max_active_per_scope
        ):
            raise ReportAdmissionError("verification_capacity")
        self._expire()
        while len(self.records) >= 64:
            expired = next((key for key, row in self.records.items() if row["settled"]), None)
            if expired is None:
                raise ReportAdmissionError("verification_capacity")
            del self.records[expired]
        self.records[identity] = {
            "owner": owner,
            "settled": False,
            "expires": float("inf"),
            "report": snapshot,
        }
        return identity

    def update(self, identity, owner, report):
        row = self.records.get(identity)
        if row is None or row["owner"] != owner:
            raise ValueError("verification_not_found")
        snapshot = _within_report_limit(report)
        limited = snapshot is None
        row["report"] = copy.deepcopy(_limited_report(identity, report) if limited else snapshot)
        return limited

    def finish(self, identity, owner, report, *, settled=True):
        """Update settlement and return an independent view if report detail was omitted."""
        limited = self.update(identity, owner, report)
        row = self.records[identity]
        if settled and not row["settled"]:
            self.records.move_to_end(identity)
        row.update(settled=settled, expires=self.clock() + self.ttl if settled else float("inf"))
        completed = [
            key for key, item in self.records.items() if item["owner"] == owner and item["settled"]
        ]
        for key in completed[: -self.max_completed]:
            del self.records[key]
        return copy.deepcopy(row["report"]) if limited else None

    def read(self, identity, owner):
        self._expire()
        row = self.records.get(identity)
        return copy.deepcopy(row["report"]) if row is not None and row["owner"] == owner else None

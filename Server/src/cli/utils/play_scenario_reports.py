"""Export native suite reports as bounded JUnit XML and original JSON artifacts."""

from models.play_scenario_limits import (
    MAX_REPEATS,
    MAX_STEP_RESULTS,
    MAX_SUITE_SCENARIOS,
    REPORT_BYTES,
)

import json
import re
from pathlib import Path
from typing import Annotated, Final, Self
from xml.etree import ElementTree

from pydantic import BaseModel, ConfigDict, Field, JsonValue, model_validator
from cli.utils.play_scenario_suite_json import encode_suite
from cli.utils.play_scenario_player import PlayerFinalReport
from cli.utils.play_scenario_soak import parse_soak_json, read_soak_bytes
from cli.utils.play_scenario_iterations import iteration_counts
from cli.utils.play_scenario_artifact_io import publish_reports, preflight_report_output

LOG_LIMIT: Final = 16384


class ReportEvidence(BaseModel):
    """Parse only fields needed for export; original JSON remains the source artifact."""

    model_config = ConfigDict(frozen=True, extra="ignore")
    job_id: str = ""
    scenario: dict[str, JsonValue] = Field(default_factory=dict)
    status: str | None = None
    repeat_count: Annotated[int, Field(strict=True, ge=1, le=MAX_REPEATS)] | None = None
    iteration_results_version: Annotated[int, Field(strict=True, ge=1, le=1)] | None = None
    iteration_results: list[dict[str, JsonValue]] | None = Field(
        default=None, max_length=MAX_REPEATS
    )
    started_unix_ms: int | None = None
    finished_unix_ms: int | None = None
    error: str | None = None
    report_error: str | None = None
    report_path: str | None = None
    logs: list[dict[str, JsonValue]] = Field(default_factory=list, max_length=128)
    metadata: dict[str, JsonValue] = Field(default_factory=dict)
    reproduction: dict[str, JsonValue] = Field(default_factory=dict)
    failure_diagnostics: dict[str, JsonValue] | None = None
    failure: dict[str, JsonValue] | None = None
    query_counts: dict[str, JsonValue] = Field(default_factory=dict)
    timeline: list[dict[str, JsonValue]] = Field(default_factory=list, max_length=128)
    dropped_timeline_count: int = 0
    resource_checks: list[dict[str, JsonValue]] = Field(
        default_factory=list, max_length=MAX_REPEATS
    )
    steps: list[dict[str, JsonValue]] = Field(default_factory=list, max_length=MAX_STEP_RESULTS)
    omitted_passed_step_details: Annotated[int, Field(strict=True, ge=0, le=MAX_STEP_RESULTS)] = 0

    @model_validator(mode="after")
    def check_omitted_details(self) -> Self:
        if isinstance(self, RetainedSummary) and {
            "steps",
            "omitted_passed_step_details",
        }.intersection(self.model_fields_set):
            raise ValueError("Retained summaries cannot certify step evidence")
        if self.omitted_passed_step_details:
            eligible = sum(
                row.get("status") == "passed" and "detail" in row and row["detail"] is None
                for row in self.steps
            )
            if self.omitted_passed_step_details > eligible:
                raise ValueError("Omitted detail count exceeds passed steps with null detail")
        return self


class RetainedSummary(ReportEvidence):
    """The native suite keeps the scenario identity along with its bounded child evidence."""

    scenario: dict[str, JsonValue]


class SuiteCase(BaseModel):
    """One scenario outcome, including unstarted scenarios explicitly marked skipped."""

    model_config = ConfigDict(frozen=True, extra="ignore")
    name: str
    status: str
    definition_hash: Annotated[str, Field(pattern=r"^[0-9a-f]{64}$")] | None = None
    job_id: str | None = None
    report: ReportEvidence | None = None
    report_ref: str | None = None
    report_summary: RetainedSummary | None = None
    skip_reason: str | None = None
    client_error: str | None = None

    def skip_detail(self) -> str:
        reason = (self.skip_reason or "Skipped")[:2048]
        if self.client_error and self.client_error != self.skip_reason:
            return reason + "\n" + self.client_error[:2048]
        return reason

    def verify_retained_identity(self, suite_id: str) -> None:
        """Bind a streamed or embedded summary to the native parent and child."""
        summary = self.report_summary
        if self.report_ref is None and summary is None:
            if self.report is not None:
                child = self.report
                checks = (
                    (
                        self.job_id,
                        child.job_id,
                        self.job_id is not None and "job_id" in child.model_fields_set,
                    ),
                    (self.status, child.status, "status" in child.model_fields_set),
                    (self.name, child.scenario.get("name"), "name" in child.scenario),
                    (
                        self.definition_hash,
                        child.reproduction.get("definition_hash"),
                        self.definition_hash is not None
                        and "definition_hash" in child.reproduction,
                    ),
                )
                if any(parent != value for parent, value, present in checks if present):
                    raise ValueError("Suite embedded child evidence does not match its entry")
            return
        if (
            self.report is not None
            or summary is None
            or not re.fullmatch(r"[a-f0-9]{32}", suite_id)
            or not re.fullmatch(r"[a-f0-9]{32}", self.job_id or "")
            or self.report_ref
            != f"Library/MCPForUnity/PlayScenarioSuiteRuns/{suite_id}/{self.job_id}.json"
            or self.definition_hash is None
            or summary.job_id != self.job_id
            or summary.status != self.status
            or summary.scenario.get("name") != self.name
            or summary.reproduction.get("definition_hash") != self.definition_hash
        ):
            raise ValueError("Suite retained child evidence does not match its entry")


class SuiteIdentities:
    """One bounded identity set per suite, including cases read from separate chunks."""

    def __init__(self):
        self.names = set()
        self.jobs = set()

    def check(self, entry: SuiteCase, suite_id: str):
        entry.verify_retained_identity(suite_id)
        job = entry.job_id or (entry.report.job_id if entry.report else None)
        if entry.name in self.names or (job and job in self.jobs):
            raise ValueError("Duplicate scenario name or job ID in suite")
        self.names.add(entry.name)
        if job:
            self.jobs.add(job)


class SuiteReport(BaseModel):
    """Minimal native suite report boundary used by CI export."""

    model_config = ConfigDict(frozen=True, extra="ignore")
    suite_id: str = ""
    status: str | None = None
    error: str | None = None
    suite: dict[str, JsonValue] = Field(default_factory=dict)
    started_unix_ms: int | None = None
    finished_unix_ms: int | None = None
    report_error: str | None = None
    metadata: dict[str, JsonValue] = Field(default_factory=dict)
    scenarios: list[SuiteCase] = Field(max_length=MAX_SUITE_SCENARIOS)
    source_revision: str | None = None
    client_error: str | None = None
    report_path: str | None = None
    repeat_count: int | None = None
    timeout_seconds: int | None = None

    @model_validator(mode="after")
    def validate_retained_children(self) -> Self:
        seen = SuiteIdentities()
        for entry in self.scenarios:
            seen.check(entry, self.suite_id)
        return self


def _xml_text(value: str) -> str:
    """Remove only XML 1.0-invalid code points before ElementTree escapes markup."""
    return "".join(
        char
        for char in value
        if ord(char) in (9, 10, 13)
        or 0x20 <= ord(char) <= 0xD7FF
        or 0xE000 <= ord(char) <= 0xFFFD
        or 0x10000 <= ord(char) <= 0x10FFFF
    )


def _duration(start: int | None, finish: int | None) -> str:
    """Missing timestamps yield zero rather than invented execution duration."""
    seconds = max(0, finish - start) / 1000 if start is not None and finish is not None else 0
    return f"{seconds:.3f}"


def _extensions(values, namespace):
    reserved = {
        "job_id",
        "suite_id",
        "source_revision",
        "report_path",
        "repeat_count",
        "timeout_seconds",
        "definition_hash",
        "report_ref",
        "omitted_passed_step_details",
        "screenshot_path",
    }
    result = {}
    for key, value in values.items():
        label = _xml_text(key[:128])
        if label in reserved or label.startswith(
            ("iteration.", "failure.", "first_failed_step.", "metadata.", "reproduction.")
        ):
            label = namespace + "." + label
        result[label] = value
    return result


def _properties(element: ElementTree.Element, values: dict[str, JsonValue]) -> None:
    """Preserve bounded scalar metadata and attachment references without reading files."""
    properties = ElementTree.SubElement(element, "properties")
    for name, value in values.items():
        if isinstance(value, (str, int, float, bool)):
            ElementTree.SubElement(
                properties,
                "property",
                name=_xml_text(name[:128]),
                value=_xml_text(str(value)[:4096]),
            )


def _safe_context_text(value: str) -> str:
    """Redact credential assignments and absolute paths in newly exported diagnostic context."""
    value = re.sub(
        r"(?i)\b(token|secret|password|api[_-]?key|authorization)\s*[:=]\s*[^\s,;]+",
        r"\1=<redacted>",
        value,
    )
    value = re.sub(r"(?<![\w])(?:[A-Za-z]:[\\/]|\\\\|/)[^\s<>\"']+", "<path>", value)
    return _xml_text(value[:512])


def _context_fields(entry: dict[str, JsonValue], fields: set[str]) -> dict[str, JsonValue]:
    """Export only known bounded scalar diagnostic fields, never arbitrary object graphs."""
    return {
        key: _safe_context_text(value) if isinstance(value, str) else value
        for key, value in entry.items()
        if key in fields and isinstance(value, (str, int, float, bool))
    }


def _failure_context(evidence: ReportEvidence) -> str:
    """Build a bounded additive summary of timeline, query budgets and resource ownership."""
    context: dict[str, JsonValue] = {}
    if evidence.failure:
        context["failure"] = _context_fields(
            evidence.failure,
            {
                "code",
                "stage",
                "iteration",
                "step_index",
                "target",
                "component",
                "property_path",
                "expected",
                "actual",
                "message",
            },
        )
    if evidence.query_counts:
        context["query_counts"] = _context_fields(
            evidence.query_counts, {"target_searches", "hierarchy_visits"}
        )
    if evidence.timeline:
        context["timeline"] = [
            _context_fields(
                event,
                {
                    "sequence",
                    "timestamp_unix_ms",
                    "stage",
                    "iteration",
                    "step_index",
                    "event",
                    "detail",
                },
            )
            for event in evidence.timeline
        ]
        context["dropped_timeline_count"] = evidence.dropped_timeline_count
    if evidence.resource_checks:
        checks: list[JsonValue] = []
        for check in evidence.resource_checks:
            bounded = _context_fields(
                check,
                {
                    "iteration",
                    "new_scriptable_objects",
                    "new_subscriptions",
                    "new_handles",
                    "passed",
                    "omitted_resource_count",
                },
            )
            resources = check.get("retained_resources")
            if isinstance(resources, list):
                bounded["retained_resources"] = [
                    _context_fields(
                        resource,
                        {
                            "id",
                            "kind",
                            "owner",
                            "type_name",
                            "resource_name",
                            "source_file",
                            "source_member",
                            "source_line",
                        },
                    )
                    for resource in resources[:32]
                    if isinstance(resource, dict)
                ]
            checks.append(bounded)
        context["resource_checks"] = checks
    counted_steps: list[JsonValue] = []
    for step in evidence.steps:
        counts = step.get("query_counts")
        if isinstance(counts, dict):
            entry = _context_fields(step, {"stage", "iteration", "step_index", "name"})
            entry["query_counts"] = _context_fields(counts, {"target_searches", "hierarchy_visits"})
            counted_steps.append(entry)
    if counted_steps:
        context["step_query_counts"] = counted_steps
    return (
        json.dumps(context, ensure_ascii=True, separators=(",", ":"))[:LOG_LIMIT] if context else ""
    )


def replay_context(steps, failure):
    """Keep the first failing step visible even when the bounded leading replay is truncated."""
    first = next(
        (
            i
            for i, row in enumerate(steps)
            if row.get("status") in ("failed", "timed_out", "cancelled")
        ),
        None,
    )

    def summarize(row):
        result = {
            key: row.get(key)
            for key in ("stage", "iteration", "step_index", "name", "action", "status", "detail")
        }
        if isinstance(row.get("screenshot"), dict):
            result["screenshot"] = {
                key: row["screenshot"].get(key)
                for key in ("name", "status", "sha256", "width", "height")
            }
        return result

    return {
        "first_failed_step": summarize(steps[first]) if first is not None else None,
        "failure": _context_fields(
            failure or {},
            {"code", "stage", "iteration", "step_index", "target", "expected", "actual"},
        ),
        "steps": [summarize(row) for row in steps[:32]],
        "omitted_steps": max(0, len(steps) - 32),
    }


def junit_xml(raw: dict[str, JsonValue]) -> bytes:
    """Represent each scenario as one testcase with truthful outcomes and bounded logs."""
    report = SuiteReport.model_validate(raw)
    suite_name = str(report.suite.get("name", "play-scenario-suite"))
    suite = ElementTree.Element(
        "testsuite",
        name=_xml_text(suite_name),
        tests=str(len(report.scenarios)),
        time=_duration(report.started_unix_ms, report.finished_unix_ms),
    )
    _properties(
        suite,
        {
            "suite_id": report.suite_id,
            "source_revision": report.source_revision,
            "report_path": report.report_path,
            "repeat_count": report.repeat_count,
            "timeout_seconds": report.timeout_seconds,
            **_extensions(report.metadata, "metadata"),
        },
    )
    counts = {"failures": 0, "errors": 0, "skipped": 0}
    for entry in report.scenarios:
        evidence = entry.report or entry.report_summary or ReportEvidence()
        case = ElementTree.SubElement(
            suite,
            "testcase",
            name=_xml_text(entry.name),
            classname=_xml_text(suite_name),
            time=_duration(evidence.started_unix_ms, evidence.finished_unix_ms),
        )
        properties: dict[str, JsonValue] = {
            "job_id": entry.job_id or evidence.job_id,
            "definition_hash": entry.definition_hash,
            **_extensions(evidence.metadata, "metadata"),
            **_extensions(evidence.reproduction, "reproduction"),
        }
        if entry.report_ref is not None:
            properties["report_ref"] = entry.report_ref
        if evidence.repeat_count is not None:
            counted = iteration_counts(
                evidence.model_dump(mode="json", exclude_unset=True), evidence.repeat_count
            )
            properties.update({f"iteration.{key}": value for key, value in counted.items()})
        if evidence.report_path:
            properties["report_path"] = evidence.report_path
        if evidence.omitted_passed_step_details:
            properties["omitted_passed_step_details"] = evidence.omitted_passed_step_details
        if evidence.failure_diagnostics:
            properties["screenshot_path"] = evidence.failure_diagnostics.get("screenshot_path")
        if evidence.failure:
            replay = replay_context(evidence.steps, evidence.failure)
            properties.update({f"failure.{k}": v for k, v in replay["failure"].items()})
            if replay["first_failed_step"]:
                properties.update(
                    {f"first_failed_step.{k}": v for k, v in replay["first_failed_step"].items()}
                )
        _properties(case, properties)
        if entry.status == "skipped":
            counts["skipped"] += 1
            ElementTree.SubElement(case, "skipped").text = _xml_text(entry.skip_detail())
        elif entry.status == "failed":
            counts["failures"] += 1
            ElementTree.SubElement(case, "failure", type="scenario_failed").text = _xml_text(
                (evidence.error or entry.skip_reason or "Scenario failed")[:4096]
            )
        elif entry.status != "succeeded":
            counts["errors"] += 1
            ElementTree.SubElement(case, "error", type=_xml_text(entry.status)).text = _xml_text(
                (evidence.error or entry.skip_reason or entry.status)[:4096]
            )
        elif evidence.report_error:
            counts["errors"] += 1
            ElementTree.SubElement(case, "error", type="report_persist_failed").text = _xml_text(
                evidence.report_error[:4096]
            )
        if evidence.report_error and entry.status != "succeeded":
            ElementTree.SubElement(case, "system-err").text = _xml_text(
                evidence.report_error[:4096]
            )
        if evidence.logs:
            bounded_logs = [
                {
                    name: value[:4096] if isinstance(value, str) else value
                    for name, value in log.items()
                    if name in {"timestamp_unix_ms", "type", "message", "stack_trace"}
                    and isinstance(value, (str, int, float, bool))
                }
                for log in evidence.logs
            ]
            logs = json.dumps(bounded_logs, ensure_ascii=True, separators=(",", ":"))
            ElementTree.SubElement(case, "system-out").text = _xml_text(logs[:LOG_LIMIT])
        context = _failure_context(evidence)
        if context:
            output = case.find("system-out")
            if output is None:
                output = ElementTree.SubElement(case, "system-out")
            output.text = _xml_text(((output.text + "\n") if output.text else "") + context)[
                :LOG_LIMIT
            ]
    infrastructure_error = report.report_error or report.client_error
    missing_parent_outcome = report.status in {"failed", "timed_out", "cancelled"} and not (
        counts["failures"] or counts["errors"]
    )
    if infrastructure_error or missing_parent_outcome:
        case = ElementTree.SubElement(
            suite,
            "testcase",
            name="suite-finalization" if infrastructure_error else "suite-outcome",
            classname=_xml_text(suite_name) + ".summary",
            time="0.000",
        )
        detail = infrastructure_error or report.error or f"Suite {report.status}"
        if infrastructure_error and report.error and report.error != infrastructure_error:
            detail = report.error + "\n" + infrastructure_error
        error_type = (
            "suite_infrastructure_error" if infrastructure_error else f"suite_{report.status}"
        )
        ElementTree.SubElement(case, "error", type=error_type).text = _xml_text(detail[:4096])
        counts["errors"] += 1
        suite.set("tests", str(len(report.scenarios) + 1))
    for name, count in counts.items():
        suite.set(name, str(count))
    return ElementTree.tostring(suite, encoding="utf-8", xml_declaration=True)


def write_suite_artifacts(raw: dict[str, JsonValue], directory: Path) -> tuple[Path, Path]:
    """Persist both reports in an explicit caller-selected directory; propagate write errors."""
    xml = junit_xml(raw)
    publish_reports(
        directory,
        {
            "suite.json": encode_suite(raw),
            "junit.xml": xml,
        },
    )
    return directory / "suite.json", directory / "junit.xml"


def _same_json_value(left: JsonValue, right: JsonValue) -> bool:
    """Python compares booleans equal to 0 or 1; distinct JSON types carry distinct evidence."""
    if type(left) is not type(right):
        return False
    if isinstance(left, dict):
        return left.keys() == right.keys() and all(
            _same_json_value(value, right[key]) for key, value in left.items()
        )
    if isinstance(left, list):
        return len(left) == len(right) and all(_same_json_value(a, b) for a, b in zip(left, right))
    return left == right


def write_player_artifacts(
    raw: dict[str, JsonValue], directory: Path, client_error: str | None = None
) -> tuple[Path, Path]:
    """Export a single actual Player report without fabricating a suite execution outcome."""
    directory = preflight_report_output(directory, ("run.json", "junit.xml"))
    json_path = directory / "run.json"
    try:
        native_bytes = read_soak_bytes(json_path, REPORT_BYTES)
    except FileNotFoundError:
        native_bytes = None
    if native_bytes is not None:
        try:
            native = parse_soak_json(native_bytes)
        except (ValueError, RecursionError) as exc:
            raise ValueError("Invalid saved native report") from exc
        job_id = raw.get("job_id")
        added_fields = native.keys() - raw.keys()
        if (
            not isinstance(job_id, str)
            or not job_id.strip()
            or added_fields.intersection(ReportEvidence.model_fields)
            or added_fields.intersection(PlayerFinalReport.model_fields)
            or any(
                key not in native or not _same_json_value(value, native[key])
                for key, value in raw.items()
            )
        ):
            raise ValueError("Saved native report differs from the admitted Player result")
        raw = native
    scenario = raw.get("scenario")
    name = str(scenario.get("name", "player")) if isinstance(scenario, dict) else "player"
    reproduction = raw.get("reproduction")
    definition_hash = (
        reproduction.get("definition_hash") if isinstance(reproduction, dict) else None
    )
    adapter: dict[str, JsonValue] = {
        "suite": {"name": name},
        "started_unix_ms": raw.get("started_unix_ms"),
        "finished_unix_ms": raw.get("finished_unix_ms"),
        "repeat_count": raw.get("repeat_count"),
        "timeout_seconds": raw.get("timeout_seconds"),
        "source_revision": (
            reproduction.get("source_revision") if isinstance(reproduction, dict) else None
        ),
        "scenarios": [
            {
                "name": name,
                "status": raw.get("status"),
                "job_id": raw.get("job_id"),
                "definition_hash": definition_hash,
                "report": raw,
            }
        ],
    }
    if client_error is not None:
        adapter["client_error"] = client_error
    xml = junit_xml(adapter)
    xml_path = directory / "junit.xml"
    reports = {"junit.xml": xml}
    if native_bytes is None:
        reports["run.json"] = (json.dumps(raw, ensure_ascii=True, indent=2) + "\n").encode("utf-8")
        publish_reports(directory, reports, require_absent=("run.json",))
    else:
        publish_reports(directory, reports, preserved={"run.json": native_bytes})
    return json_path, xml_path

"""Sequential composition; each native child owns its own admission and deadline."""

import asyncio
from time import monotonic, time

from core.verification_timing import interval
from services.script_quality.pages import encoded_size
from services.verification.console import ConsoleObservation
from services.verification.profiles import run_mode_parameters
from services.verification.reports import final_verdict, test_settled, test_verdict
from transport.native_arbitration import VerifiedNotDispatched
from utils.script_paths import split_script_path


class VerificationCanceled(Exception):
    pass


class TestRecoveryRequired(Exception):
    def __init__(self, recovery, action, admission):
        super().__init__(recovery.message)
        self.recovery = recovery
        self.action = action
        self.admission = admission


def test_admission_evidence(data):
    evidence = {}
    if isinstance(data.get("error"), str):
        evidence["error"] = data["error"][:1024]
    if isinstance(preparation := data.get("scene_preparation"), dict):
        evidence["scene_preparation"] = (
            preparation
            if encoded_size(preparation) <= 32 * 1024
            else {"reason": "read_scene_preparation_from_get_test_job"}
        )
    return evidence


def source_summary(value):
    keys = {
        "schema",
        "status",
        "source_token",
        "source_digest",
        "context_digest",
        "unity_version",
        "loaded_assemblies",
        "project_id",
        "session_id",
        "compile_id",
        "requested_compile_id",
        "compile_generation",
        "process_id",
        "observed_at_unix_ms",
        "reason",
        "last_observed_reason",
        "basis",
        "coverage",
    }
    return {key: item for key, item in value.items() if key in keys}


class VerificationRunner:
    def __init__(
        self, io, profile, selection, *, baseline_id=None, emit=None, expected_sources=None
    ):
        self.io, self.profile, self.selection, self.baseline_id = (
            io,
            profile,
            selection,
            baseline_id,
        )
        self.emit = emit or (lambda _: None)
        self.expected_sources = expected_sources
        self.cancel_requested = False
        self.report = {
            "schema": "verification_report@1",
            "state": "running",
            "profile": profile.model_dump(),
            "selection": selection,
            "baseline_id": baseline_id,
            "stages": [],
            "children": [],
            "started_at_unix_ms": int(time() * 1000),
            "native_settled": True,
            "limitations": [
                "Source/compile/load evidence is sampled, not atomic compiler input provenance.",
                "A console without exact loss evidence cannot establish a clean run.",
            ],
        }
        self.deadline = monotonic() + sum(profile.deadlines.model_dump().values())
        self.io.on_refresh = self.refresh_dispatched
        self.io.impact_requested = bool(baseline_id)

    def refresh_dispatched(self, parameters):
        if self.cancel_requested:
            raise VerificationCanceled()
        child = {
            "kind": "compile" if parameters.get("compile_id") else "import",
            "job_id": parameters.get("compile_id"),
            "settled": False,
            "dispatch": "unknown",
        }
        self.report["children"].append(child)
        self.publish()
        return child

    async def check(self):
        await asyncio.wait_for(self.io.check(), max(0, self.deadline - monotonic()))
        if self.cancel_requested:
            raise VerificationCanceled()
        if monotonic() >= self.deadline:
            raise TimeoutError()

    def stage(self, name, state, evidence=None, *, required=True, started=None):
        evidence = evidence or {}
        if encoded_size(evidence) > 48 * 1024:
            evidence = {"reason": "stage_evidence_limit", "detail_omitted": True}
            state = "incomplete"
        self.report["stages"].append(
            {
                "name": name,
                "state": state,
                "required": required,
                "evidence": evidence,
                "started_at_unix_ms": started or int(time() * 1000),
                "finished_at_unix_ms": int(time() * 1000),
            }
        )
        self.publish()

    def publish(self):
        self.report["native_settled"] = all(
            child.get("settled") is True for child in self.report["children"]
        )
        if not self.report["native_settled"] and self.report.get("state") == "passed":
            self.report["state"] = "incomplete"
        self.emit(self.report)

    def until(self, stage):
        return min(self.deadline, monotonic() + getattr(self.profile.deadlines, stage))

    async def observe(self, name, policy, deadline, expected=None):
        await self.check()
        started = int(time() * 1000)
        value = await self.io.freshness(policy, deadline)
        for item in value.get("refresh_dispatches", []):
            self.report["children"].append(
                {
                    "kind": "compile" if item.get("compile_id") else "import",
                    "job_id": item.get("compile_id"),
                    "settled": item.get("settled") is True,
                    "dispatch": "unknown",
                }
            )
        current = value.get("status") == "observed_current"
        state = (
            "passed"
            if current
            else "failed"
            if value.get("status") == "compile_failed"
            else "incomplete"
        )
        if expected and value.get("source_token") and value.get("source_token") != expected:
            state = "stale"
        self.stage(name, state, source_summary(value), started=started)
        return value, state

    async def analysis(self, expected):
        await self.check()
        deadline = self.until("analysis")
        started = int(time() * 1000)
        child = {"kind": "analysis", "job_id": None, "settled": False, "dispatch": "unknown"}
        self.report["children"].append(child)
        self.publish()
        options = {**self.selection, "timeout_seconds": self.profile.deadlines.analysis}
        if self.baseline_id:
            options["baseline_id"] = self.baseline_id

        def on_dispatch(identity):
            if self.cancel_requested:
                raise VerificationCanceled()
            # Preserve ownership even if the outer wait is interrupted before acknowledgment.
            child["job_id"] = identity
            self.publish()
            return lambda: child.update(dispatch="refused", settled=True)

        try:
            response = await self.io.quality("analyze", options, deadline, on_dispatch=on_dispatch)
        except BaseException:
            if child["job_id"] is None:
                child.update(dispatch="refused", settled=True)
            raise
        if child["job_id"] is None:
            child["job_id"] = (response.get("data") or {}).get("job_id") or response.get("job_id")
        if response.get("success") is not True:
            refused = response.get("analysis_job_created") is False and (
                child["job_id"] is None or response.get("settled") is True
            )
            if refused:
                child["dispatch"] = "refused"
            child["settled"] = refused or response.get("settled") is True
            if self.cancel_requested and child["job_id"] and not child["settled"]:
                await self.cancel_child(child, deadline)
            self.stage(
                "analysis",
                "incomplete",
                {
                    "reason": response.get("code") or response.get("error"),
                    "job_id": child["job_id"],
                },
                started=started,
            )
            return None
        if not child["job_id"]:
            raise ValueError("analysis_job_identity_missing")
        child["dispatch"] = "acknowledged"
        self.publish()
        response = await self.poll(child, deadline)
        if response.get("state") != "completed" or not isinstance(response.get("result"), dict):
            self.stage(
                "analysis",
                "incomplete",
                {
                    "job_id": child["job_id"],
                    "reason": response.get("reason", "analysis_incomplete"),
                },
                started=started,
            )
            return None
        result = response["result"]
        state = "passed" if result.get("complete") is True else "incomplete"
        if result.get("stale") or expected and result.get("source_token") != expected:
            state = "stale"
        if self.profile.diagnostic_scope == "introduced" and not result.get(
            "classification_complete"
        ):
            state = "incomplete" if state != "stale" else state
        evidence = {
            key: result[key]
            for key in (
                "source_token",
                "context_digest",
                "environment_signature",
                "providers",
                "coverage_gaps",
                "classification_reasons",
                "counts",
                "classification_complete",
            )
            if key in result
        }
        evidence["analysis_id"] = child["job_id"]
        evidence["findings"] = []
        severity_counts = {"error": 0, "warning": 0, "info": 0}
        seen = set()
        for _ in range(128):
            for row in result.get("rows", []):
                diagnostic = row.get("diagnostic", {})
                selected = (
                    row.get("scope") == "selected"
                    and row.get("classification") != "resolved"
                    and row.get("observation") != "baseline"
                    and (
                        self.profile.diagnostic_scope == "all"
                        or row.get("classification") == "introduced"
                    )
                )
                # Compiler/context failures matter even when only introduced selected hints were requested.
                selected |= row.get("scope") == "context" and diagnostic.get("severity") == "error"
                if (
                    selected
                    and not diagnostic.get("suppressed")
                    and diagnostic.get("severity") in severity_counts
                ):
                    severity_counts[diagnostic["severity"]] += 1
                    if len(evidence["findings"]) < 20:
                        evidence["findings"].append(
                            {
                                key: value[:1024] if isinstance(value, str) else value
                                for key, value in diagnostic.items()
                                if key
                                in {"id", "code", "severity", "message", "path", "line", "column"}
                                and isinstance(value, (str, int, float, bool, type(None)))
                            }
                        )
            cursor = result.get("next_cursor")
            if not cursor:
                break
            if cursor in seen:
                raise ValueError("analysis_cursor_repeated")
            seen.add(cursor)
            await self.check()
            page = await self.io.quality(
                "status", {"job_id": child["job_id"], "cursor": cursor, "page_size": 500}, deadline
            )
            if page.get("success") is not True:
                raise ValueError("analysis_page_unavailable")
            result = page["data"]["result"]
        else:
            state = "incomplete"
            evidence["reason"] = "analysis_page_limit"
        # Coverage is independent of a failing verdict: observed errors cannot complete a partial scan.
        evidence["complete"] = state == "passed"
        if any(severity_counts[severity] for severity in self.profile.fail_on) and state != "stale":
            state = "failed"
        evidence["active_severity_counts"] = severity_counts
        self.stage("analysis", state, evidence, started=started)
        return child["job_id"]

    async def cancel_child(self, child, deadline):
        if child.get("cancel_sent") or monotonic() >= deadline:
            return
        # Reserve the in-flight request before awaiting authorization. A lost
        # acknowledgment remains sent. Only local admission evidence reopens it.
        child["cancel_sent"] = True
        sent = False

        def before_send(_identity=None):
            nonlocal sent
            sent = True

            def refused():
                nonlocal sent
                sent = False

            return refused

        params = {"job_id": child["job_id"]}
        try:
            if child["kind"] == "analysis":
                await self.io.quality("cancel", params, deadline, on_dispatch=before_send)
            elif child["kind"] == "editor_scenario":
                await self.io.native(
                    "manage_play_scenario",
                    {**params, "action": "cancel"},
                    deadline,
                    before_send=before_send,
                )
            else:
                await self.io.native("cancel_test_job", params, deadline, before_send=before_send)
        finally:
            if not sent:
                child.pop("cancel_sent", None)

    async def poll(self, child, deadline):
        while monotonic() < deadline:
            await asyncio.wait_for(self.io.check(), max(0, deadline - monotonic()))
            if self.cancel_requested:
                await self.cancel_child(child, deadline)
            try:
                if child["kind"] == "analysis":
                    response = await self.io.quality(
                        "status", {"job_id": child["job_id"], "page_size": 500}, deadline
                    )
                else:
                    from services.test_selectors import normalize_job_probe

                    response = normalize_job_probe(
                        await self.io.native("get_test_job", {"job_id": child["job_id"]}, deadline)
                    )
            except ConnectionError:
                with interval("child_poll_sleep"):
                    await asyncio.sleep(min(0.1, max(0, deadline - monotonic())))
                continue
            data = response.get("data") or {}
            if (
                child["kind"] == "analysis"
                and response.get("success") is False
                and response.get("settled") is True
                and response.get("settled_job_id") == child["job_id"]
            ):
                child["settled"] = True
                self.publish()
                return {
                    "job_id": child["job_id"],
                    "state": "incomplete",
                    "reason": response.get("code") or "analysis_unavailable",
                }
            if response.get("success") is True:
                if data.get("job_id") != child["job_id"]:
                    raise ValueError("child_job_identity_changed")
                settled = (
                    (
                        data.get("terminal") is True
                        and data.get("state") in {"completed", "failed", "canceled"}
                    )
                    if child["kind"] == "analysis"
                    else test_settled(data)
                )
                if settled:
                    child["settled"] = True
                    self.publish()
                    return data
                if child["kind"] == "tests":
                    from services.tools.run_tests import native_test_settlement

                    settlement = native_test_settlement(data)
                    if settlement.requires_inspection:
                        raise TestRecoveryRequired(
                            settlement.recovery, settlement.action, test_admission_evidence(data)
                        )
            with interval("child_poll_sleep"):
                await asyncio.sleep(min(0.1, max(0, deadline - monotonic())))
        raise TimeoutError()

    async def impact(self, analysis_id):
        if (
            self.profile.impact == "off"
            or self.profile.impact == "if_baseline"
            and not self.baseline_id
        ):
            self.stage(
                "impact", "passed", {"reason": "not_requested_without_baseline"}, required=False
            )
            return
        if not analysis_id:
            self.stage("impact", "incomplete", {"reason": "analysis_unavailable"})
            return
        deadline, started = self.until("impact"), int(time() * 1000)
        options = {"analysis_id": analysis_id, "page_size": 100}
        if self.baseline_id:
            options["baseline_id"] = self.baseline_id
        gaps, counts, revision, seen = (
            set(),
            {"confirmed_reference": 0, "potential_reference": 0, "unknown": 0},
            None,
            set(),
        )
        for _ in range(128):
            await self.check()
            response = await self.io.quality("impact", options, deadline)
            if response.get("success") is not True:
                gaps.add("impact_unavailable")
                break
            page = response["data"]
            gaps.update(page.get("coverage_gaps", []))
            if not page.get("comparison_complete"):
                gaps.add("change_comparison_unavailable")
            revision = page.get("graph_revision")
            for row in page.get("findings", []):
                counts[row.get("certainty", "unknown")] += 1
            cursor = page.get("next_cursor")
            if not cursor:
                break
            if cursor in seen:
                gaps.add("impact_cursor_repeated")
                break
            seen.add(cursor)
            options["cursor"] = cursor
        else:
            gaps.add("impact_page_limit")
        self.stage(
            "impact",
            "incomplete" if gaps else "passed",
            {
                "analysis_id": analysis_id,
                "baseline_id": self.baseline_id,
                "reference_counts": counts,
                "graph_revision": revision,
                "coverage_gaps": sorted(gaps),
                "advisory": True,
            },
            started=started,
        )

    async def tests(self, source_token):
        observation, admitted = await self.observe(
            "test_admission", "never", self.until("final"), source_token
        )
        if admitted != "passed":
            self.stage(
                "tests", admitted, {"reason": "source_admission_refused", "dispatched": False}
            )
            return
        await self.check()
        async with ConsoleObservation(self.io.native, self.until) as console:
            await self.run_test_job(
                source_token,
                console,
                observation.get("session_id")
                if observation.get("test_job_identity") is True
                else None,
            )

    async def run_test_job(self, source_token, console, session_id=None):
        await self.check()
        deadline, started = self.until("tests"), int(time() * 1000)
        parameters = {
            **run_mode_parameters(self.profile),
            "source_token": source_token,
            "require_source_freshness": True,
            "runTimeoutMs": max(1, int((deadline - monotonic()) * 1000)),
        }
        if console.window_id:
            parameters["console_window_id"] = console.window_id
        for field, native in (
            ("test_names", "testNames"),
            ("assembly_names", "assemblyNames"),
            ("category_names", "categoryNames"),
        ):
            if values := getattr(self.profile, field):
                parameters[native] = values
        from services.test_selectors import (
            LEGACY_TEST_CONTROL_REFUSAL,
            bind_test_start,
            project_test_start,
        )

        requested_id = None
        if session_id:
            parameters = bind_test_start(parameters, session_id)
            requested_id = parameters["mode"]["job_id"]
        child = {"kind": "tests", "job_id": requested_id, "settled": False, "dispatch": "unknown"}
        self.report["children"].append(child)
        self.publish()
        response = await self.io.native("run_tests", parameters, deadline)
        response = project_test_start(response, requested_id)
        data = response.get("data")
        data = data if isinstance(data, dict) else {}
        # A negative response may identify someone else's busy job. Never poll or cancel it.
        if response.get("success") is True:
            child["job_id"] = data["job_id"]
        else:
            # Older handlers have one exact error emitted only before StartJob.
            # Their generic busy response could also come from a later exception.
            refused = (
                response.get("success") is False
                and data.get("job_id") is None
                and isinstance(response.get("error"), str)
                and (
                    isinstance(response, VerifiedNotDispatched)
                    or data.get("test_job_created") is False
                    or response["error"] == LEGACY_TEST_CONTROL_REFUSAL
                    and response.get("data") in (None, {})
                    and response.get("job_id") is None
                )
            )
            if refused:
                child["job_id"] = None
                child["dispatch"] = "refused"
            child["settled"] = refused
            if self.cancel_requested and requested_id and not refused:
                await self.cancel_child(child, deadline)
            self.stage(
                "tests",
                "incomplete",
                {
                    "reason": response["error"] if refused else "test_start_not_confirmed",
                    "job_id": child["job_id"],
                },
                started=started,
            )
            return
        child["dispatch"] = "acknowledged"
        self.publish()
        data = await self.poll(child, deadline)
        verdict = test_verdict(data)
        summary = (data.get("result") or {}).get("summary") or {}
        legacy_page = {}
        if (
            verdict == "passed"
            and "inconclusive" not in summary
            and data.get("result_availability") == "available"
        ):
            # Legacy status-only responses can hide inconclusive leaves. Query the
            # non-passing selection once, without loading an unbounded result list.
            page_parameters = {
                "job_id": child["job_id"],
                "includeFailedTests": True,
                "page_size": 1,
            }
            try:
                from services.test_selectors import normalize_job_probe

                response = normalize_job_probe(
                    await self.io.native("get_test_job", page_parameters, deadline)
                )
                detail = response.get("data") or {}
                page = detail.get("result_page") or {}
                if response.get("success") is True and detail.get("job_id") == child["job_id"]:
                    count = page.get("total_count")
                    if type(count) is int and count >= 0 and isinstance(page.get("items"), list):
                        legacy_page["nonpassing_count"] = count
                        verdict = test_verdict(detail)
                        if verdict == "passed" and (
                            count or page["items"] or page.get("has_more") is not False
                        ):
                            verdict = "incomplete"
            except (ConnectionError, TimeoutError):
                pass
            if not legacy_page:
                verdict = "incomplete"
                legacy_page["reason"] = "legacy_result_page_unavailable"
        self.stage(
            "tests",
            verdict,
            {
                "job_id": child["job_id"],
                "summary": summary,
                **test_admission_evidence(data),
                "result_availability": data.get("result_availability"),
                **legacy_page,
                "status": data.get("status"),
                "completion_kind": data.get("completion_kind"),
                "native_control": data.get("native_control"),
                "native_cleanup_pending": not test_settled(data),
                "mode": self.profile.test_mode,
                "selectors": {
                    key: value
                    for key, value in parameters.items()
                    if key in {"testNames", "assemblyNames", "categoryNames"}
                },
                "selection_basis": "explicit_selectors"
                if any(key in parameters for key in ("testNames", "assemblyNames", "categoryNames"))
                else "complete_requested_mode",
            },
            started=started,
        )
        await self.check()
        evidence = await console.read(child["job_id"])
        self.stage("console", evidence["state"], evidence)

    async def observe_saved_sources(self, name):
        if self.expected_sources is None:
            return
        state = "passed"
        observed = []
        deadline = self.until("final")
        for path, expected in self.expected_sources.items():
            await self.check()
            script_name, directory = split_script_path(path)
            response = await self.io.native(
                "manage_script",
                {"action": "get_sha", "name": script_name, "path": directory},
                deadline,
            )
            data = response.get("data") or {}
            absent = (
                response.get("success") is False
                and response.get("error") == f"Script not found at '{path}'."
            )
            if expected.get("absent"):
                matched = absent
                known = absent or response.get("success") is True
            else:
                key = "bytes_sha256" if expected.get("bytes_sha256") else "sha256"
                observed_path = data.get("path")
                known = bool(expected.get(key)) and (
                    isinstance(observed_path, str) and bool(data.get(key)) or absent
                )
                matched = (
                    response.get("success") is True
                    and bool(expected.get(key))
                    and data.get(key) == expected[key]
                    and observed_path == path
                )
                if observed_path is not None and observed_path != path:
                    known = True
            if not matched:
                if known:
                    state = "stale"
                elif state != "stale":
                    state = "incomplete"
            observed.append(
                {"path": path, "matches_saved_source": matched, "identity_available": known}
            )
        self.stage(name, state, {"files": observed})

    async def run(self):
        try:
            await asyncio.wait_for(
                self.io.authorize_profile(self.profile), max(0, self.deadline - monotonic())
            )
            await self.observe_saved_sources("saved_source_before")
            initial, admission = await self.observe(
                "freshness", self.profile.refresh_policy, self.until("freshness")
            )
            self.report["source_token"] = initial.get("source_token")
            analysis_id = (
                await self.analysis(initial.get("source_token"))
                if self.profile.analysis_required
                else None
            )
            await self.impact(analysis_id)
            if self.profile.test_mode:
                if admission == "passed":
                    await self.tests(initial["source_token"])
                else:
                    self.stage(
                        "tests",
                        admission,
                        {"reason": "source_admission_refused", "dispatched": False},
                    )
            await self.observe(
                "final_freshness", "never", self.until("final"), initial.get("source_token")
            )
            await self.observe_saved_sources("saved_source_after")
        except TestRecoveryRequired as error:
            self.stage(
                "tests",
                "incomplete",
                {
                    "reason": error.recovery.reason,
                    "job_id": error.recovery.job_id,
                    "recovery": error.recovery.model_dump(),
                    "recovery_action": error.action,
                    **error.admission,
                },
            )
        except VerificationCanceled:
            self.stage("cancellation", "canceled", {"reason": "cancel_requested"})
        except (TimeoutError, ConnectionError, PermissionError, RuntimeError, ValueError) as error:
            self.stage(
                "interruption",
                "incomplete",
                {
                    "reason": "deadline_or_observation_unavailable"
                    if isinstance(error, (TimeoutError, ConnectionError))
                    else str(error)[:256],
                    "automatic_replay": False,
                    "next_action": "inspect_existing_child_jobs",
                },
            )
        self.report["state"] = (
            "canceled" if self.cancel_requested else final_verdict(self.report["stages"])
        )
        self.report["finished_at_unix_ms"] = int(time() * 1000)
        self.publish()
        return self.report

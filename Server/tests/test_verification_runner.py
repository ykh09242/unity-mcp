from copy import deepcopy
import asyncio
import json
from time import monotonic
from unittest.mock import AsyncMock

import pytest

from models.verification import VerificationProfile
from services.verification.runner import VerificationRunner
from tests.test_stdio_json_codec import reply_connection  # noqa: F401
from transport.command_resume import completed_delivery_error


def freshness(status="observed_current", token="a" * 64):
    return {
        "status": status,
        "source_token": token,
        "project_id": "p",
        "session_id": "s",
        "compile_id": "c" * 32,
        "coverage": {"complete": True},
    }


class IO:
    def __init__(self):
        self.calls = []
        self.observations = [freshness(), freshness(), freshness()]
        self.analysis = {
            "complete": True,
            "stale": False,
            "source_token": "a" * 64,
            "classification_complete": False,
            "rows": [],
            "next_cursor": None,
            "providers": {"Unity": "1"},
        }
        self.tests = {
            "job_id": "t" * 32,
            "status": "succeeded",
            "completion_kind": "completed",
            "native_control": {
                "version": 1,
                "job_id": "t" * 32,
                "released": True,
                "termination": "confirmed",
                "final_witness": True,
                "native_invoked": True,
                "native_guid": "6e764d23-6f6c-470a-abe9-1d2db576e3a4",
            },
            "result": {"summary": {"total": 1, "passed": 1, "failed": 0, "skipped": 0}},
        }
        self.deny = False
        self.test_timeout = False
        self.cancel_requested = False

    async def check(self):
        if self.deny:
            raise PermissionError("revoked")

    async def authorize_profile(self, profile):
        self.calls.append(("authorize", profile.test_mode))
        await self.check()

    async def freshness(self, policy, deadline):
        self.calls.append(("freshness", policy))
        return self.observations.pop(0)

    async def quality(self, action, options, deadline, *, on_dispatch=None):
        self.calls.append(("quality", action))
        if action == "analyze":
            if on_dispatch:
                on_dispatch("q" * 32)
            return {"success": True, "data": {"job_id": "q" * 32, "state": "queued"}}
        if action == "status":
            return {
                "success": True,
                "data": {
                    "job_id": "q" * 32,
                    "state": "completed",
                    "terminal": True,
                    "result": deepcopy(self.analysis),
                },
            }
        return {
            "success": True,
            "data": {"complete": True, "findings": [], "next_cursor": None, "coverage_gaps": []},
        }

    async def native(self, command, params, deadline):
        self.calls.append((command, deepcopy(params)))
        if command == "run_tests":
            if self.test_timeout:
                raise TimeoutError()
            return {"success": True, "data": {"job_id": "t" * 32, "status": "running"}}
        if command == "get_test_job":
            return {"success": True, "data": deepcopy(self.tests)}
        if command == "tail_console":
            return {
                "success": True,
                "data": {
                    "generation": "console",
                    "next_cursor": "cursor",
                    "items": [],
                    "loss_unknown": True,
                    "has_more": False,
                },
            }
        return {"success": True, "data": {}}


async def run(io, **profile):
    runner = VerificationRunner(io, VerificationProfile(**profile), {"paths": ["Assets/C.cs"]})
    return await runner.run()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "mode,expected_polls", [("restart_required", 1), ("recoverable", 2), (None, 1)]
)
async def test_test_cleanup_ownership_and_recovery(mode, expected_polls):
    io = IO()
    poll_count = 0
    native = io.native

    async def status(command, params, deadline):
        nonlocal poll_count
        reply = await native(command, params, deadline)
        if command == "get_test_job":
            poll_count += 1
            if mode and poll_count == 1:
                data = reply["data"]
                data["native_control"]["released"] = False
                data["recovery"] = {
                    "source": "tests",
                    "phase": "cleanup",
                    "reason": "owner_pending",
                    "mode": mode,
                    "message": "Inspect native ownership.",
                    "job_id": data["job_id"],
                }
        return reply

    io.native = status
    report = await run(io, test_mode="EditMode")
    assert poll_count == expected_polls
    settled = mode != "restart_required"
    assert report["native_settled"] is settled
    assert (
        next(child for child in report["children"] if child["kind"] == "tests")["settled"]
        is settled
    )
    stage = next(stage for stage in report["stages"] if stage["name"] == "tests")
    if settled:
        assert stage["state"] == "passed"
    else:
        assert stage["state"] == "incomplete"
        assert stage["evidence"]["reason"] == "owner_pending"
        assert stage["evidence"]["recovery_action"] == "inspect_native_work_then_restart_editor"
        assert report["stages"][-1] == stage


@pytest.mark.asyncio
async def test_script_profile_keeps_source_provenance_without_formatting_or_test_execution():
    io = IO()
    result = await run(io)
    assert result["state"] == "passed"
    assert result["source_token"] == "a" * 64
    assert not any(name in {"run_tests", "format", "clear"} for name, _ in io.calls)


@pytest.mark.asyncio
async def test_report_retains_editor_version_and_load_identity_separately_from_roslyn():
    from models.source_freshness import SourceFreshness

    io = IO()
    identities = [{"name": "Assembly-CSharp", "output_mvid": "a" * 32, "loaded_mvid": "a" * 32}]
    value = SourceFreshness(unity_version="6000.0.69f1", loaded_assemblies=identities)
    assert value.model_dump().get("unity_version") == "6000.0.69f1"
    for observation in io.observations:
        observation.update(unity_version="6000.0.69f1", loaded_assemblies=identities)
    report = await run(io)
    sources = [
        stage["evidence"] for stage in report["stages"] if stage["name"].startswith("freshness")
    ]
    assert sources
    assert all(source["unity_version"] == "6000.0.69f1" for source in sources)
    assert all(source["loaded_assemblies"] == identities for source in sources)


@pytest.mark.asyncio
async def test_compile_failure_still_analyzes_but_never_dispatches_tests():
    io = IO()
    io.observations = [freshness("compile_failed"), freshness("compile_failed")]
    result = await run(io, test_mode="PlayMode")
    assert ("quality", "analyze") in io.calls
    assert not any(name == "run_tests" for name, _ in io.calls)
    assert result["state"] == "failed"


@pytest.mark.asyncio
async def test_drift_at_pretest_observation_refuses_native_test_dispatch():
    io = IO()
    io.observations = [freshness(), freshness(token="b" * 64), freshness(token="b" * 64)]
    result = await run(io, test_mode="EditMode")
    assert result["state"] == "stale"
    assert not any(name == "run_tests" for name, _ in io.calls)


@pytest.mark.asyncio
async def test_source_change_during_passing_tests_makes_overall_run_stale():
    io = IO()
    io.observations[-1] = freshness(token="b" * 64)
    result = await run(io, test_mode="EditMode")
    assert result["state"] == "stale"
    assert (
        next(stage for stage in result["stages"] if stage["name"] == "tests")["state"] == "passed"
    )
    assert (
        next(params for name, params in io.calls if name == "run_tests")["source_token"] == "a" * 64
    )


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "change", [{"complete": False}, {"stale": True}, {"classification_complete": False}]
)
async def test_partial_or_unclassified_analysis_cannot_pass_required_policy(change):
    io = IO()
    io.analysis.update(change)
    result = await run(io, diagnostic_scope="introduced")
    assert result["state"] in {"incomplete", "stale"}


@pytest.mark.asyncio
async def test_partial_analysis_errors_preserve_incomplete_coverage():
    from services.verification.edits import verification_summary

    io = IO()
    io.analysis.update(
        complete=False,
        rows=[
            {
                "scope": "selected",
                "diagnostic": {"severity": "error", "message": "Observed error"},
            }
        ],
    )
    report = await run(io)
    analysis = next(stage for stage in report["stages"] if stage["name"] == "analysis")
    assert analysis["state"] == "failed"
    assert analysis["evidence"]["complete"] is False
    summary = verification_summary({"success": True, "data": report})
    assert summary["status"] == "issues_found"
    assert summary["complete"] is False
    assert summary["further_fixes_required"] is True


@pytest.mark.asyncio
async def test_zero_tests_and_unknown_console_are_incomplete():
    io = IO()
    io.tests["result"]["summary"].update(total=0, passed=0)
    result = await run(io, test_mode="EditMode")
    assert result["state"] == "incomplete"
    assert (
        next(stage for stage in result["stages"] if stage["name"] == "console")["state"]
        == "incomplete"
    )


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "evidence, expected",
    [
        ("progress", "incomplete"),
        ("details", "incomplete"),
        ("nonpassing_page", "incomplete"),
        ("undelivered_page", "incomplete"),
        ("foreign_page", "incomplete"),
        ("clean_page", "passed"),
        ("missing_page", "incomplete"),
        ("new_summary", "passed"),
    ],
)
async def test_legacy_passed_summary_respects_native_evidence(evidence, expected):
    io = IO()
    io.tests["result"]["summary"]["resultState"] = "Passed"
    io.tests["result_availability"] = "available"
    io.tests["progress"] = {"total": 2 if evidence == "progress" else 1, "completed": 1}
    if evidence == "details":
        io.tests["result"]["results"] = [{"state": "Passed"}, {"state": "Inconclusive"}]
    if evidence == "new_summary":
        io.tests["result"]["summary"]["inconclusive"] = 0
    native = io.native
    pages = []

    async def observed(command, params, deadline):
        reply = await native(command, params, deadline)
        if command == "get_test_job" and "page_size" in params:
            pages.append(params)
            if evidence == "undelivered_page":
                reply["data"].update(
                    completed_delivery_error(command, "result_payload_limit")["data"]
                )
            elif evidence == "foreign_page":
                reply["data"]["native_control"]["job_id"] = "other"
            if evidence != "missing_page":
                rows = [{"state": "Inconclusive"}] if evidence == "nonpassing_page" else []
                reply["data"]["result_page"] = {
                    "total_count": len(rows),
                    "items": rows,
                    "has_more": False,
                }
        return reply

    io.native = observed
    report = await run(io, test_mode="EditMode")
    stage = next(stage for stage in report["stages"] if stage["name"] == "tests")
    assert stage["state"] == expected
    assert report["native_settled"]
    if evidence.endswith("_page"):
        assert pages == [{"job_id": io.tests["job_id"], "includeFailedTests": True, "page_size": 1}]
    else:
        assert not pages


@pytest.mark.asyncio
async def test_dispatch_timeout_is_never_replayed_or_claimed_settled():
    io = IO()
    io.test_timeout = True
    result = await run(io, test_mode="PlayMode")
    assert result["state"] == "incomplete"
    assert result["native_settled"] is False
    assert sum(name == "run_tests" for name, _ in io.calls) == 1


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "availability, retained",
    [
        ("quota_exceeded", [{"state": "Inconclusive"}]),
        ("write_failed", [{"state": "Passed"}]),
        ("path_too_long", None),
        ("path_limit_exceeded", []),
        ("traversal_limit", None),
        ("partial_checkpoint_unavailable", None),
        ("partial", [{"state": "Passed"}]),
        ("evicted", None),
        ("missing", None),
        ("corrupt", None),
        ("legacy_unavailable", None),
        ("unavailable", None),
    ],
)
async def test_partial_legacy_capture_cannot_certify_inferred_passes(availability, retained):
    io = IO()
    io.tests.update(result_availability=availability, progress={"total": 2, "completed": 2})
    io.tests["result"]["summary"].update(total=2, passed=2, resultState="Passed")
    if retained is not None:
        io.tests["result_page"] = {
            "items": retained,
            "total_count": len(retained),
            "has_more": False,
        }
    report = await run(io, test_mode="EditMode")
    stage = next(stage for stage in report["stages"] if stage["name"] == "tests")
    assert stage["state"] == "incomplete"
    assert stage["evidence"]["result_availability"] == availability
    assert report["native_settled"]
    assert not any(cmd == "get_test_job" and "page_size" in params for cmd, params in io.calls)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "refusal",
    [
        {"success": False, "error": "unsupported_native_test_control"},
        {"success": False, "error": "tests_running", "data": {"test_job_created": False}},
        {
            "success": False,
            "error": "source_freshness_required",
            "data": {"test_job_created": False},
        },
    ],
)
async def test_pre_dispatch_native_refusals_leave_capacity_for_another_run(refusal):
    from services.verification.reports import ReportStore

    class RefusingIO(IO):
        async def native(self, command, params, deadline):
            if command == "run_tests":
                return refusal
            return await super().native(command, params, deadline)

    store = ReportStore()
    owner = ("user", "project")
    for _ in range(store.max_active_per_scope):
        identity = store.create(owner, {})
        report = await run(RefusingIO(), test_mode="EditMode")
        stage = next(stage for stage in report["stages"] if stage["name"] == "tests")
        assert stage["state"] == "incomplete"
        assert stage["evidence"]["reason"] == refusal["error"]
        child = next(child for child in report["children"] if child["kind"] == "tests")
        assert child == {"kind": "tests", "job_id": None, "settled": True, "dispatch": "refused"}
        assert report["native_settled"]
        store.finish(identity, owner, report, settled=report["native_settled"])

    identity = store.create(owner, {})
    report = await run(IO(), test_mode="EditMode")
    assert (
        next(stage for stage in report["stages"] if stage["name"] == "tests")["state"] == "passed"
    )
    assert report["native_settled"]
    store.finish(identity, owner, report, settled=report["native_settled"])


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["EditMode", "PlayMode"])
@pytest.mark.parametrize("owned", [False, True])
@pytest.mark.parametrize("layer", ["outer", "outer_data", "handler", "handler_data", "flat"])
@pytest.mark.parametrize(
    "marker",
    [
        {},
        {"test_job_created": True},
        {"reason": "outcome_unknown", "command": "run_tests"},
        {"dispatch": "dispatched", "phase": "result_delivery"},
        pytest.param({"dispatch": "unknown"}, id="unknown_dispatch"),
        "unknown_dispatch_ack",
        "not_started_ack",
        "undelivered_ack",
        {"retry_safe": False},
        {"execution": "unknown"},
        completed_delivery_error("run_tests", "result_payload_limit")["data"],
        {"outcome": "unknown"},
        "requested_id",
        {"job_id": "foreign"},
    ],
)
async def test_legacy_refusal_requires_clean_transport(mode, owned, layer, marker):
    from services.verification.reports import ReportAdmissionError, ReportStore

    io = IO()
    for observation in io.observations:
        observation["test_job_identity"] = owned
    native = io.native
    submitted = []

    async def wrapped(command, params, deadline):
        if command != "run_tests":
            return await native(command, params, deadline)
        submitted.append(params["mode"]["job_id"] if owned else None)
        if isinstance(marker, str) and marker.endswith("_ack"):
            job_id = submitted[0] or io.tests["job_id"]
            io.tests["job_id"] = io.tests["native_control"]["job_id"] = job_id
            handler = {"success": True, "data": {"job_id": job_id, "status": "running"}}
            evidence = {
                "unknown_dispatch_ack": {"dispatch": "unknown"},
                "not_started_ack": {"started": False},
                "undelivered_ack": completed_delivery_error("run_tests", "result_payload_limit")[
                    "data"
                ],
            }[marker]
        else:
            handler = {"success": False, "error": "unsupported_native_test_control"}
            evidence = {"job_id": submitted[0] or "legacy"} if marker == "requested_id" else marker
        reply = {"status": "success", "result": handler}
        target = reply if layer.startswith("outer") else handler
        if layer.endswith("_data"):
            target.setdefault("data", {}).update(evidence)
        else:
            target.update(evidence)
        return handler if layer == "flat" else reply

    io.native = wrapped
    store = ReportStore(max_active_per_scope=1)
    owner = ("user", "project")
    identity = store.create(owner, {})
    report = await run(io, test_mode=mode)
    child = next(item for item in report["children"] if item["kind"] == "tests")
    assert len(submitted) == 1
    assert child["dispatch"] == ("unknown" if marker else "refused")
    assert child["job_id"] == (submitted[0] if marker else None)
    assert report["native_settled"] is (not marker)
    assert not any(command in {"get_test_job", "cancel_test_job"} for command, _ in io.calls)
    store.finish(identity, owner, report, settled=report["native_settled"])
    if marker:
        with pytest.raises(ReportAdmissionError, match="verification_capacity"):
            store.create(owner, {})
    else:
        assert store.create(owner, {})


@pytest.mark.asyncio
@pytest.mark.parametrize("transport", ["http", "stdio"])
@pytest.mark.parametrize("owned", [True, False])
@pytest.mark.parametrize("error", ["unsupported_native_test_control", "tests_running"])
@pytest.mark.parametrize(
    "marker",
    [
        {},
        {"dispatch": "unknown"},
        {"dispatch": "unknown", "success": False},
        {"data": {"dispatch": "unknown"}},
        {"outcome": "unknown"},
        {"test_job_created": True},
        "message_only",
    ],
)
async def test_status_only_refusal_keeps_dispatch_evidence(
    monkeypatch, reply_connection, transport, owned, error, marker
):
    from transport import unity_transport
    from transport.legacy import unity_connection

    raw = {"status": "error", "error": error}
    if error == "tests_running":
        raw["data"] = {"test_job_created": False}
    if marker == "message_only":
        raw["message"] = raw.pop("error")
        raw["dispatch"] = "unknown"
    elif "data" in marker:
        raw.setdefault("data", {}).update(marker["data"])
    else:
        raw.update(marker)
    monkeypatch.setattr(unity_transport.config, "transport_mode", transport)
    send = AsyncMock(return_value=raw)
    monkeypatch.setattr(unity_transport.PluginHub, "send_command_for_instance", send)
    conn, sock = reply_connection(json.dumps(raw).encode())
    io = IO()
    for observation in io.observations:
        observation["test_job_identity"] = owned
    native = io.native
    submitted = []

    async def deliver(command, params, deadline):
        if command != "run_tests":
            return await native(command, params, deadline)
        submitted.append(params["mode"]["job_id"] if owned else None)
        return await unity_transport.send_with_unity_instance(
            unity_connection._async_send_command_attempt,
            conn.instance_id,
            command,
            params,
            max_retries=0,
        )

    io.native = deliver
    report = await run(io, test_mode="EditMode")
    child = next(item for item in report["children"] if item["kind"] == "tests")
    # Generic stdio errors historically expose just the error, no busy refusal data.
    refused = not marker and (transport == "http" or error == "unsupported_native_test_control")
    assert len(submitted) == 1
    assert send.await_count == int(transport == "http")
    assert len(sock.sent) == (2 if transport == "stdio" else 0)
    assert child["dispatch"] == ("refused" if refused else "unknown")
    assert child["job_id"] == (None if refused else submitted[0])
    assert report["native_settled"] is refused
    assert not any(command in {"get_test_job", "cancel_test_job"} for command, _ in io.calls)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "reply",
    [
        {"success": False, "error": "Failed to receive native acknowledgment"},
        {"success": False, "error": "tests_running", "data": {"reason": "tests_running"}},
        {"success": False, "error": "tests_running", "settled": True},
        {"success": False, "error": "tests_running", "data": {"test_job_created": 0}},
        {"success": False, "error": "unsupported_native_test_control", "data": "invalid"},
        {"success": False, "error": "unsupported_native_test_control", "job_id": "foreign"},
        *(
            {
                "status": "success",
                **outer,
                "result": {
                    "success": False,
                    "error": "tests_running",
                    "data": {"test_job_created": False},
                },
            }
            for outer in (
                {"error": "rejected"},
                {"status": "error"},
                {"isError": True},
                {"_mcp_status": "pending"},
                {"success": False},
            )
        ),
        {
            "success": False,
            "error": "unsupported_native_test_control",
            "data": {"test_job_created": True},
        },
        {
            "success": False,
            "error": "tests_running",
            "data": {"test_job_created": False, "job_id": "existing"},
        },
        {"success": True, "data": {"test_job_created": False}},
    ],
)
async def test_unrecognized_start_failure_keeps_uncertain_native_ownership(reply):
    io = IO()
    native = io.native

    async def fail(command, params, deadline):
        if command == "run_tests":
            return reply
        return await native(command, params, deadline)

    io.native = fail
    report = await run(io, test_mode="EditMode")
    assert report["state"] == "incomplete"
    assert not report["native_settled"]


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "marker",
    [
        {"test_job_created": False},
        {"dispatch": "not_dispatched"},
        {"reason": "command_not_dispatched"},
    ],
)
@pytest.mark.parametrize("owned", [False, True])
async def test_contradictory_success_does_not_authorize_test_observation(marker, owned):
    io = IO()
    for observation in io.observations:
        observation["test_job_identity"] = owned
    native = io.native
    submitted = []

    async def contradict(command, params, deadline):
        if command == "run_tests":
            submitted.append(params["mode"]["job_id"] if owned else None)
            return {"success": True, "data": {"job_id": submitted[0] or "foreign", **marker}}
        return await native(command, params, deadline)

    io.native = contradict
    report = await run(io, test_mode="EditMode")
    child = next(child for child in report["children"] if child["kind"] == "tests")
    assert len(submitted) == 1 and child["job_id"] == submitted[0]
    assert child["dispatch"] == "unknown" and not report["native_settled"]
    assert not any(command in {"get_test_job", "cancel_test_job"} for command, _ in io.calls)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "outer",
    [
        {"status": "error"},
        {"error": "rejected"},
        {"_mcp_status": "pending"},
        {"isError": True},
        {"data": {"test_job_created": False}},
        {},
    ],
)
async def test_only_confirmed_wrapped_start_can_settle_test_stage(outer):
    io = IO()
    native = io.native
    submitted = []

    async def wrapped(command, params, deadline):
        if command == "run_tests":
            submitted.append(command)
            return {
                "status": "success",
                "result": {"success": True, "data": {"job_id": io.tests["job_id"]}},
                **outer,
            }
        return await native(command, params, deadline)

    io.native = wrapped
    report = await run(io, test_mode="EditMode")
    stage = next(stage for stage in report["stages"] if stage["name"] == "tests")
    child = next(child for child in report["children"] if child["kind"] == "tests")
    calls = [name for name, _ in io.calls if name in {"get_test_job", "cancel_test_job"}]
    assert submitted == ["run_tests"]
    if outer:
        assert stage["state"] == "incomplete"
        assert not child["settled"] and child["job_id"] is None and calls == []
    else:
        assert stage["state"] == "passed" and child["settled"]
        assert child["job_id"] == io.tests["job_id"] and calls == ["get_test_job"]


@pytest.mark.asyncio
async def test_permission_revocation_before_analysis_blocks_all_dependent_dispatch():
    io = IO()
    original = io.freshness

    async def revoke(policy, deadline):
        value = await original(policy, deadline)
        io.deny = True
        return value

    io.freshness = revoke
    result = await run(io, test_mode="EditMode")
    assert result["state"] == "incomplete"
    assert not any(name in {"quality", "run_tests"} for name, _ in io.calls)


@pytest.mark.asyncio
async def test_missing_analyzer_is_incomplete_without_a_phantom_native_owner():
    io = IO()
    original = io.quality

    async def unavailable(action, options, deadline, *, on_dispatch=None):
        if action == "analyze":
            return {"success": False, "settled": True, "error": "analyzer_unavailable"}
        return await original(action, options, deadline)

    io.quality = unavailable
    result = await run(io)
    assert result["state"] == "incomplete" and result["native_settled"]


@pytest.mark.asyncio
async def test_uncertain_refresh_remains_owned_even_when_diagnostics_finish():
    io = IO()
    io.observations[0] = {
        **freshness("unavailable"),
        "refresh_dispatches": [{"compile_id": "d" * 32, "settled": False}],
    }
    result = await run(io)
    assert result["native_settled"] is False
    assert any(
        child["kind"] == "compile" and child["job_id"] == "d" * 32 for child in result["children"]
    )


@pytest.mark.asyncio
async def test_resolved_and_baseline_only_rows_are_never_active_policy_failures():
    io = IO()
    io.analysis["rows"] = [
        {"scope": "selected", "classification": "resolved", "diagnostic": {"severity": "error"}},
        {
            "scope": "selected",
            "classification": "unclassified",
            "observation": "baseline",
            "diagnostic": {"severity": "error"},
        },
        {"scope": "context", "classification": "context", "diagnostic": {"severity": "warning"}},
    ]
    assert (await run(io, fail_on=["error", "warning"]))["state"] == "passed"


@pytest.mark.asyncio
async def test_authority_observation_cannot_extend_the_overall_deadline():
    io = IO()

    async def wait_forever(profile):
        await asyncio.Event().wait()

    io.authorize_profile = wait_forever
    runner = VerificationRunner(io, VerificationProfile(), {"paths": ["Assets/C.cs"]})
    runner.deadline = monotonic() + 0.05
    result = await asyncio.wait_for(runner.run(), 1)
    assert result["state"] == "incomplete"


@pytest.mark.asyncio
@pytest.mark.parametrize("cancel", [False, True])
async def test_supported_lost_test_start_preserves_requested_id_and_skips_foreign_busy(cancel):
    io = IO()
    original_observe, native = io.freshness, io.native
    starts = []
    cancellations = []

    async def observe(*args, **kwargs):
        return {
            **await original_observe(*args, **kwargs),
            "test_job_identity": True,
            "session_id": "b" * 32,
        }

    async def lost(command, params, deadline, *, before_send=None):
        if before_send is not None:
            before_send()
        if command == "run_tests":
            starts.append(params["mode"]["job_id"])
            runner.cancel_requested = cancel
            return {
                "success": False,
                "error": "lost",
                "data": {"reason": "outcome_unknown", "command": "run_tests", "job_id": "f" * 32},
            }
        if command == "cancel_test_job":
            cancellations.append(params["job_id"])
            return {"success": True}
        return await native(command, params, deadline)

    io.freshness, io.native = observe, lost
    runner = VerificationRunner(
        io, VerificationProfile(test_mode="EditMode"), {"paths": ["Assets/C.cs"]}
    )
    report = await runner.run()
    assert cancellations == (starts if cancel else [])
    child = next(row for row in report["children"] if row["kind"] == "tests")
    assert [child["job_id"]] == starts and child["job_id"] != "f" * 32
    assert child["dispatch"] == "unknown" and not child["settled"]


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "marker", [{"dispatch": "unknown"}, {"dispatch": "not_dispatched"}, {"outcome": "unknown"}, {}]
)
async def test_job_observation_requires_consistent_delivery(marker):
    io = IO()
    native = io.native
    reads = []

    async def observe(command, params, deadline):
        if command == "get_test_job":
            if reads:
                raise TimeoutError
            reads.append(command)
            return {"success": True, "data": {**io.tests, **marker}}
        return await native(command, params, deadline)

    io.native = observe
    report = await run(io, test_mode="EditMode")
    assert reads and report["native_settled"] is (not marker), report
    assert any(
        stage["name"] == "tests" and stage["state"] == "passed" for stage in report["stages"]
    ) is (not marker)


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["EditMode", "PlayMode"])
@pytest.mark.parametrize("owned", [True, False])
@pytest.mark.parametrize("transport", ["raw", "stdio"])
@pytest.mark.parametrize(
    "outer",
    [
        "absent",
        "same",
        "other",
        "other_control",
        "outer_not_started",
        "inner_not_started",
        "outer_undelivered",
        "inner_undelivered",
    ],
)
async def test_job_observation_requires_one_identity_to_release_capacity(
    reply_connection, mode, owned, transport, outer
):
    from services.verification.reports import ReportAdmissionError, ReportStore

    io = IO()
    for observation in io.observations:
        observation["test_job_identity"] = owned
    native = io.native
    reads = []

    async def observe(command, params, deadline):
        if command == "run_tests" and owned:
            io.tests["job_id"] = io.tests["native_control"]["job_id"] = params["mode"]["job_id"]
            return {"success": True, "data": {"job_id": io.tests["job_id"], "status": "running"}}
        if command != "get_test_job":
            return await native(command, params, deadline)
        reads.append(params["job_id"])
        if len(reads) > 1:
            raise TimeoutError
        raw = {"status": "success", "result": await native(command, params, deadline)}
        if outer != "absent":
            raw["data"] = {"job_id": "foreign" if outer == "other" else io.tests["job_id"]}
        if outer == "other_control":
            raw["result"]["data"]["native_control"]["job_id"] = "foreign"
        if outer.startswith(("inner_", "outer_")):
            target = raw if outer.startswith("outer_") else raw["result"]
            target["data"].update(
                {"execution": "not_started"}
                if outer.endswith("not_started")
                else completed_delivery_error(command, "result_payload_limit")["data"]
            )
        if transport == "raw":
            return raw
        conn, sock = reply_connection(json.dumps(raw).encode())
        result = conn.send_command(command, params, max_attempts=0)
        assert len(sock.sent) == 2
        return result

    io.native = observe
    store = ReportStore(max_active_per_scope=1)
    owner = ("user", "project")
    identity = store.create(owner, {})
    report = await run(io, test_mode=mode)
    child = next(item for item in report["children"] if item["kind"] == "tests")
    valid = outer in ("absent", "same")
    assert reads and set(reads) == {child["job_id"]} == {io.tests["job_id"]}
    assert report["native_settled"] is child["settled"] is valid
    assert (
        any(stage["name"] == "tests" and stage["state"] == "passed" for stage in report["stages"])
        is valid
    )
    store.finish(identity, owner, report, settled=report["native_settled"])
    if valid:
        assert store.create(owner, {})
    else:
        with pytest.raises(ReportAdmissionError, match="verification_capacity"):
            store.create(owner, {})

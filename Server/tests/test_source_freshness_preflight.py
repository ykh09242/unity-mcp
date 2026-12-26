import asyncio
import time
from unittest.mock import ANY, AsyncMock

import pytest

from services import source_freshness as service
from tests.test_source_freshness_contracts import current
from tests.timing import watchdog_timeout


@pytest.fixture
def transport(monkeypatch):
    send = AsyncMock()
    monkeypatch.setattr("transport.unity_transport.send_with_unity_instance", send)
    monkeypatch.setattr(service, "remote_operation_allowed", AsyncMock(return_value=True))
    return send


async def ensure(**kwargs):
    return await service.ensure_source_freshness(
        object(),
        instance="project@exact",
        # Protocol tests expect a complete transcript. Deadline cases below set their own clock.
        deadline=time.monotonic() + watchdog_timeout(),
        refresh_policy="if_needed",
        **kwargs,
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("after_compile", [False, True])
@pytest.mark.parametrize("gap", [None, "input_limit", "metadata_limit", "excluded_discovery_path"])
async def test_compile_start_during_capture_is_reobserved_without_replaying(
    transport, after_compile, gap
):
    stale = {
        "success": True,
        "source_freshness": {
            **current(),
            "status": "incomplete",
            "reason": "compilation_evidence_required",
        },
    }
    transition = {**current(), "status": "incomplete", "reason": "compilation_started"}
    if gap:
        transition["coverage"] = {"complete": False, "reasons": [gap]}
    transport.side_effect = (
        [stale, {"success": True}, stale, {"success": True}] if after_compile else []
    ) + [
        {"success": True, "source_freshness": transition},
        {"success": True, "source_freshness": current()},
    ]
    result = await ensure()
    assert result.status == "observed_current"
    commands = [c.args[2] for c in transport.await_args_list]
    assert commands.count("refresh_unity") == (2 if after_compile else 0)
    assert commands[-2:] == ["get_compile_job", "get_compile_job"]
    assert (
        len(
            {
                c.args[3]["compile_id"]
                for c in transport.await_args_list
                if c.args[2] == "get_compile_job"
            }
        )
        == 1
    )


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "reason", ["operation_target_changed", "no_unity_session", "stale_connection"]
)
@pytest.mark.parametrize("stage", ["import", "compile", "observe", "start"])
async def test_replaced_target_preserves_only_issued_compile_id_and_no_test_start(
    transport, monkeypatch, stage, reason
):
    from services.tools import run_tests as starts
    from transport.native_arbitration import VerifiedNotDispatched

    monkeypatch.setattr(starts, "get_unity_instance_from_context", AsyncMock(return_value="Main"))
    monkeypatch.setattr(starts, "preflight", AsyncMock(return_value=None))
    refusal = VerifiedNotDispatched(
        success=False,
        error=reason,
        data={"dispatch": "not_dispatched", "reason": reason},
    )
    stale = {
        "success": True,
        "source_freshness": {
            **current(),
            "status": "incomplete",
            "reason": "compilation_evidence_required",
        },
    }
    transcript = [
        stale,
        {"success": True},
        stale,
        {"success": True},
        {"success": True, "source_freshness": current()},
    ]
    transport.side_effect = transcript[
        : {"import": 1, "compile": 3, "observe": 4, "start": 5}[stage]
    ] + [refusal]
    result = await starts.run_tests(object())
    assert result.success is False
    assert result.data["reason"] == "operation_target_changed"
    assert result.data["test_job_created"] is False
    assert "dispatch" not in result.data
    identifier = result.data["source_freshness"].get("requested_compile_id")
    if stage in ("observe", "start"):
        assert identifier == transport.await_args_list[3].args[3]["compile_id"]
        assert identifier in result.message
    else:
        assert identifier is None
    assert [c.args[2] for c in transport.await_args_list].count("run_tests") == int(
        stage == "start"
    )


@pytest.mark.asyncio
async def test_current_observation_does_not_refresh(transport):
    transport.return_value = {"success": True, "source_freshness": current()}
    result = await ensure()
    assert result.status == "observed_current"
    assert transport.await_args.args[1:3] == ("project@exact", "get_compile_job")
    assert transport.await_count == 1


@pytest.mark.asyncio
async def test_test_start_without_refresh_still_requires_current_sources(transport, monkeypatch):
    from services.tools import run_tests as starts

    stale = {**current(), "status": "incomplete"}
    transport.return_value = {"success": True, "source_freshness": stale}
    monkeypatch.setattr(starts, "get_unity_instance_from_context", AsyncMock(return_value="Main"))
    gate = AsyncMock(return_value=None)
    monkeypatch.setattr(starts, "preflight", gate)
    ctx = object()
    result = await starts.run_tests(ctx, refresh_if_dirty=False)
    gate.assert_awaited_once_with(
        ctx,
        requires_no_tests=True,
        wait_for_no_compile=True,
        refresh_if_dirty=False,
        scan_deadline=ANY,
    )
    assert result.error == "source_freshness_required"
    assert [call.args[2] for call in transport.await_args_list] == ["get_compile_job"]


@pytest.mark.asyncio
@pytest.mark.parametrize("gap", ["input_limit", "metadata_limit", "excluded_discovery_path"])
async def test_public_test_start_returns_coverage_gap_without_refresh_or_dispatch(
    transport, monkeypatch, gap
):
    from services.tools import run_tests as starts

    evidence = {
        **current(),
        "status": "incomplete",
        "reason": "input_coverage_incomplete",
        "coverage": {"complete": False, "reasons": [gap]},
    }
    transport.return_value = {"success": True, "source_freshness": evidence}
    monkeypatch.setattr(starts, "get_unity_instance_from_context", AsyncMock(return_value="Main"))
    monkeypatch.setattr(starts, "preflight", AsyncMock(return_value=None))

    result = await starts.run_tests(object())

    assert result.error == "source_freshness_required"
    assert result.data["source_freshness"]["coverage"]["reasons"] == [gap]
    assert [call.args[2] for call in transport.await_args_list] == ["get_compile_job"]


@pytest.mark.asyncio
@pytest.mark.parametrize("membership_updated", [False, True])
async def test_excluded_compiler_reference_allows_one_import_to_update_membership(
    transport, membership_updated
):
    incomplete = {
        **current(),
        "status": "incomplete",
        "reason": "input_coverage_incomplete",
        "coverage": {"complete": False, "reasons": ["excluded_compilation_input"]},
    }
    transport.side_effect = [
        {"success": True, "source_freshness": incomplete},
        {"success": True},
        {"success": True, "source_freshness": current() if membership_updated else incomplete},
    ]

    result = await ensure()

    assert result.status == ("observed_current" if membership_updated else "incomplete")
    assert [call.args[2] for call in transport.await_args_list] == [
        "get_compile_job",
        "refresh_unity",
        "get_compile_job",
    ]
    imported = transport.await_args_list[1].args[3]
    assert (imported["scope"], imported["compile"]) == ("all", "none")


@pytest.mark.asyncio
@pytest.mark.parametrize("initial_missing_input", [False, True])
async def test_bootstrap_imports_then_requests_one_clean_cycle(transport, initial_missing_input):
    stale = {**current(), "status": "incomplete"}
    first = {**stale, "coverage": {**stale["coverage"], "complete": not initial_missing_input}}
    transport.side_effect = [
        {"success": True, "source_freshness": first},
        {"success": True},
        {"success": True, "source_freshness": stale},
        {"success": True},
        {"success": True, "source_freshness": current()},
    ]
    result = await ensure()
    assert result.status == "observed_current", result.reason
    assert [c.args[2] for c in transport.await_args_list] == [
        "get_compile_job",
        "refresh_unity",
        "get_compile_job",
        "refresh_unity",
        "get_compile_job",
    ]
    calls = [c for c in transport.await_args_list if c.args[2] == "refresh_unity"]
    assert len(calls) == 2
    assert calls[0].args[3]["compile"] == "none"
    assert calls[1].args[3]["force_recompile"] is True
    assert all(c.kwargs["retry_on_reload"] is False for c in calls)


@pytest.mark.asyncio
async def test_uncertain_refresh_is_never_replayed(transport):
    transport.side_effect = [
        {"success": True, "source_freshness": {**current(), "status": "changed"}},
        TimeoutError(),
    ]
    assert (await ensure()).reason == "refresh_outcome_unknown"
    assert transport.await_count == 2


@pytest.mark.asyncio
async def test_denied_refresh_does_not_dispatch(transport, monkeypatch):
    monkeypatch.setattr(
        service,
        "remote_operation_allowed",
        AsyncMock(side_effect=lambda command, *_a, **_kw: command == "get_compile_job"),
    )
    transport.return_value = {
        "success": True,
        "source_freshness": {**current(), "status": "changed"},
    }
    assert (await ensure()).reason == "refresh_permission_required"
    assert transport.await_count == 1


@pytest.mark.asyncio
async def test_editor_restart_invalidates_observation(transport):
    transport.side_effect = [
        {"success": True, "source_freshness": {**current(), "status": "pending"}},
        {"success": True, "source_freshness": {**current(), "session_id": "other"}},
    ]
    assert (await ensure()).reason == "editor_identity_changed"


@pytest.mark.asyncio
async def test_old_peer_is_unsupported_without_refresh(transport):
    transport.return_value = {"success": True, "data": {}}
    assert (await ensure()).reason == "unsupported"
    assert transport.await_count == 1


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "data",
    [{"status": "pending"}, {"schema_version": "unity-mcp/compile_job@1", "state": "running"}],
)
async def test_unrecognized_legacy_evidence_cannot_grant_optional_start(
    transport, monkeypatch, data
):
    from services.tools import run_tests as starts

    transport.return_value = {"success": True, "data": data}
    monkeypatch.setattr(starts, "get_unity_instance_from_context", AsyncMock(return_value="Main"))
    monkeypatch.setattr(starts, "preflight", AsyncMock(return_value=None))
    result = await starts.run_tests(
        object(), refresh_if_dirty=False, require_source_freshness=False
    )
    assert result.error == "source_freshness_required"
    assert result.data["source_freshness"]["reason"] == "observation_unavailable"
    assert [call.args[2] for call in transport.await_args_list] == ["get_compile_job"]


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "probe",
    [
        {"status": "error", "result": {"success": True, "data": {}}},
        {"status": "success", "result": {"error": "probe refused", "data": {}}},
        {"status": "success", "result": {"success": False, "status": "success", "data": {}}},
        {
            "status": "success",
            "source_freshness": {"status": "compile_failed"},
            "result": {"success": True, "data": {}},
        },
        {
            "success": True,
            "data": {},
            "result": {"success": True, "source_freshness": {"status": "compile_failed"}},
        },
    ],
)
async def test_optional_mcp_start_checks_both_wire_envelopes(monkeypatch, probe):
    from services.tools import run_tests as starts
    from transport import unity_transport
    from transport.plugin_hub import PluginHub

    monkeypatch.setattr(unity_transport, "_is_http_transport", lambda: True)
    monkeypatch.setattr(unity_transport.config, "http_remote_hosted", False)
    wire = AsyncMock(return_value=probe)
    monkeypatch.setattr(PluginHub, "send_command_for_instance", wire)
    monkeypatch.setattr(service, "remote_operation_allowed", AsyncMock(return_value=True))
    monkeypatch.setattr(starts, "get_unity_instance_from_context", AsyncMock(return_value="Main"))
    monkeypatch.setattr(starts, "preflight", AsyncMock(return_value=None))
    result = await starts.run_tests(
        object(), refresh_if_dirty=False, require_source_freshness=False
    )
    assert result.error == "source_freshness_required"
    assert result.data["source_freshness"]["reason"] == "observation_unavailable"
    assert [call.args[1] for call in wire.await_args_list] == ["get_compile_job"]


@pytest.mark.asyncio
async def test_pending_deadline_preserves_observed_id_without_claiming_a_request(monkeypatch):
    from types import SimpleNamespace

    now = [1.0]
    pending = {**current(), "status": "pending", "reason": "reload_not_observed"}
    send = AsyncMock(return_value={"success": True, "source_freshness": pending})

    async def tick(seconds):
        now[0] += seconds

    monkeypatch.setattr(service, "time", SimpleNamespace(monotonic=lambda: now[0]))
    monkeypatch.setattr(service, "asyncio", SimpleNamespace(sleep=tick))
    result = await service.observe_source_freshness(
        send, AsyncMock(return_value=True), deadline=1.25, refresh_policy="if_needed"
    )
    assert result.status == "unavailable" and result.reason == "observation_deadline"
    assert result.compile_id == pending["compile_id"]
    assert result.requested_compile_id is None and result.source_token is None
    assert result.last_observed_reason == pending["reason"]
    assert [call.args[0] for call in send.await_args_list] == ["get_compile_job"] * 3


@pytest.mark.asyncio
@pytest.mark.parametrize("dispatched", [False, True])
async def test_structured_observer_timeout_keeps_pending_identity(dispatched):
    from transport.command_budget import _CommandBudget

    pending = {**current(), "status": "pending", "reason": "compilation_pending"}
    timeout = _CommandBudget(0, dispatched=dispatched).timeout_response("get_compile_job")
    send = AsyncMock(side_effect=[{"success": True, "source_freshness": pending}, timeout])
    result = await service.observe_source_freshness(
        send,
        AsyncMock(return_value=True),
        deadline=time.monotonic() + 10,
        refresh_policy="if_needed",
    )
    assert result.status == "unavailable" and result.reason == "observation_deadline"
    assert result.compile_id == pending["compile_id"] and result.requested_compile_id is None
    assert result.last_observed_reason == pending["reason"] and result.source_token is None
    assert [entry.args[0] for entry in send.await_args_list] == ["get_compile_job"] * 2


@pytest.mark.asyncio
@pytest.mark.parametrize("received", [9.99, 10.0, 11.0])
async def test_only_timely_current_evidence_admits_a_start(monkeypatch, received):
    from types import SimpleNamespace

    now = [1.0]
    monkeypatch.setattr(service, "time", SimpleNamespace(monotonic=lambda: now[0]))

    async def observe(command, _params):
        assert command == "get_compile_job"
        now[0] = received
        return {"success": True, "source_freshness": current()}

    result = await service.observe_source_freshness(
        observe, AsyncMock(return_value=True), deadline=10.0, refresh_policy="if_needed"
    )
    if received < 10.0:
        assert result.status == "observed_current"
    else:
        assert result.reason == "observation_deadline"
        assert result.source_token is None


@pytest.mark.asyncio
async def test_child_registration_consumes_the_observation_budget(transport):
    async def blocked(*_args):
        await asyncio.sleep(60)

    result = await asyncio.wait_for(
        service.ensure_source_freshness(
            object(),
            instance="exact",
            deadline=time.monotonic() + 0.03,
            refresh_policy="never",
            before_dispatch=blocked,
        ),
        1.0,
    )
    assert result.reason == "observation_deadline"
    transport.assert_not_awaited()


@pytest.mark.asyncio
async def test_one_deadline_bounds_observation(transport):
    async def slow(*_a, **_kw):
        await asyncio.sleep(60)

    transport.side_effect = slow
    result = await service.ensure_source_freshness(
        object(), instance="exact", deadline=time.monotonic() + 0.01, refresh_policy="never"
    )
    assert result.reason == "observation_deadline"
    assert transport.await_count == 1


@pytest.mark.asyncio
async def test_permission_observation_uses_the_same_deadline(transport, monkeypatch):
    async def slow_permission(*_a, **_kw):
        await asyncio.sleep(60)

    monkeypatch.setattr(service, "remote_operation_allowed", slow_permission)
    result = await asyncio.wait_for(
        service.ensure_source_freshness(
            object(), instance="exact", deadline=time.monotonic() + 0.01, refresh_policy="never"
        ),
        0.2,
    )
    assert result.reason == "observation_deadline"
    transport.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("failure", [TimeoutError(), ConnectionError(), "replacement", "invalid"])
async def test_post_compile_observation_loss_keeps_recovery_id(transport, failure):
    stale = {"success": True, "source_freshness": {**current(), "status": "incomplete"}}
    if failure == "replacement":
        failure = {"success": True, "source_freshness": {**current(), "session_id": "other"}}
    if failure == "invalid":
        failure = {"success": False}
    transport.side_effect = [stale, {"success": True}, stale, {"success": True}, failure]
    result = await ensure()
    assert transport.await_count == 5
    assert result.status == "unavailable"
    assert result.compile_id == transport.await_args_list[3].args[3]["compile_id"]


@pytest.mark.asyncio
@pytest.mark.parametrize("observed", [None, "c" * 32])
async def test_request_id_is_separate_from_global_observation(transport, observed):
    stale = {
        "success": True,
        "source_freshness": {**current(), "status": "incomplete", "compile_id": observed},
    }
    transport.side_effect = [stale, {"success": True}, stale, {"success": True}, stale]
    result = await ensure()
    assert transport.await_count == 5
    assert result.compile_id == observed
    assert (
        result.model_dump(by_alias=True)["requested_compile_id"]
        == transport.await_args_list[3].args[3]["compile_id"]
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("denied", [True, False])
async def test_pre_dispatch_refusal_does_not_claim_a_compile_id(transport, monkeypatch, denied):
    from types import SimpleNamespace
    from unittest.mock import Mock

    stale = {"success": True, "source_freshness": {**current(), "status": "incomplete"}}
    transport.side_effect = [stale, {"success": True}, stale]
    now = [1.0]
    monkeypatch.setattr(service, "time", SimpleNamespace(monotonic=lambda: now[0]))
    refusal = Mock()

    async def before(command, params):
        if command == "refresh_unity" and params["compile"] == "request":
            if denied:
                raise ValueError("refresh tool unavailable")
            now[0] = 10.0
            return refusal
        return None

    result = await service.ensure_source_freshness(
        object(),
        instance="exact",
        deadline=10.0,
        refresh_policy="if_needed",
        before_dispatch=before,
    )
    assert result.reason == "refresh_not_dispatched"
    assert result.compile_id is None and result.requested_compile_id is None
    assert refusal.call_count == int(not denied)
    assert transport.await_count == 3


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "status,reason",
    [
        ("changed", None),
        ("compile_failed", None),
        ("compile_failed", "unsupported"),
        ("unavailable", None),
        ("unavailable", "unsupported"),
        ("observed_current", "compiler_errors"),
        ("observed_current", "unsupported"),
        (None, None),
    ],
)
async def test_optional_start_only_accepts_absent_legacy_evidence(
    transport, monkeypatch, status, reason
):
    from services.tools import run_tests as starts

    evidence = current()
    evidence["status"] = status
    if reason is None:
        evidence.pop("reason", None)
    else:
        evidence["reason"] = reason
    transport.return_value = {
        "success": True,
        "data": {},
        "source_freshness": evidence if status else None,
    }
    monkeypatch.setattr(starts, "get_unity_instance_from_context", AsyncMock(return_value="Main"))
    monkeypatch.setattr(starts, "preflight", AsyncMock(return_value=None))
    result = await starts.run_tests(
        object(), refresh_if_dirty=False, require_source_freshness=False
    )
    assert [call.args[2] for call in transport.await_args_list] == ["get_compile_job"]
    assert result.error == "source_freshness_required"


@pytest.mark.asyncio
async def test_editor_empty_success_reason_dispatches_the_proven_source(transport, monkeypatch):
    from services.tools import run_tests as starts

    evidence = {**current(), "reason": ""}
    transport.side_effect = [
        {"success": True, "source_freshness": evidence},
        {"success": True, "data": {"job_id": "fresh", "status": "running"}},
    ]
    monkeypatch.setattr(starts, "get_unity_instance_from_context", AsyncMock(return_value="Main"))
    monkeypatch.setattr(starts, "preflight", AsyncMock(return_value=None))
    result = await starts.run_tests(object(), refresh_if_dirty=False)
    assert result.success
    assert [call.args[2] for call in transport.await_args_list] == ["get_compile_job", "run_tests"]
    assert transport.await_args_list[-1].args[3]["source_token"] == evidence["source_token"]

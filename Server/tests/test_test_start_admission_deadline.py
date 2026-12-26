"""A late observation or queued admission cannot create a new test job."""

import asyncio
import json
import time
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from core.config import config
from models.source_freshness import parse_freshness
from services import source_freshness, test_selectors
from services.tools import run_tests as starts
from tests.http.test_local_project_context import A_HASH, Peer, hub_environment  # noqa: F401
from tests.test_source_freshness_contracts import current
from transport import native_arbitration


@pytest.fixture
def clock(monkeypatch):
    clock = SimpleNamespace(now=100.0)
    clock.monotonic = lambda: clock.now
    for module in (starts, source_freshness, native_arbitration):
        monkeypatch.setattr(module, "time", clock)
    monkeypatch.setattr(starts, "get_unity_instance_from_context", AsyncMock(return_value=A_HASH))
    monkeypatch.setattr(starts, "preflight", AsyncMock(return_value=None))
    monkeypatch.setattr(source_freshness, "remote_operation_allowed", AsyncMock(return_value=True))
    return clock


@pytest.mark.asyncio
@pytest.mark.parametrize("case", ["disabled", "cancel", "lost", "wait", "sink"])
async def test_start_timing_keeps_one_bounded_local_record(clock, monkeypatch, case):
    from core import phase_diagnostics
    from services import job_completion

    records = []

    def log(line):
        records.append(line)
        if case == "sink":
            raise OSError("diagnostic log unavailable")

    async def send(_, target, command, params, **kwargs):
        assert kwargs["_deadline"] == 400
        clock.now += 12
        if case == "cancel":
            raise asyncio.CancelledError
        if case == "lost":
            raise TimeoutError("private message")
        return {"success": True, "data": {"job_id": "private-job", "status": "running"}}

    async def wait(ctx, target, kind, response, timeout):
        assert timeout == 15
        clock.now += 3
        return response

    dispatch = AsyncMock(side_effect=send)
    complete = AsyncMock(side_effect=wait)
    monkeypatch.setattr(config, "phase_diagnostics", case != "disabled")
    monkeypatch.setattr(phase_diagnostics, "offer", log)
    monkeypatch.setattr(starts.unity_transport, "send_with_unity_instance", dispatch)
    monkeypatch.setattr(
        source_freshness,
        "ensure_source_freshness",
        AsyncMock(return_value=parse_freshness(current())),
    )
    monkeypatch.setattr(job_completion, "prepare_wait", AsyncMock(return_value=object()))
    monkeypatch.setattr(job_completion, "complete_job", complete)
    task = starts.run_tests(object(), test_names=["private-selector"], wait_timeout=15)
    if case == "cancel":
        with pytest.raises(asyncio.CancelledError):
            await task
    else:
        response = await task
        assert response.success == (case != "lost")
    dispatch.assert_awaited_once()
    assert complete.await_count == int(case not in ("lost", "cancel"))
    if case == "disabled":
        assert not records
        return
    assert len(records) == 1
    row = records[0]
    assert row["event"] == "test_start_timing"
    line = json.dumps(row)
    assert len(line) < 1500 and "private" not in line and A_HASH not in line
    assert row["phases"]["handoff"] == {"elapsed_ms": 12000, "remaining_ms": 288000}
    if case in ("lost", "cancel"):
        assert row["outcome"] == "unknown" and row["limiting_phase"] == "handoff"
        assert row["phases"]["acknowledgement"] is None and row["phases"]["wait"] is None
    else:
        assert row["outcome"] == "acknowledged"
        assert row["phases"]["wait"] == {"elapsed_ms": 3000, "remaining_ms": None}


@pytest.mark.asyncio
async def test_start_does_not_wait_for_diagnostic_io(clock, monkeypatch):
    from threading import Event
    from core import phase_diagnostics
    from tests.timing import watchdog_timeout

    entered, release, blocked = Event(), Event(), Event()

    def write(_):
        entered.set()
        if not release.wait(watchdog_timeout()):
            blocked.set()

    sink = phase_diagnostics.BufferedSink(write)
    monkeypatch.setattr(config, "phase_diagnostics", True)
    monkeypatch.setattr(phase_diagnostics, "offer", sink.offer)
    monkeypatch.setattr(
        source_freshness,
        "ensure_source_freshness",
        AsyncMock(return_value=parse_freshness(current())),
    )
    send = AsyncMock(return_value={"success": True, "data": {"job_id": "one", "status": "running"}})
    monkeypatch.setattr(starts.unity_transport, "send_with_unity_instance", send)
    try:
        assert (await starts.run_tests(object())).success
        assert await asyncio.to_thread(entered.wait, watchdog_timeout())
        assert (await starts.run_tests(object())).success
        assert send.await_count == 2 and sink.capture_snapshot()["pending"] == 2
        assert not blocked.is_set()
    finally:
        release.set()
        sink.close()
        if sink.worker is not None:
            sink.worker.join(watchdog_timeout())
            assert not sink.worker.is_alive()


@pytest.mark.asyncio
@pytest.mark.parametrize("at", [399.875, 400, 401])
async def test_test_start_spends_only_the_time_left_after_source_observation(
    clock, monkeypatch, at
):
    async def send(_, target, command, params, **kwargs):
        if command == "get_compile_job":
            clock.now = at
            return {"success": True, "source_freshness": current()}
        return {"success": True, "data": {"job_id": "one", "status": "running"}}

    calls = AsyncMock(side_effect=send)
    monkeypatch.setattr(starts.unity_transport, "send_with_unity_instance", calls)
    reply = await starts.run_tests(object())
    assert [c.args[2] for c in calls.await_args_list] == (
        ["get_compile_job", "run_tests"] if at < 400 else ["get_compile_job"]
    )
    assert all(c.kwargs["_deadline"] == 400 for c in calls.await_args_list)
    if at < 400:
        assert reply.success and reply.data.job_id == "one"
    else:
        assert not reply.success and reply.data["test_job_created"] is False


@pytest.mark.asyncio
@pytest.mark.parametrize("stage", ["legacy", "identity", "source"])
async def test_expired_start_does_not_lose_prior_compile_identity(clock, monkeypatch, stage):
    evidence = parse_freshness(
        None if stage == "legacy" else {**current(), "test_job_identity": True}
    )
    if stage != "legacy":
        evidence.requested_compile_id = "9" * 32

    async def observed(*args, **kwargs):
        clock.now = 399 if stage == "identity" else 400
        return evidence

    bind = test_selectors.bind_test_start

    def prepare(*args):
        clock.now = 400
        return bind(*args)

    monkeypatch.setattr(source_freshness, "ensure_source_freshness", observed)
    monkeypatch.setattr(test_selectors, "bind_test_start", prepare)
    send = AsyncMock()
    monkeypatch.setattr(starts.unity_transport, "send_with_unity_instance", send)
    reply = await starts.run_tests(object(), require_source_freshness=stage != "legacy")
    send.assert_not_awaited()
    assert reply.error == "test_admission_deadline"
    assert reply.data["test_job_created"] is False
    assert (
        reply.data["source_freshness"].get("requested_compile_id") == evidence.requested_compile_id
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("at", [399, 400, 401])
async def test_delayed_http_authorization_rechecks_before_the_first_frame(
    clock, monkeypatch, hub_environment, tmp_path, at
):
    from transport.command_dispatch import CommandDispatch

    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(
        source_freshness,
        "ensure_source_freshness",
        AsyncMock(return_value=parse_freshness(current())),
    )
    hub, registry = hub_environment
    hub.configure(registry)
    reply = {"success": True, "data": {"job_id": "one", "status": "running"}}
    peer = await Peer(hub, tmp_path, A_HASH, reply).register()
    authorize = CommandDispatch.authorize_write

    async def authorize_at_write(dispatch):
        approved = await authorize(dispatch)
        clock.now = at
        return approved

    monkeypatch.setattr(CommandDispatch, "authorize_write", authorize_at_write)
    try:
        result = await starts.run_tests(object())
        assert clock.now == at
        assert [frame["name"] for frame in peer.executes] == (["run_tests"] if at < 400 else [])
        if at < 400:
            assert result.success and result.data.job_id == "one"
        else:
            assert result.error == "test_admission_deadline"
            assert result.data["test_job_created"] is False
    finally:
        await hub.shutdown()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "path", ["queued", "sent", "socket", "disconnect", "different_command", "different_cause"]
)
async def test_pending_identity_follows_the_stdio_observation_deadline(clock, monkeypatch, path):
    from transport.legacy.unity_connection import _stdio_deadline_response

    pending = {**current(), "status": "pending", "reason": "compilation_pending"}
    attempts = []
    sends = []

    async def transport(command, params, **kwargs):
        assert command == "get_compile_job"
        attempts.append(command)
        native_arbitration.track_dispatch(command)
        if len(attempts) == 1:
            assert native_arbitration.claim_dispatch(command)
            return {"success": True, "source_freshness": pending}
        if path == "queued":
            return _stdio_deadline_response(command, None)
        assert native_arbitration.claim_dispatch(command)
        if path in {"socket", "disconnect"}:
            from unittest.mock import Mock
            from transport.legacy.unity_connection import UnityConnection

            sock = Mock()
            sock.gettimeout.return_value = None
            connection = UnityConnection(port=1, sock=sock)
            monkeypatch.setattr(connection, "_ensure_live_connection", lambda *a, **kw: True)
            monkeypatch.setattr(connection, "_reload_blocks_dispatch", lambda *a, **kw: False)
            error = TimeoutError("socket deadline") if path == "socket" else ConnectionResetError()
            monkeypatch.setattr(connection, "receive_full_response", Mock(side_effect=error))
            result = connection.send_command(command, params, max_attempts=0)
            sends.append((sock.sendall.call_count, result.data.get("reason")))
            return result
        resume = SimpleNamespace(dispatched=True, state="running")
        result = _stdio_deadline_response(command, resume)
        if path == "different_command":
            result.data["command"] = "another_command"
        if path == "different_cause":
            result.data["cause"] = "shutdown"
        return result

    monkeypatch.setattr(config, "transport_mode", "stdio")
    monkeypatch.setattr(
        "transport.legacy.unity_connection.async_send_command_with_retry", transport
    )
    result = await source_freshness.ensure_source_freshness(
        object(), instance=A_HASH, deadline=400, refresh_policy="if_needed"
    )
    assert attempts == ["get_compile_job"] * 2
    if path in {"socket", "disconnect"}:
        assert sends == [(1, "outcome_unknown")]
    assert result.source_token is None and result.requested_compile_id is None
    if path in ("queued", "sent", "socket"):
        assert result.reason == "observation_deadline"
        assert result.last_observed_reason == pending["reason"]
        assert result.compile_id == pending["compile_id"]
    else:
        assert result.reason == "observation_unavailable"
        assert result.compile_id is None


@pytest.mark.asyncio
@pytest.mark.parametrize("stage", ["queued", "sent", "resume", "cancel"])
async def test_start_timeout_preserves_ownership_only_after_dispatch(clock, monkeypatch, stage):
    source = parse_freshness({**current(), "test_job_identity": True})
    monkeypatch.setattr(source_freshness, "ensure_source_freshness", AsyncMock(return_value=source))
    requested = []

    async def send(_, target, command, params, **kwargs):
        native_arbitration.track_dispatch(command)
        if stage == "cancel":
            raise asyncio.CancelledError
        if stage != "queued":
            assert native_arbitration.claim_dispatch(command)
            requested.append(params["mode"]["job_id"])
        clock.now = 400
        if stage == "resume":
            assert not native_arbitration.claim_dispatch(command)
            return {"success": False, "data": {"dispatch": "not_dispatched"}}
        raise TimeoutError

    monkeypatch.setattr(starts.unity_transport, "send_with_unity_instance", send)
    if stage == "cancel":
        with pytest.raises(asyncio.CancelledError):
            await starts.run_tests(object())
        assert native_arbitration.pending_dispatch.get() is None
        return
    reply = await starts.run_tests(object())
    if requested:
        assert reply.error == "test_start_not_confirmed"
        assert reply.data["job_id"] == reply.data["next_read"]["job_id"] == requested[0]
        assert "test_job_created" not in reply.data
    else:
        assert reply.error == "test_admission_deadline"
        assert reply.data["test_job_created"] is False
        assert "job_id" not in reply.data
    assert native_arbitration.pending_dispatch.get() is None


@pytest.mark.asyncio
@pytest.mark.parametrize("late", [False, True])
async def test_stdio_test_start_rechecks_after_framing(clock, monkeypatch, late):
    from tests.integration.test_command_resume_stdio import configure, resume_peer
    from transport.legacy import unity_connection

    # Keep the real socket's absolute clock valid. Only the final write guard
    # sees the simulated passage of time after the framing header.
    clock.now = time.monotonic()
    deadline = clock.now + 300
    monkeypatch.setattr(
        source_freshness,
        "ensure_source_freshness",
        AsyncMock(return_value=parse_freshness(current())),
    )

    def claim(command):
        clock.now = deadline if late else deadline - 1
        return native_arbitration.claim_dispatch(command)

    monkeypatch.setattr(unity_connection, "claim_dispatch", claim)
    ack = {"success": True, "data": {"job_id": "one", "status": "running"}}
    with resume_peer("preflight", reloads=0, business_result=ack) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        monkeypatch.setattr(
            starts,
            "get_unity_instance_from_context",
            AsyncMock(return_value=connection.instance_id),
        )
        try:
            response = await starts.run_tests(object())
        finally:
            connection.disconnect()
    assert [command["type"] for command in commands] == ([] if late else ["run_tests"])
    if late:
        assert response.error == "test_admission_deadline"
        assert response.data["test_job_created"] is False
    else:
        assert response.success and response.data.job_id == "one"


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["refresh", "verify", "analyze", "observe"])
@pytest.mark.parametrize("at", [399, 400, 401])
async def test_related_native_starts_recheck_after_authorization(
    clock, monkeypatch, hub_environment, tmp_path, route, at
):
    from services.script_quality import service as quality
    from services.verification import service as verification
    from transport.command_dispatch import CommandDispatch

    monkeypatch.setattr(config, "transport_mode", "http")
    for module in (quality, verification):
        monkeypatch.setattr(module, "monotonic", clock.monotonic)

    hub, registry = hub_environment
    hub.configure(registry)
    peer = await Peer(hub, tmp_path, A_HASH, {"success": True}).register()
    authorize = CommandDispatch.authorize_write
    target = SimpleNamespace(
        authorize_public=None,
        is_current=lambda: True,
        scope=SimpleNamespace(key="test", generation="one"),
        resume_generation=None,
    )
    refused = []
    command = {
        "refresh": "refresh_unity",
        "verify": "run_tests",
        "analyze": "manage_script_quality",
        "observe": "get_compile_job",
    }[route]

    def register():
        return lambda: refused.append(command)

    async def authorize_at_write(dispatch):
        approved = await authorize(dispatch)
        if route != "refresh" or len(peer.executes) == 1:
            clock.now = at
        return approved

    monkeypatch.setattr(CommandDispatch, "authorize_write", authorize_at_write)
    try:
        if route == "observe":
            peer.reply = {"success": True, "source_freshness": current()}
            evidence = await source_freshness.ensure_source_freshness(
                object(),
                instance=A_HASH,
                deadline=400,
                refresh_policy="if_needed",
            )
            if at < 400:
                assert evidence.status == "observed_current"
            else:
                assert evidence.reason == "observation_deadline"
        elif route == "refresh":
            peer.reply = {
                "success": True,
                "source_freshness": {
                    **current(),
                    "status": "incomplete",
                    "reason": "compilation_evidence_required",
                },
            }

            async def before(name, params):
                if name == command:
                    peer.reply = {"success": True, "source_freshness": current()}
                    return register()
                return None

            evidence = await source_freshness.ensure_source_freshness(
                object(),
                instance=A_HASH,
                deadline=400,
                refresh_policy="if_needed",
                before_dispatch=before,
            )
            if at < 400:
                assert evidence.status == "observed_current"
            else:
                assert evidence.reason == "refresh_not_dispatched"
        else:
            if route == "verify":
                io = verification.VerificationIO(SimpleNamespace(instance=A_HASH), target)
                monkeypatch.setattr(io, "authorize", AsyncMock(return_value=target))
                result = await io.native(command, {}, 400, before_send=register)
            else:
                result = await quality.ScriptQualityService()._send(
                    target, A_HASH, {"action": "analyze"}, 400, before_send=register
                )
            assert result["success"] is (at < 400)
            if at >= 400:
                assert isinstance(result, native_arbitration.VerifiedNotDispatched)
        assert clock.now == at
        assert [f["name"] for f in peer.executes].count(command) == int(at < 400)
        assert refused == ([] if at < 400 or route == "observe" else [command])
    finally:
        await hub.shutdown()

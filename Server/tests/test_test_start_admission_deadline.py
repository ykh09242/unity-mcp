"""A late observation or queued admission cannot create a new test job."""

import asyncio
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

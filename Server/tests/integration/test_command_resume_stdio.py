"""Owned authenticated TCP peers exercise continuation and separate cancellation sockets."""

import asyncio
from contextlib import contextmanager
import json
import secrets
import socket
import struct
import sys
import threading
import time
from unittest.mock import AsyncMock, Mock

import pytest

from core.config import config
from models.models import UnityInstanceInfo
from services import command_progress as progress
from tests.test_stdio_command_progress import RecordingContext, _control, _write
from tests.timing import watchdog_timeout
from transport.legacy import unity_connection as uc
from transport.legacy.stdio_auth import authentication_proof
from tests.receipt_resume_support import prepared_receipt

TOKEN = "owned-command-resume-token-" + "x" * 32
EDITOR = "e" * 32


def read_frame(peer):
    def exact(count):
        data = bytearray()
        while len(data) < count:
            chunk = peer.recv(count - len(data))
            if not chunk:
                raise EOFError
            data.extend(chunk)
        return bytes(data)

    size = struct.unpack(">Q", exact(8))[0]
    assert 0 < size < 65536
    return json.loads(exact(size))


def send_frame(peer, value):
    payload = json.dumps(value).encode()
    peer.sendall(struct.pack(">Q", len(payload)) + payload)


def result(command, state, value):
    waiting = state in {"queued", "executing"}
    return {
        "command_resume": {
            "version": 1,
            "invocation_id": command["resume"]["invocation_id"],
            "editor_session_id": command["resume"]["editor_session_id"],
            "state": state,
        },
        "payload": {
            "native_arbitration": {
                **command["arbitration"],
                "disposition": "not_started" if waiting else "started",
                "retryable": waiting,
                **({"reason": "operation_busy"} if waiting else {}),
            },
            "payload": value
            if value.get("status") == "error"
            else {"status": "success", "result": value},
        },
    }


@contextmanager
def resume_peer(
    mode="completed",
    reloads=1,
    *,
    origin=False,
    business_result=None,
    clock_sample=None,
    progress_callback=None,
):
    listener = socket.socket()
    listener.bind(("127.0.0.1", 0))
    listener.listen(4)
    listener.settimeout(watchdog_timeout(5))
    commands = []
    failures = []
    started = threading.Event()
    canceled = threading.Event()
    workers = []

    def serve_peer(peer, attempt):
        try:
            with peer:
                peer.settimeout(watchdog_timeout(5))
                generation, challenge, session = (
                    f"{1 if mode in ('cancel', 'cancel_after_completion') else attempt + 1:032x}",
                    secrets.token_hex(32),
                    secrets.token_hex(16),
                )
                peer.sendall(
                    f"WELCOME UNITY-MCP 2 FRAMING=1 AUTH=HMAC-SHA256 SERVER={generation} CHALLENGE={challenge}\n".encode()
                )
                request = read_frame(peer)
                nonce = request["client_nonce"]
                assert request["proof"] == authentication_proof(
                    TOKEN, ["client", generation, challenge, nonce]
                )
                send_frame(
                    peer,
                    {
                        "type": "authenticated",
                        "version": 2,
                        "session_id": session,
                        "proof": authentication_proof(
                            TOKEN, ["server", generation, challenge, nonce, session]
                        ),
                        "capabilities": [
                            "native_arbitration_v1",
                            "command_resume_v1",
                            *(["command_progress_v1"] if progress_callback is not None else []),
                            *(["command_resume_origin_v1"] if origin else []),
                            *(["command_resume_clock_v1"] if clock_sample is not None else []),
                        ],
                        **(
                            {"resume_clock_unix_ms": clock_sample + attempt * 5000}
                            if clock_sample is not None
                            else {}
                        ),
                        "arbitration_generation": generation,
                        "resume_generation": "f" * 32 if mode == "cold" and attempt else EDITOR,
                    },
                )
                if mode == "reset_header" and attempt:
                    # Issue an actual TCP reset after authentication, before any
                    # byte of the next request. Nothing can confirm the first write.
                    assert started.wait(watchdog_timeout(5))
                    linger = struct.pack("HH" if sys.platform == "win32" else "ii", 1, 0)
                    peer.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER, linger)
                    peer.close()
                    canceled.set()
                    return
                try:
                    command = read_frame(peer)
                    prelude = None
                    if command.get("type") == "command_progress_begin":
                        prelude, command = command, read_frame(peer)
                except EOFError:
                    assert (mode in ("cold", "catalog_changed", "other_path") and attempt == 1) or (
                        mode == "preflight" and not attempt
                    )
                    return
                commands.append(command)
                if progress_callback is not None:
                    progress_callback(peer, command, attempt, prelude)
                if mode in {"cancel", "cancel_after_completion"}:
                    control = command["resume"]["action"] == "cancel"
                    if control:
                        canceled.set()
                    else:
                        started.set()
                        assert canceled.wait(watchdog_timeout(5))
                    state = "completed" if mode == "cancel_after_completion" else "canceled"
                    value = (
                        {"status": "error", "error": "Original handler failed"}
                        if state == "completed"
                        else {
                            "status": "error",
                            "code": "command_resume_canceled",
                            "error": "Command continuation state: canceled",
                        }
                    )
                    send_frame(peer, result(command, state, value))
                    if control:
                        assert peer.recv(1) == b""  # The control socket is owned by cleanup.
                elif mode == "queue_capacity" and attempt == reloads:
                    resume = command.get("resume")
                    fresh = resume is None or resume["action"] == "new"
                    capacity = "command_queue_capacity"
                    refusal = {
                        "native_arbitration": {
                            **command["arbitration"],
                            "disposition": "not_started",
                            "retryable": False,
                            "reason": capacity,
                        },
                        "payload": {
                            "status": "error",
                            "success": False,
                            "error": "Command queue capacity reached",
                            "code": capacity,
                            "data": {
                                "reason": capacity,
                                "execution": "not_started",
                                "dispatch": "not_dispatched",
                            }
                            if fresh
                            else {},
                        },
                    }
                    if business_result is not None:
                        refusal["payload"].update(business_result)
                    if resume:
                        refusal = {
                            "command_resume": result(
                                command, "unavailable" if fresh else "unknown", {}
                            )["command_resume"],
                            "payload": refusal,
                        }
                    send_frame(peer, refusal)
                    ping = read_frame(peer)
                    commands.append(ping)
                    assert ping["type"] == "ping"
                    send_frame(
                        peer,
                        {
                            "native_arbitration": {
                                **ping["arbitration"],
                                "disposition": "started",
                                "retryable": False,
                            },
                            "payload": {"status": "success", "result": {"message": "pong"}},
                        },
                    )
                elif mode in {"queued_then_offline", "applied_then_offline"}:
                    send_frame(
                        peer,
                        result(
                            command, "queued", {"status": "error", "code": "command_resume_queued"}
                        ),
                    )
                    if mode == "applied_then_offline":
                        commands.append(read_frame(peer))
                        started.set()  # The mutation is applied but its reply is lost.
                elif mode == "executing" and attempt < reloads:
                    send_frame(peer, result(command, "executing", {"status": "error"}))
                elif attempt >= reloads:
                    value = (
                        business_result
                        if business_result is not None
                        else {"success": True, "data": {"applied": 1, "receipt": "original"}}
                    )
                    if mode == "unknown":
                        value = {
                            "status": "error",
                            "code": "command_outcome_unknown",
                            "error": "Command continuation state: unknown",
                        }
                    state = mode if mode in {"unknown", "unavailable"} else "completed"
                    reply = result(command, state, value)
                    if mode == "malformed":
                        reply["command_resume"]["invocation_id"] = "0" * 32
                    send_frame(peer, reply)
        except (OSError, AssertionError, EOFError) as error:
            failures.append(error)

    def serve():
        try:
            for attempt in range(reloads + 1):
                peer, _ = listener.accept()
                worker = threading.Thread(target=serve_peer, args=(peer, attempt))
                workers.append(worker)
                worker.start()
        except OSError as error:
            failures.append(error)

    acceptor = threading.Thread(target=serve)
    acceptor.start()
    try:
        yield listener.getsockname()[1], commands, started, canceled
    finally:
        canceled.set()
        acceptor.join(watchdog_timeout(5))
        listener.close()
        for worker in workers:
            worker.join(watchdog_timeout(5))
        assert not acceptor.is_alive()
        assert not any(worker.is_alive() for worker in workers)
        assert not failures


def configure(monkeypatch, port, reconnect_failures=0, *, replacement_path=None):
    connection = uc.UnityConnection(
        host="127.0.0.1",
        port=port,
        instance_id="Owned@deadbeef",
        auth_token_provider=lambda _: TOKEN,
    )

    selections = 0

    def select(instance):
        nonlocal selections, reconnect_failures
        assert instance in {None, "Owned@deadbeef"}
        if not connection.sock:
            if selections and reconnect_failures:
                reconnect_failures -= 1
                raise ConnectionError("Editor is still reloading")
            selections += 1
            connection.selected_target = UnityInstanceInfo(
                id=connection.instance_id,
                name="Owned",
                path=replacement_path if selections > 1 and replacement_path else "/Owned/Assets",
                hash="deadbeef",
                port=port,
                status="running",
                listener_generation=f"{selections:032x}",
            )
            assert connection.connect()
        return connection

    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(config, "transport_mode", "stdio")
    pool = uc.UnityConnectionPool()
    pool._connections[connection.instance_id] = connection
    monkeypatch.setattr(uc, "_unity_connection_pool", pool)
    monkeypatch.setattr(uc, "get_unity_connection", select)
    monkeypatch.setattr(uc, "read_status_file", lambda *_: None)
    return connection


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "command,params,reloads",
    [
        ("manage_reference_graph", {"action": "inventory"}, 0),
        ("read_console", {"action": "get"}, 0),
        ("read_console", {"action": "clear"}, 0),
        ("manage_scene", {"action": "save"}, 0),
        ("manage_scene", {"action": "save"}, 1),
    ],
)
async def test_stdio_queue_capacity_keeps_socket_and_original_uncertainty(
    monkeypatch, command, params, reloads
):
    from transport.native_arbitration import VerifiedQueueRefusal

    with resume_peer("queue_capacity", reloads=reloads) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        try:
            response = await uc.async_send_command_with_retry(
                command, params, instance_id=connection.instance_id, _preserve_queue_refusal=True
            )
            sock = connection.sock
            assert sock is not None
            assert connection.send_command("ping", {}) == {"message": "pong"}
            assert connection.sock is sock
            assert [c["type"] for c in commands] == [command] * (reloads + 1) + ["ping"]
            assert ("resume" in commands[0]) is (
                command == "manage_scene" or params["action"] == "clear"
            )
            assert isinstance(response, VerifiedQueueRefusal) is (reloads == 0)
            if reloads:
                assert commands[1]["resume"]["action"] == "resume"
                assert response["data"]["reason"] == "outcome_unknown"
                assert "execution" not in response["data"]
            else:
                assert response["data"]["reason"] == "command_queue_capacity"
                assert response["data"]["execution"] == "not_started"
                assert response["data"]["dispatch"] == "not_dispatched"
        finally:
            connection.disconnect()


@pytest.mark.asyncio
@pytest.mark.parametrize("contradiction", [{"execution": "unknown"}, {"job_id": "existing"}])
async def test_normalized_queue_error_cannot_upgrade_contradictory_write_receipt(
    monkeypatch, contradiction
):
    from transport.native_arbitration import VerifiedQueueRefusal

    raw_data = {
        "reason": "command_queue_capacity",
        "execution": "not_started",
        "dispatch": "not_dispatched",
        **contradiction,
    }
    with resume_peer("queue_capacity", reloads=0, business_result={"data": raw_data}) as (
        port,
        commands,
        _,
        _,
    ):
        connection = configure(monkeypatch, port)
        try:
            response = await uc.async_send_command_with_retry(
                "manage_scene",
                {"action": "save"},
                instance_id=connection.instance_id,
                _preserve_queue_refusal=True,
            )
            assert connection.send_command("ping", {}) == {"message": "pong"}
            assert commands[0]["resume"]["action"] == "new"
            assert response["data"]["execution"] == "not_started"
            assert not isinstance(response, VerifiedQueueRefusal)
        finally:
            connection.disconnect()


@pytest.mark.asyncio
@pytest.mark.parametrize("command", ["get_editor_state", "get_compile_job"])
async def test_public_read_recognizes_negotiated_stdio_queue_refusal(monkeypatch, command):
    from services.resources import editor_state
    from services.tools import get_compile_job
    from tests.integration.test_helpers import DummyContext

    with resume_peer("queue_capacity", reloads=0) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        owner = editor_state if command == "get_editor_state" else get_compile_job
        monkeypatch.setattr(
            owner, "get_unity_instance_from_context", AsyncMock(return_value=connection.instance_id)
        )
        try:
            if command == "get_editor_state":
                result = await editor_state.get_editor_state(DummyContext())
            else:
                result = await get_compile_job.get_compile_job(DummyContext(), "a" * 32)
            sock = connection.sock
            assert sock is not None
            assert connection.send_command("ping", {}) == {"message": "pong"}
            assert connection.sock is sock
            assert [item["type"] for item in commands] == [command, "ping"]
            assert "resume" not in commands[0]
            if command == "get_editor_state":
                assert result.success is False
                assert result.data["reason"] == "command_queue_capacity"
                assert result.data["execution"] == "not_started"
                assert "schema_version" not in result.data
            else:
                assert result.data["outcome"] == "unknown"
                assert result.data["reason"] == "observation_rejected"
        finally:
            connection.disconnect()


@pytest.mark.asyncio
async def test_completed_result_limit_preserves_execution_on_stdio(monkeypatch):
    payload = {"status": "error", "code": "result_payload_limit"}
    with resume_peer(reloads=0, business_result=payload) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        try:
            response = await uc.async_send_command_with_retry(
                "manage_scene", {"action": "save"}, instance_id=connection.instance_id
            )
            assert not response["success"]
            assert response["data"]["execution"] == "completed"
            assert response["data"]["reason"] == "result_payload_limit"
            assert "Do not repeat" in response["message"]
            assert len(commands) == 1
        finally:
            connection.disconnect()


@pytest.mark.asyncio
async def test_stdio_unavailable_journal_retains_health_without_replaying(monkeypatch):
    health = {
        "state": "unavailable",
        "reason": "snapshot_invalid",
        "recovery_allowed": False,
        "recovery_action": "inspect_storage_without_reset",
        "capacity": {"occupied": 0},
    }
    payload = {
        "status": "error",
        "code": "command_resume_unavailable",
        "command_resume_health": health,
    }
    with resume_peer("unavailable", reloads=0, business_result=payload) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        try:
            response = await uc.async_send_command_with_retry(
                "manage_scene", {"action": "save"}, instance_id=connection.instance_id
            )
            assert len(commands) == 1
            assert response["data"]["reason"] == "outcome_unknown"
            assert response["data"]["command_resume_health"] == health
            assert response["hint"] == "inspect_state_before_retry"
        finally:
            connection.disconnect()


@pytest.mark.asyncio
@pytest.mark.parametrize("asynchronous", [True, False], ids=["async", "sync"])
async def test_stdio_reload_keeps_progress_bound_to_original_foreground(monkeypatch, asynchronous):
    # Given: an executing batch loses its authenticated wire after a visible settled item.
    ctx = RecordingContext()
    preludes = []

    def observe(peer, command, attempt, prelude):
        if prelude is None:
            return
        preludes.append(prelude)
        if attempt:
            assert command["resume"]["action"] == "resume"
            assert preludes[0]["id"] != prelude["id"]
            _write(peer, _control(preludes[0]["id"], completed=2))
        _write(peer, _control(prelude["id"], completed=attempt + 1))
        assert ctx.acknowledged.wait(watchdog_timeout())
        ctx.acknowledged.clear()

    with resume_peer(progress_callback=observe) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        monkeypatch.setattr(config, "command_total_timeout", 10.0)
        params = {"commands": [{"tool": "manage_scene", "params": {"action": "save"}}] * 2}
        try:
            async with progress.foreground_progress(ctx):
                sink = progress.claim_command_progress(total=2)
                # When: the original sender reconnects and continues under the original identity.
                function = (
                    uc.async_send_command_with_retry if asynchronous else uc.send_command_with_retry
                )
                options = {"instance_id": connection.instance_id, "_progress": sink}
                invocation = (
                    function("batch_execute", params, **options)
                    if asynchronous
                    else asyncio.to_thread(function, "batch_execute", params, **options)
                )
                ctx.command = asyncio.create_task(invocation)
                value = await asyncio.wait_for(ctx.command, watchdog_timeout())
            # Then: both settled counts reach the same foreground, without mutation replay.
            assert len(preludes) == 2, "Reload cleanup permanently closed the logical reporter"
            assert [call[0] for call in ctx.calls] == [1, 2]
            assert value["success"]
            assert commands[1]["resume"] == {**commands[0]["resume"], "action": "resume"}
            assert commands[1]["params"] == commands[0]["params"]
            assert not sink.offer(progress.CommandProgressUpdate(2, 2, "batch_items"))
        finally:
            connection.disconnect()


@pytest.mark.asyncio
async def test_native_cancel_wait_revokes_business_progress_before_control_reply(monkeypatch):
    # Given: negotiated progress/resume uses distinct held business and cancellation sockets.
    ctx = RecordingContext()
    control_received, send_late = threading.Event(), threading.Event()
    release_control, release_business = threading.Event(), threading.Event()
    processed = asyncio.Event()
    loop = asyncio.get_running_loop()
    claimed = []
    monkeypatch.setattr(progress, "_SEND_INTERVAL", 0)

    def observe(peer, command, _attempt, prelude):
        if command["resume"]["action"] == "cancel":
            assert prelude is None
            control_received.set()
            assert release_control.wait(watchdog_timeout())
        else:
            assert prelude is not None
            _write(peer, _control(prelude["id"]))
            assert ctx.acknowledged.wait(watchdog_timeout())
            assert send_late.wait(watchdog_timeout())
            _write(peer, _control(prelude["id"], completed=2))
            assert release_business.wait(watchdog_timeout())

    with resume_peer("cancel", progress_callback=observe) as (port, _, _, _):
        connection = configure(monkeypatch, port)
        original_offer = connection._offer_stdio_progress

        def observed_offer(sink, command_id, raw):
            original_offer(sink, command_id, raw)
            if json.loads(raw)["completed"] == 2:
                loop.call_soon_threadsafe(processed.set)

        monkeypatch.setattr(connection, "_offer_stdio_progress", observed_offer)

        async def invocation():
            async with progress.foreground_progress(ctx):
                sink = progress.claim_command_progress(total=2)
                claimed.append(sink)
                return await uc.async_send_command_with_retry(
                    "batch_execute",
                    {"commands": [{"tool": "manage_scene", "params": {"action": "save"}}] * 2},
                    instance_id=connection.instance_id,
                    _progress=sink,
                )

        ctx.command = asyncio.create_task(invocation())
        try:
            assert await asyncio.wait_for(ctx.received.get(), watchdog_timeout()) == 1
            # When: cancellation delivery is pending and the original business wire reports again.
            ctx.command.cancel()
            assert await asyncio.to_thread(control_received.wait, watchdog_timeout())
            assert not ctx.command.done()
            assert connection._async_admission(loop).in_use()
            send_late.set()
            await asyncio.wait_for(processed.wait(), watchdog_timeout())
            for _ in range(6):
                await asyncio.sleep(0)
            # Then: reporting authority is revoked before the control reply or foreground exit.
            assert [call[0] for call in ctx.calls] == [1]
            assert not ctx.command.done()
            assert connection._async_admission(loop).in_use()
        finally:
            send_late.set()
            release_business.set()
            release_control.set()
            with pytest.raises(asyncio.CancelledError):
                await asyncio.wait_for(ctx.command, watchdog_timeout())
            async with asyncio.timeout(watchdog_timeout()):
                while connection._async_admission(loop).in_use():
                    await asyncio.sleep(0.001)
            connection.disconnect()
        assert not claimed[0].offer(progress.CommandProgressUpdate(2, 2, "batch_items"))


@pytest.mark.parametrize("skew_ms", [-60000, 60000])
@pytest.mark.parametrize("asynchronous", [False, True])
@pytest.mark.asyncio
async def test_negotiated_editor_clock_survives_tcp_reload(monkeypatch, skew_ms, asynchronous):
    sample = int(time.time() * 1000) + skew_ms - 2000
    with resume_peer(clock_sample=sample) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        monkeypatch.setattr(config, "command_total_timeout", 10.0)
        try:
            if asynchronous:
                value = await uc.async_send_command_with_retry(
                    "manage_scene", {"action": "save"}, instance_id=connection.instance_id
                )
            else:
                value = uc.send_command_with_retry(
                    "manage_scene", {"action": "save"}, instance_id=connection.instance_id
                )
            value = value.model_dump() if hasattr(value, "model_dump") else value
            assert value["success"]
            assert len(commands) == 2
            assert sample + 9000 <= commands[0]["resume"]["deadline_unix_ms"] <= sample + 11000
            assert commands[1]["resume"] == {**commands[0]["resume"], "action": "resume"}
        finally:
            connection.disconnect()


def expire_on_failed_reconnect(monkeypatch):
    """Let the real peer reach the wire cut before advancing the transport clock."""
    select_connection = uc.get_unity_connection
    clock = Mock(wraps=time)
    budget = watchdog_timeout(5)
    expired = threading.Event()

    def reconnect(instance):
        try:
            return select_connection(instance)
        except ConnectionError:
            clock.monotonic.return_value = time.monotonic() + budget
            expired.set()
            raise

    monkeypatch.setattr(uc, "time", clock)
    monkeypatch.setattr(uc, "get_unity_connection", reconnect)
    monkeypatch.setattr(config, "command_total_timeout", budget)
    return expired


@pytest.mark.parametrize("asynchronous", [True, False])
@pytest.mark.parametrize("applied", [True, False])
@pytest.mark.parametrize("skew_ms", [None, -60000, 60000])
@pytest.mark.asyncio
async def test_deadline_after_queued_proof_uses_latest_wire_attempt(
    monkeypatch, asynchronous, applied, skew_ms
):
    mode = "applied_then_offline" if applied else "queued_then_offline"
    sample = int(time.time() * 1000) + skew_ms if skew_ms is not None else None
    with resume_peer(mode, reloads=0, clock_sample=sample) as (port, commands, mutation, _):
        connection = configure(monkeypatch, port, reconnect_failures=1000)
        expired = expire_on_failed_reconnect(monkeypatch)
        try:
            args = ("manage_scene", {"action": "save"})
            if asynchronous:
                response = await uc.async_send_command_with_retry(
                    *args, instance_id=connection.instance_id
                )
            else:
                response = uc.send_command_with_retry(*args, instance_id=connection.instance_id)
            assert expired.is_set()
            assert mutation.is_set() is applied
            if applied:
                assert len(commands) == 2
                assert commands[1]["resume"] == {**commands[0]["resume"], "action": "resume"}
                assert commands[1]["params"] == commands[0]["params"]
                assert response.data["reason"] == "outcome_unknown"
                assert response.hint == "inspect_state_before_retry"
            else:
                assert len(commands) == 1
                assert response.data == {
                    "reason": "command_deadline_exceeded",
                    "dispatch": "not_dispatched",
                }
        finally:
            connection.disconnect()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "business",
    [
        {"message": {"id": 1}},
        {"error": ["detail"]},
        {"data": "raw", "count": 2},
        {"success": True, "message": {"id": 1}},
    ],
)
async def test_completed_custom_result_survives_stdio_delivery(monkeypatch, business):
    from fastmcp import FastMCP
    from models.models import ToolDefinitionModel
    from services.custom_tool_service import CustomToolService

    with resume_peer(reloads=0, business_result=business) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        monkeypatch.setattr(CustomToolService, "_instance", None)
        service = CustomToolService(FastMCP("custom-stdio-result"), project_scoped_tools=True)
        name = "fixture_custom_result"
        service._register_project_tools("deadbeef", [ToolDefinitionModel(name=name)])
        try:
            response = await service.execute_tool("deadbeef", name, connection.instance_id)
            assert response.success
            assert response.data == business
            assert [command["type"] for command in commands] == [name]
        finally:
            connection.disconnect()


@pytest.mark.asyncio
async def test_malformed_tcp_resume_proof_is_unknown_and_retires_connection(monkeypatch):
    with resume_peer("malformed", reloads=0) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        try:
            value = await uc.async_send_command_with_retry(
                "manage_scene", {"action": "save"}, instance_id=connection.instance_id
            )
            value = value.model_dump() if hasattr(value, "model_dump") else value
            assert value["data"]["reason"] == "outcome_unknown"
            assert value["hint"] == "inspect_state_before_retry"
            assert connection.sock is None
            assert len(commands) == 1
        finally:
            connection.disconnect()


def cut_reply(peer, command, attempt, _prelude):
    if not attempt:
        assert command["resume"]["action"] == "new"
        peer.sendall(struct.pack(">Q", 1024) + b'{"command_resume":')
        peer.shutdown(socket.SHUT_WR)


@pytest.mark.asyncio
@pytest.mark.parametrize("asynchronous", [False, True])
async def test_partial_reply_then_reset_during_resume_header_keeps_original_uncertainty(
    monkeypatch, asynchronous
):
    import select

    with resume_peer("reset_header", progress_callback=cut_reply) as (
        port,
        commands,
        started,
        closed,
    ):
        connection = configure(monkeypatch, port)
        select_connection = uc.get_unity_connection

        class HeaderBarrier:
            def __init__(self, peer):
                self.peer = peer

            def __getattr__(self, name):
                return getattr(self.peer, name)

            def sendall(self, payload):
                assert len(payload) == 8
                started.set()
                assert closed.wait(watchdog_timeout(5))
                assert select.select([self.peer], [], [], watchdog_timeout(5))[0]
                self.peer.sendall(payload)

        def reconnect(instance):
            if closed.is_set():
                raise ConnectionError("The Editor has not come back")
            conn = select_connection(instance)
            if commands and not isinstance(conn.sock, HeaderBarrier):
                conn.sock = HeaderBarrier(conn.sock)
            return conn

        monkeypatch.setattr(uc, "get_unity_connection", reconnect)
        monkeypatch.setattr(config, "max_retries", 0)
        expire_on_failed_reconnect(monkeypatch)
        try:
            with prepared_receipt("deadbeef") as receipt:
                send = (
                    uc.async_send_command_with_retry if asynchronous else uc.send_command_with_retry
                )
                value = send("manage_scene", {"action": "save"}, instance_id=connection.instance_id)
                if asynchronous:
                    value = await value
                value = value.model_dump() if hasattr(value, "model_dump") else value
                assert started.is_set() and closed.is_set()
                assert value["data"]["reason"] == "outcome_unknown"
                assert value["hint"] == "inspect_state_before_retry"
                assert len(commands) == 1
                if asynchronous:
                    assert receipt.native_unknown
        finally:
            connection.disconnect()


@pytest.mark.parametrize("cut", [None, cut_reply])
@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["completed", "cold"])
@pytest.mark.parametrize("asynchronous", [False, True])
async def test_receipt_enabled_tcp_reconnect_keeps_original_invocation(
    monkeypatch, mode, asynchronous, cut
):
    with resume_peer(mode, progress_callback=cut) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        try:
            with prepared_receipt("deadbeef"):
                if asynchronous:
                    value = await uc.async_send_command_with_retry(
                        "manage_scene", {"action": "save"}, instance_id=connection.instance_id
                    )
                else:
                    value = uc.send_command_with_retry(
                        "manage_scene", {"action": "save"}, instance_id=connection.instance_id
                    )
            value = value.model_dump() if hasattr(value, "model_dump") else value
            if mode == "cold":
                assert value["data"]["reason"] == "outcome_unknown"
                assert len(commands) == 1
            else:
                assert value["data"]["applied"] == 1
                assert len(commands) == 2
                assert commands[1]["resume"] == {**commands[0]["resume"], "action": "resume"}
        finally:
            connection.disconnect()


@pytest.mark.asyncio
async def test_origin_extension_reaches_authenticated_tcp_for_read_preflight(monkeypatch):
    from transport.command_resume import queued_origin

    with resume_peer(reloads=0, origin=True) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        token = queued_origin.set("a" * 32)
        try:
            value = await uc.async_send_command_with_retry(
                "get_editor_state", {}, instance_id=connection.instance_id
            )
            assert value["success"]
            assert commands[0]["resume"]["origin_generation"] == "a" * 32
        finally:
            queued_origin.reset(token)
            connection.disconnect()


@pytest.mark.parametrize("mode", ["queued", "completed", "unknown", "cold", "other_path"])
@pytest.mark.parametrize("asynchronous", [False, True])
@pytest.mark.asyncio
async def test_tcp_reconnect_retains_invocation_and_never_creates_a_new_command(
    monkeypatch, mode, asynchronous
):
    # Given a mutually authenticated peer that loses its original command reply.
    with resume_peer(mode) as (port, commands, _, _):
        connection = configure(
            monkeypatch,
            port,
            replacement_path="/Other/Owned/Assets" if mode == "other_path" else None,
        )
        try:
            # When the still-live sender continues through its original API.
            if asynchronous:
                value = await uc.async_send_command_with_retry(
                    "manage_scene", {"action": "save"}, instance_id=connection.instance_id
                )
            else:
                value = uc.send_command_with_retry(
                    "manage_scene", {"action": "save"}, instance_id=connection.instance_id
                )
            # Then every attempted continuation keeps the original wire identity and deadline.
            value = value.model_dump() if hasattr(value, "model_dump") else value
            if mode in {"unknown", "cold", "other_path"}:
                assert value["data"]["reason"] == "outcome_unknown"
            else:
                assert value == {"success": True, "data": {"applied": 1, "receipt": "original"}}
            assert len(commands) == (1 if mode in {"cold", "other_path"} else 2)
            if len(commands) == 2:
                assert commands[1]["resume"] == {**commands[0]["resume"], "action": "resume"}
                assert commands[1]["params"] == commands[0]["params"]
        finally:
            connection.disconnect()


@pytest.mark.asyncio
async def test_blender_import_resumes_original_invocation_after_reply_loss(monkeypatch):
    from services.tools import blender_bridge as bridge

    with resume_peer("completed") as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        monkeypatch.setattr(
            bridge,
            "get_unity_instance_from_context",
            AsyncMock(return_value=connection.instance_id),
        )
        try:
            result = await bridge.blender_bridge(None, action="import_model")
            assert result == {"success": True, "data": {"applied": 1, "receipt": "original"}}
            assert len(commands) == 2
            first, resumed = commands[0], commands[1]
            assert first["type"] == resumed["type"] == "blender_bridge"
            assert first["params"] == resumed["params"] == {"action": "import_model"}
            assert first["resume"]["action"] == "new"
            assert resumed["resume"] == {**first["resume"], "action": "resume"}
        finally:
            connection.disconnect()


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["preflight", "completed", "executing"])
async def test_mutation_reload_preflight_preserves_dispatched_invocation(monkeypatch, mode):
    from services.tools import refresh_unity

    with resume_peer(mode) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        reload_hint = {"reason": "reloading"}
        observations = iter([reload_hint, None] if mode == "preflight" else [None, reload_hint])
        monkeypatch.setattr(uc, "read_status_file", lambda *_: next(observations, None))
        ready_at = []

        async def ready(_ctx):
            ready_at.append(len(commands))
            assert len(commands) != 1 or mode == "preflight"
            return True, 0

        monkeypatch.setattr(refresh_unity, "wait_for_editor_ready", ready)
        try:
            response = await refresh_unity._send_mutation(
                None, connection.instance_id, "manage_scene", {"action": "save"}
            )
            assert response["data"] == {"applied": 1, "receipt": "original"}
            assert commands[0]["resume"]["action"] == "new"
            if mode == "preflight":
                assert ready_at == [0, 1]
            else:
                assert ready_at == [2]
                assert commands[1]["params"] == commands[0]["params"]
                assert commands[1]["resume"] == {
                    **commands[0]["resume"],
                    "action": "status" if mode == "executing" else "resume",
                }
        finally:
            connection.disconnect()


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["cancel", "cancel_after_completion"])
async def test_cancel_uses_separate_authenticated_socket_and_stops_queued_worker(monkeypatch, mode):
    # Given a native queue holding the original authenticated connection's response.
    with resume_peer(mode) as (port, commands, started, canceled):
        connection = configure(monkeypatch, port)
        gate = connection._async_admission(asyncio.get_running_loop())
        params = {"action": "save"}
        pending = asyncio.create_task(
            uc.async_send_command_with_retry(
                "manage_scene", params, instance_id=connection.instance_id
            )
        )
        assert await asyncio.to_thread(started.wait, watchdog_timeout(5))
        params["action"] = "delete"
        try:
            # When its MCP caller explicitly cancels.
            pending.cancel()
            with pytest.raises(asyncio.CancelledError):
                await pending
            # Then a second authenticated connection tombstones that exact invocation.
            assert canceled.is_set()
            assert len(commands) == 2
            assert commands[1]["resume"] == {**commands[0]["resume"], "action": "cancel"}
            assert commands[1]["params"] == commands[0]["params"]
            await asyncio.wait_for(gate.acquire(), watchdog_timeout(5))
            gate.release()
            assert not gate.in_use()
        finally:
            connection.disconnect()


@pytest.mark.asyncio
async def test_cancel_does_not_follow_a_retargeted_business_connection(monkeypatch):
    with resume_peer("cancel", reloads=0) as (port, commands, started, canceled):
        connection = configure(monkeypatch, port)
        pending = asyncio.create_task(
            uc.async_send_command_with_retry(
                "manage_scene", {"action": "save"}, instance_id=connection.instance_id
            )
        )
        assert await asyncio.to_thread(started.wait, watchdog_timeout(5))
        try:
            # Keep the original ID and authenticated session, but lose its project.
            connection.selected_target.path = "/Other/Owned/Assets"
            controls = []
            monkeypatch.setattr(
                uc.UnityConnection, "connect", lambda *args, **kwargs: controls.append(1) or False
            )
            pending.cancel()
            with pytest.raises(asyncio.CancelledError):
                await pending
            assert not controls
            assert [entry["resume"]["action"] for entry in commands] == ["new"]
        finally:
            canceled.set()
            connection.disconnect()


@pytest.mark.asyncio
async def test_repeated_tcp_reloads_keep_one_original_invocation(monkeypatch):
    # Given two consecutive reloads interrupting the same queued invocation.
    with resume_peer("queued", reloads=2) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        try:
            # When the original async sender remains alive through both reloads.
            value = await uc.async_send_command_with_retry(
                "manage_scene",
                {"action": "save"},
                instance_id=connection.instance_id,
            )
            # Then every continuation retains the one original identity and deadline.
            assert value["data"]["applied"] == 1
            assert len(commands) == 3
            assert (
                commands[1]["resume"]
                == commands[2]["resume"]
                == {**commands[0]["resume"], "action": "resume"}
            )
        finally:
            connection.disconnect()


@pytest.mark.parametrize("asynchronous", [False, True])
@pytest.mark.asyncio
async def test_temporary_reconnect_failure_keeps_the_original_sender_waiting(
    monkeypatch, asynchronous
):
    # Given a queued command whose Editor is temporarily unavailable after disconnect.
    with resume_peer("queued") as (port, commands, _, _):
        connection = configure(monkeypatch, port, reconnect_failures=1)
        try:
            # When the still-live sender encounters a failed reconnect before recovery.
            if asynchronous:
                value = await uc.async_send_command_with_retry(
                    "manage_scene", {"action": "save"}, instance_id=connection.instance_id
                )
            else:
                value = uc.send_command_with_retry(
                    "manage_scene", {"action": "save"}, instance_id=connection.instance_id
                )
            # Then recovery continues under the same invocation instead of failing or creating work.
            assert value["data"]["applied"] == 1
            assert commands[1]["resume"] == {**commands[0]["resume"], "action": "resume"}
        finally:
            connection.disconnect()


@pytest.mark.asyncio
async def test_verification_cancel_reaches_the_stdio_writer_before_its_first_frame(monkeypatch):
    from transport.native_arbitration import (
        VerifiedNotDispatched,
        start_cancelled,
        wait_for_dispatch,
    )
    from transport.unity_transport import send_with_unity_instance

    with resume_peer("preflight", reloads=0) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        signal = threading.Event()
        signal.set()
        token = start_cancelled.set(signal)
        try:
            result = await wait_for_dispatch(
                send_with_unity_instance(
                    uc.async_send_command_with_retry,
                    connection.instance_id,
                    "run_tests",
                    {"mode": "EditMode"},
                    retry_on_reload=False,
                ),
                watchdog_timeout(5),
                command="run_tests",
                starting=True,
                on_refusal=None,
            )
            assert isinstance(result, VerifiedNotDispatched), result
            assert commands == []
        finally:
            start_cancelled.reset(token)
            connection.disconnect()


@pytest.mark.asyncio
async def test_catalog_rejection_after_lost_stdio_reply_is_unknown(monkeypatch):
    class Guard:
        count = 0

        def select_stdio(self, connection):
            pass

        def check_stdio(self, connection):
            self.count += 1
            # Both admission and the original body are authorized.
            return self.count <= 2

    with resume_peer("catalog_changed") as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        try:
            result = await uc.async_send_command_with_retry(
                "custom_write", {}, instance_id=connection.instance_id, _catalog_guard=Guard()
            )
            assert result["data"]["reason"] == "outcome_unknown"
            assert result["data"]["cause"] == "custom_tool_catalog_changed"
            assert len(commands) == 1
        finally:
            connection.disconnect()


@pytest.mark.parametrize("mode", ["fin", "replaced"])
def test_synchronous_first_resume_body_requires_selected_session(monkeypatch, mode):
    with resume_peer("preflight", reloads=0) as (port, commands, _, _):
        connection = configure(monkeypatch, port)

        def changed():
            if mode == "fin":
                connection.disconnect()
            else:
                connection.session_generation = "replacement"

        monkeypatch.setattr(connection, "_ensure_live_connection", changed)
        try:
            result = uc.send_command_with_retry(
                "manage_gameobject",
                {"action": "delete", "target": 123},
                instance_id=connection.instance_id,
            )
            assert commands == []
            assert result["data"] == {
                "reason": "observation_generation_changed",
                "dispatch": "not_dispatched",
            }
        finally:
            connection.disconnect()


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["fin", "replaced"])
@pytest.mark.parametrize("bound", [False, True])
async def test_selection_lost_after_admission_never_rebinds_an_unsent_command(
    monkeypatch, mode, bound
):
    from unittest.mock import AsyncMock
    import asyncio

    with resume_peer("preflight", reloads=0) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        await asyncio.to_thread(uc.get_unity_connection, connection.instance_id)
        original = connection.session_generation

        def changed():
            if mode == "fin":
                connection.disconnect()
            else:
                connection.session_generation = "replacement"

        monkeypatch.setattr(connection, "_ensure_live_connection", changed)
        reselect = AsyncMock(return_value=None)
        monkeypatch.setattr(uc, "_resume_stdio_connection", reselect)
        try:
            result = await uc.async_send_command_with_retry(
                "manage_gameobject",
                {"action": "delete", "target": 123},
                instance_id=connection.instance_id,
                retry_on_reload=not bound,
                _expected_generation=original if bound else None,
            )
            reselect.assert_not_awaited()
            assert commands == []
            assert result["data"] == {
                "reason": "operation_target_changed",
                "dispatch": "not_dispatched",
            }
        finally:
            connection.disconnect()


@pytest.mark.asyncio
async def test_changed_selection_cannot_create_a_new_resumable_invocation(monkeypatch):
    from transport.native_arbitration import VerifiedNotDispatched

    with resume_peer("preflight", reloads=0) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        try:
            result = await uc.async_send_command_with_retry(
                "manage_play_scenario",
                {"action": "run"},
                instance_id=connection.instance_id,
                retry_on_reload=False,
                _expected_generation="retired",
                _preserve_queue_refusal=True,
            )
            assert isinstance(result, VerifiedNotDispatched), result
            assert commands == []
        finally:
            connection.disconnect()

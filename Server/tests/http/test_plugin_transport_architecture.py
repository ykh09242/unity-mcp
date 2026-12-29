"""Real ASGI plugin transport negotiation, ownership and retention regressions."""

from tests.timing import watchdog_timeout

import asyncio
from concurrent.futures import CancelledError
from contextlib import asynccontextmanager, nullcontext
from copy import deepcopy
import json
import sys
from threading import Event
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest
from starlette.applications import Starlette
from starlette.routing import WebSocketRoute
from starlette.testclient import TestClient
from starlette.websockets import WebSocketDisconnect

from core.config import config
from models.response_limits import ResponseOwner, response_owner
from services.operation_policy import OperationMode, resolve_operation_policy
from services.api_key_service import ApiKeyService, ValidationResult
from transport.editor_state_store import EditorStateStore
from transport.large_result_assembler import CHUNK_PAYLOAD_BYTES, MAGIC, THRESHOLD_BYTES
from transport.plugin_hub import PluginHub
from transport.charge_ledger import ChargeLedger
from transport.plugin_registry import PluginRegistry

FEATURES = ["large_result_v1", "editor_state_v1"]


@pytest.fixture
def client(monkeypatch):
    # Every socket/principal below is synthetic and stays inside this ASGI app.
    monkeypatch.setattr(config, "http_remote_hosted", True)
    monkeypatch.setattr(config, "http_behind_tls_proxy", True)
    monkeypatch.setattr(config, "transport_mode", "http")
    for name in (
        "_connections",
        "_pending",
        "_ping_tasks",
        "_last_pong",
        "_admitted",
        "_retained_results",
        "_raw_results",
    ):
        monkeypatch.setattr(
            PluginHub,
            name,
            ChargeLedger() if name in ("_retained_results", "_raw_results") else {},
            raising=False,
        )
    for name in ("_registry", "_lock", "_loop", "_mcp", "_large_results"):
        monkeypatch.setattr(PluginHub, name, None, raising=False)
    monkeypatch.setattr(PluginHub, "_editor_states", EditorStateStore(), raising=False)
    monkeypatch.setattr(PluginHub, "KEEP_ALIVE_INTERVAL", 3600)

    monkeypatch.setattr(ApiKeyService, "_instance", None)
    registry = PluginRegistry()
    clock = {"wall": 100.0, "mono": 10.0}

    @asynccontextmanager
    async def lifespan(app):
        service = ApiKeyService("https://fixture.invalid/validate")

        async def validate(key):
            user = key.removeprefix("requester:")
            return ValidationResult(valid=user in {"alice", "bob"}, user_id=user)

        monkeypatch.setattr(service, "_validate_external", validate)
        app.state.credential_service = service
        PluginHub.configure(registry)
        PluginHub._editor_states = EditorStateStore(
            wall_time=lambda: clock["wall"], monotonic=lambda: clock["mono"]
        )
        try:
            yield
        finally:
            try:
                await PluginHub.shutdown()
            finally:
                await service.aclose()

    app = Starlette(routes=[WebSocketRoute("/plugin", PluginHub)], lifespan=lifespan)
    app.state.clock = clock
    with TestClient(app) as wire:
        yield wire


def register(wire, project="owner", capabilities=None, *, editor_generation=None):
    welcome = wire.receive_json()
    payload = {"type": "register", "project_name": "Fixture", "project_hash": project}
    if capabilities is not None:
        payload["capabilities"] = capabilities
    if editor_generation is not None:
        payload["resume_generation"] = editor_generation
    wire.send_json(payload)
    registered = wire.receive_json()
    assert registered["type"] == "registered"
    return registered["session_id"], welcome, registered


async def requester_call(client, user, function, *args):
    """Run a direct test caller under its own credential, on the TestClient loop."""
    lease = (await client.app.state.credential_service.validate(f"requester:{user}")).lease
    assert lease is not None and lease.user_id == user
    async with lease.own():
        return await function(*args)


def start_command(client, wire, session_id, *, owner=None, done=None, command="run_tests"):
    async def execute():
        token = response_owner.set(owner)
        try:
            session = await PluginHub._registry.get_session(session_id)
            assert session is not None
            return await requester_call(
                client, session.user_id, PluginHub.send_command, session_id, command, {}
            )
        finally:
            response_owner.reset(token)
            if done is not None:
                done.set()

    task = client.portal.start_task_soon(execute)
    message = wire.receive_json()
    assert message["type"] == "execute"
    assert message["name"] == command
    assert message["params"] == {}
    return task, message["id"]


def barrier(client, wire, session_id):
    # A transport-processing witness must not queue another Exclusive run_tests
    # behind the command whose partial result this test deliberately holds.
    assert (
        resolve_operation_policy("get_editor_state", {}, native=True).mode == OperationMode.CONTROL
    )
    task, command_id = start_command(client, wire, session_id, command="get_editor_state")
    wire.send_json({"type": "command_result", "id": command_id, "result": {"success": True}})
    assert task.result(timeout=watchdog_timeout()) == {"success": True}


def payload_and_frames(command_id, *, envelope_id=None):
    result = {"success": True, "data": {"synthetic": "\uc131\uacf5" * 50000}}
    payload = json.dumps(
        {"type": "command_result", "id": envelope_id or command_id, "result": result},
        ensure_ascii=False,
    ).encode()
    assert len(payload) >= THRESHOLD_BYTES
    chunks = [
        MAGIC
        + command_id.encode("ascii")
        + offset.to_bytes(4, "big")
        + payload[offset : offset + CHUNK_PAYLOAD_BYTES]
        for offset in range(0, len(payload), CHUNK_PAYLOAD_BYTES)
    ]
    return result, payload, chunks


def begin(wire, command_id, payload, chunks):
    wire.send_json(
        {
            "type": "result_start",
            "id": command_id,
            "total_bytes": len(payload),
            "chunk_count": len(chunks),
        }
    )


def state_message(sequence=7, observed=100000, *, reload_pending=False):
    return {
        "type": "editor_state",
        "epoch": "owned-domain",
        "sequence": sequence,
        "observed_at_unix_ms": observed,
        "state": {
            "schema_version": "unity-mcp/editor_state@2",
            "sequence": sequence,
            "observed_at_unix_ms": observed,
            "compilation": {"is_compiling": False, "is_domain_reload_pending": reload_pending},
        },
    }


def cached(client, project="owner", user="alice"):
    return client.portal.call(
        requester_call, client, user, PluginHub.get_cached_editor_state, project, user
    )


def test_old_peer_gets_empty_features_and_unchanged_text_result(client):
    with client.websocket_connect("/plugin", headers={"x-api-key": "alice"}) as wire:
        sid, _, registered = register(wire)
        assert registered["capabilities"] == []
        task, cid = start_command(client, wire, sid)
        result = {"success": True, "data": "ordinary"}
        wire.send_json({"type": "command_result", "id": cid, "result": result})
        assert task.result(timeout=watchdog_timeout()) == result
    assert PluginHub._raw_results == {}


def test_capabilities_are_negotiated_as_supported_intersection(client):
    with client.websocket_connect("/plugin", headers={"x-api-key": "alice"}) as wire:
        sid, welcome, registered = register(wire, capabilities=[*FEATURES, "unsupported"])
        assert set(welcome["capabilities"]) == {
            *FEATURES,
            "command_cancel_v1",
            "command_progress_v1",
            "large_result_gzip_v1",
            "tool_settings_ack_v1",
            "heartbeat_challenge_v1",
            "phase_timing_v1",
            "native_arbitration_v1",
            "command_resume_v1",
            "command_resume_origin_v1",
            "command_resume_clock_v1",
        }
        assert set(registered["capabilities"]) == set(FEATURES)
        assert "tool_settings_ack_v1" not in registered["capabilities"]
        assert "command_progress_v1" not in registered["capabilities"]
        assert "phase_timing_v1" not in registered["capabilities"]
        assert "command_resume_clock_v1" not in registered["capabilities"]
        assert "unsupported" not in registered["capabilities"]
        state = PluginHub._connections[sid].state
        assert state.plugin_session_id == sid
        assert state.plugin_features == frozenset(FEATURES)
        assert "tool_settings_ack_v1" not in state.plugin_features
        assert "command_progress_v1" not in state.plugin_features
        assert "phase_timing_v1" not in state.plugin_features
        assert "command_resume_clock_v1" not in state.plugin_features
        assert state.plugin_resume_clock is None
        assert "unsupported" not in state.plugin_features
        assert state.plugin_generation


def test_negotiated_large_result_completes_after_interleaved_control(client):
    with client.websocket_connect("/plugin", headers={"x-api-key": "alice"}) as wire:
        sid, _, _ = register(wire, capabilities=FEATURES)
        task, cid = start_command(client, wire, sid)
        expected, payload, chunks = payload_and_frames(cid)
        begin(wire, cid, payload, chunks)
        wire.send_bytes(chunks[0])
        wire.send_json({"type": "pong", "session_id": sid})
        barrier(client, wire, sid)
        assert len(PluginHub._raw_results) == 1
        assert not task.done()
        for chunk in chunks[1:]:
            wire.send_bytes(chunk)
        assert task.result(timeout=watchdog_timeout()) == expected
        assert PluginHub._raw_results == {}
        assert PluginHub._large_results.retained_bytes == 0


def test_foreign_socket_cannot_allocate_or_finish_owner_result(client):
    with client.websocket_connect("/plugin", headers={"x-api-key": "alice"}) as owner:
        owner_sid, _, _ = register(owner, capabilities=FEATURES)
        task, cid = start_command(client, owner, owner_sid)
        _, payload, chunks = payload_and_frames(cid)
        with client.websocket_connect("/plugin", headers={"x-api-key": "bob"}) as foreign:
            foreign_sid, _, _ = register(foreign, "foreign", FEATURES)
            begin(foreign, cid, payload, chunks)
            foreign.send_bytes(chunks[0])
            barrier(client, foreign, foreign_sid)
            assert PluginHub._raw_results == {}
            assert not task.done()
        owner.send_json({"type": "command_result", "id": cid, "result": {"success": True}})
        assert task.result(timeout=watchdog_timeout()) == {"success": True}


def test_cancellation_releases_partial_raw_bytes_and_ignores_late_chunks(client):
    with client.websocket_connect("/plugin", headers={"x-api-key": "alice"}) as wire:
        sid, _, _ = register(wire, capabilities=FEATURES)
        done = Event()
        task, cid = start_command(client, wire, sid, done=done)
        _, payload, chunks = payload_and_frames(cid)
        begin(wire, cid, payload, chunks)
        wire.send_bytes(chunks[0])
        barrier(client, wire, sid)
        assert PluginHub._raw_results
        task.cancel()
        assert done.wait(watchdog_timeout())
        with pytest.raises(CancelledError):
            task.result(timeout=watchdog_timeout())
        for chunk in chunks[1:]:
            wire.send_bytes(chunk)
        barrier(client, wire, sid)
        assert PluginHub._raw_results == {}
        assert PluginHub._large_results.retained_bytes == 0


@pytest.mark.parametrize("kind", ["offset", "short", "envelope_id"])
def test_malformed_active_large_transfer_closes_only_its_socket(client, kind):
    with client.websocket_connect("/plugin", headers={"x-api-key": "alice"}) as wire:
        sid, _, _ = register(wire, capabilities=FEATURES)
        with client.websocket_connect("/plugin", headers={"x-api-key": "bob"}) as healthy:
            healthy_sid, _, _ = register(healthy, "healthy", FEATURES)
            unrelated, unrelated_id = start_command(client, healthy, healthy_sid)
            task, cid = start_command(client, wire, sid)
            _, payload, chunks = payload_and_frames(
                cid, envelope_id="another-command" if kind == "envelope_id" else None
            )
            begin(wire, cid, payload, chunks)
            if kind == "offset":
                wire.send_bytes(chunks[1])
            elif kind == "short":
                wire.send_bytes(chunks[0][:-1])
            else:
                for chunk in chunks:
                    wire.send_bytes(chunk)
            with pytest.raises(WebSocketDisconnect) as failure:
                wire.receive_json()
            assert failure.value.code == 4400
            # TestClient sends websocket.disconnect only when explicitly closed;
            # acknowledge the server close before awaiting disconnect cleanup.
            wire.close()
            assert task.result(timeout=watchdog_timeout())["success"] is False
            assert not unrelated.done()
            healthy.send_json(
                {"type": "command_result", "id": unrelated_id, "result": {"success": True}}
            )
            assert unrelated.result(timeout=watchdog_timeout()) == {"success": True}
    assert PluginHub._raw_results == {}
    assert PluginHub._large_results.retained_bytes == 0


def test_original_command_deadline_releases_partial_bytes_and_late_data_is_ignored(
    client, monkeypatch
):
    monkeypatch.setattr(PluginHub, "COMMAND_TIMEOUT", 30)
    timeout_at = asyncio.timeout_at
    guards = []

    def capture_deadline(deadline):
        guard = timeout_at(deadline)
        # Observe the whole-command budget, rather than counting its additional
        # scheduler/transport scopes as independent caller deadlines.
        if sys._getframe(1).f_code is PluginHub._send_command_response.__func__.__code__:
            guards.append(guard)
        return guard

    with client.websocket_connect("/plugin", headers={"x-api-key": "alice"}) as wire:
        sid, _, _ = register(wire, capabilities=FEATURES)
        monkeypatch.setattr(asyncio, "timeout_at", capture_deadline)
        task, cid = start_command(client, wire, sid)
        assert len(guards) == 1
        original_guard = guards[0]
        original_deadline = original_guard.when()
        _, payload, chunks = payload_and_frames(cid)
        begin(wire, cid, payload, chunks)
        wire.send_bytes(chunks[0])
        barrier(client, wire, sid)
        assert PluginHub._raw_results

        async def expire_original_deadline():
            # Transfer progress must not extend the captured absolute timeout.
            assert original_guard.when() == original_deadline
            # Expire the actual asyncio guard after the partial transfer exists;
            # shared CI scheduling must not race the intended test precondition.
            original_guard.reschedule(asyncio.get_running_loop().time())

        client.portal.call(expire_original_deadline)
        result = task.result(timeout=watchdog_timeout())
        assert result["data"]["reason"] == "outcome_unknown"
        assert PluginHub._raw_results == {}
        assert PluginHub._large_results.retained_bytes == 0
        for chunk in chunks[1:]:
            wire.send_bytes(chunk)
        barrier(client, wire, sid)


@pytest.mark.parametrize("scope", ["session", "user", "global"])
def test_raw_allocation_counts_existing_retained_responses(client, monkeypatch, scope):
    ledger_owner = ResponseOwner()
    with client.websocket_connect("/plugin", headers={"x-api-key": "alice"}) as wire:
        sid, _, _ = register(wire, capabilities=FEATURES)
        first, cid = start_command(client, wire, sid, owner=ledger_owner)
        retained_result = {"success": True, "data": "retained" * 100}
        wire.send_json({"type": "command_result", "id": cid, "result": retained_result})
        assert first.result(timeout=watchdog_timeout()) == retained_result
        retained_charge = PluginHub._retained_results[cid]["bytes"]
        ceiling = {
            "session": "MAX_RETAINED_RESULT_BYTES_PER_SESSION",
            "user": "MAX_RETAINED_RESULT_BYTES_PER_USER",
            "global": "MAX_RETAINED_RESULT_BYTES",
        }[scope]
        second_user = "bob" if scope == "global" else "alice"
        second_context = (
            nullcontext(wire)
            if scope == "session"
            else client.websocket_connect("/plugin", headers={"x-api-key": second_user})
        )
        with second_context as second_wire:
            second_sid = sid
            if scope != "session":
                second_sid, _, _ = register(second_wire, "second", FEATURES)
            second, second_id = start_command(client, second_wire, second_sid)
            _, payload, chunks = payload_and_frames(second_id)
            # Raw reservation includes owned bytes and conservative decoded Unicode.
            monkeypatch.setattr(PluginHub, ceiling, retained_charge + 5 * len(payload) + 4096 - 1)
            begin(second_wire, second_id, payload, chunks)
            reply = second.result(timeout=watchdog_timeout())
            assert reply["success"] is False
            assert reply["data"]["reason"] == "result_capacity"
            assert PluginHub._raw_results == {}
            assert cid in PluginHub._retained_results
            # Rejected/late data must leave this multiplexed connection usable.
            second_wire.send_bytes(chunks[0])
            barrier(client, second_wire, second_sid)
        client.portal.call(ledger_owner.release)
    assert PluginHub._retained_results == {}


@pytest.mark.parametrize("cleanup", ["disconnect", "eviction", "shutdown"])
def test_connection_cleanup_releases_partial_raw_and_cached_state(client, cleanup):
    with client.websocket_connect("/plugin", headers={"x-api-key": "alice"}) as wire:
        sid, _, _ = register(wire, capabilities=FEATURES)
        task, cid = start_command(client, wire, sid)
        _, payload, chunks = payload_and_frames(cid)
        begin(wire, cid, payload, chunks)
        wire.send_bytes(chunks[0])
        wire.send_json(state_message())
        barrier(client, wire, sid)
        assert cached(client)["sequence"] == 7
        assert PluginHub._raw_results
        if cleanup == "eviction":
            client.portal.call(PluginHub._evict_connection, sid, "owned regression")
        elif cleanup == "shutdown":
            client.portal.call(PluginHub.shutdown)
        else:
            wire.close()
    assert task.result(timeout=watchdog_timeout())["success"] is False
    assert PluginHub._raw_results == {}
    assert PluginHub._large_results is None or PluginHub._large_results.retained_bytes == 0
    if PluginHub.is_configured():
        assert cached(client) is None


def test_state_push_is_negotiated_and_owned_by_registered_socket(client):
    with client.websocket_connect("/plugin", headers={"x-api-key": "alice"}) as alice:
        alice_sid, _, _ = register(alice, capabilities=FEATURES)
        alice.send_json(state_message())
        barrier(client, alice, alice_sid)
        assert cached(client)["sequence"] == 7
        assert cached(client, user="bob") is None
        with client.websocket_connect("/plugin", headers={"x-api-key": "bob"}) as bob:
            bob_sid, _, _ = register(bob, "foreign", FEATURES)
            spoof = state_message(sequence=99)
            spoof["session_id"] = alice_sid
            bob.send_json(spoof)
            barrier(client, bob, bob_sid)
            assert cached(client)["sequence"] == 7
            assert cached(client, "foreign", "bob") is None
    assert cached(client) is None


def test_old_peer_cannot_populate_state_cache_without_negotiation(client):
    with client.websocket_connect("/plugin", headers={"x-api-key": "alice"}) as wire:
        sid, _, _ = register(wire)
        wire.send_json(state_message())
        barrier(client, wire, sid)
        assert cached(client) is None


def test_replacement_registration_invalidates_old_generation_raw_and_state(client):
    with client.websocket_connect("/plugin", headers={"x-api-key": "alice"}) as old:
        old_sid, _, _ = register(old, capabilities=FEATURES, editor_generation="a" * 32)
        old_generation = PluginHub._connections[old_sid].state.plugin_generation
        task, cid = start_command(client, old, old_sid)
        _, payload, chunks = payload_and_frames(cid)
        begin(old, cid, payload, chunks)
        old.send_bytes(chunks[0])
        old.send_json(state_message())
        barrier(client, old, old_sid)
        assert cached(client)["sequence"] == 7
        with client.websocket_connect("/plugin", headers={"x-api-key": "alice"}) as replacement:
            new_sid, _, _ = register(replacement, capabilities=FEATURES, editor_generation="a" * 32)
            assert new_sid != old_sid
            assert PluginHub._connections[new_sid].state.plugin_generation != old_generation
            assert task.result(timeout=watchdog_timeout())["success"] is False
            assert PluginHub._raw_results == {}
            assert cached(client) is None
            reset_state = state_message(sequence=1)
            reset_state["epoch"] = "new-domain"
            replacement.send_json(reset_state)
            barrier(client, replacement, new_sid)
            assert cached(client)["sequence"] == 1


def test_cached_resource_reads_reuse_push_but_strict_and_stale_reads_use_rpc(client, monkeypatch):
    import services.resources.editor_state as resource

    monkeypatch.setattr(
        resource, "get_unity_instance_from_context", AsyncMock(return_value="owner")
    )
    authoritative = state_message(sequence=99)["state"]
    rpc = AsyncMock(
        side_effect=lambda *args, **kwargs: {"success": True, "data": deepcopy(authoritative)}
    )
    monkeypatch.setattr(resource.unity_transport, "send_with_unity_instance", rpc)
    ctx = SimpleNamespace(get_state=AsyncMock(return_value="alice"))
    with client.websocket_connect("/plugin", headers={"x-api-key": "alice"}) as wire:
        sid, _, _ = register(wire, capabilities=FEATURES)
        wire.send_json(state_message())
        barrier(client, wire, sid)
        pushed = client.portal.call(requester_call, client, "alice", resource.get_editor_state, ctx)
        assert pushed.data["sequence"] == 7
        rpc.assert_not_awaited()
        strict = client.portal.call(
            requester_call, client, "alice", resource.get_editor_state_authoritative, ctx
        )
        assert strict.data["sequence"] == 99
        assert rpc.await_count == 1
        assert rpc.call_args.kwargs["editor_state_read_mode"] == "authoritative"
        client.app.state.clock.update(wall=103, mono=13)
        expired = client.portal.call(
            requester_call, client, "alice", resource.get_editor_state, ctx
        )
        assert expired.data["sequence"] == 99
        assert rpc.await_count == 2
        assert rpc.call_args.kwargs["editor_state_read_mode"] == "ordinary"


@pytest.mark.parametrize("clock_offset_ms", [-30_000, 30_000])
@pytest.mark.parametrize("queued", [False, True])
@pytest.mark.parametrize("bound", [False, True])
def test_hosted_state_uses_its_registered_editor_clock(
    client, monkeypatch, clock_offset_ms, queued, bound
):
    import services.resources.editor_state as resource
    from transport import command_dispatch, plugin_hub
    from transport.command_resume import queued_origin
    from tests.http.test_command_resume_wire import respond

    ctx = SimpleNamespace(get_state=AsyncMock(return_value="alice"))
    monkeypatch.setattr(
        resource,
        "get_unity_instance_from_context",
        AsyncMock(return_value="Fixture@0123456789abcdef" if bound else "owner"),
    )
    # Send, receipt and readiness must share the store's clock. Otherwise worker
    # scheduling can age a synthetic reply past the two-second freshness limit.
    clock = client.app.state.clock
    state_time = SimpleNamespace(monotonic=lambda: clock["mono"], time=lambda: clock["wall"])
    for module in (command_dispatch, plugin_hub, resource):
        monkeypatch.setattr(module, "time", state_time)

    with client.websocket_connect("/plugin", headers={"x-api-key": "alice"}) as wire:
        wire.receive_json()
        # Registration samples UTC three seconds after socket acceptance.
        clock["mono"] += 3
        clock["wall"] += 3
        sample = int(clock["wall"] * 1000) + clock_offset_ms
        wire.send_json(
            {
                "type": "register",
                "project_name": "Fixture",
                "project_hash": "0123456789abcdef" if bound else "owner",
                "capabilities": [
                    "editor_state_v1",
                    "native_arbitration_v1",
                    "command_resume_v1",
                    "command_resume_clock_v1",
                    "command_resume_origin_v1",
                ],
                "arbitration_generation": "a" * 32,
                "resume_generation": "e" * 32,
                "resume_clock_unix_ms": sample,
            }
        )
        assert "command_resume_clock_v1" in wire.receive_json()["capabilities"]

        generation = "b" * 32
        instance = "Fixture@0123456789abcdef"

        async def bound_state(context):
            return await resource.get_editor_state_authoritative(
                context, expected_target=(instance, generation)
            )

        def rpc(reader, observed, *, prior_state=None):
            if bound:
                reader = bound_state
            expected_params = {"expected_editor_generation": generation} if bound else {}

            async def read():
                token = queued_origin.set("c" * 32 if queued else None)
                try:
                    return await requester_call(client, "alice", reader, ctx)
                finally:
                    queued_origin.reset(token)

            task = client.portal.start_task_soon(read)
            request = wire.receive_json()
            assert request["name"] == "get_editor_state"
            assert request["params"] == expected_params
            assert request["editor_clock_request"] == request["id"]
            first_id = request["id"]
            if queued:
                assert request["resume"]["action"] == "new"
                assert request["resume"]["origin_generation"] == "c" * 32
                if prior_state:
                    respond(wire, request, prior_state)
                    resume = request["resume"]
                    request = wire.receive_json()
                    action = "status" if prior_state == "executing" else "resume"
                    assert request["resume"] == {**resume, "action": action}
                    assert request["params"] == expected_params
                    assert request["editor_clock_request"] == request["id"] != first_id
            state = state_message(99, observed)["state"]
            if bound:
                state["editor_target"] = {"instance": instance, "generation": generation}
            state["_editor_clock"] = {
                # A restored result still carries the earlier handler's witness.
                "request_id": first_id if prior_state == "executing" else request["id"],
                "unix_ms": sample,
            }
            payload = {"status": "success", "result": {"success": True, "data": state}}
            if queued:
                respond(wire, request, "completed", payload)
            else:
                wire.send_json(
                    {
                        "type": "command_result",
                        "id": request["id"],
                        "result": {
                            "native_arbitration": {
                                **request["arbitration"],
                                "disposition": "started",
                                "retryable": False,
                            },
                            "payload": payload,
                        },
                    }
                )
            return task.result(watchdog_timeout()).data

        # A newly received but already old push cannot shortcut the ordinary RPC.
        wire.send_json(state_message(1, sample - 35_000))
        if queued:
            restored = rpc(resource.get_editor_state_authoritative, sample, prior_state="executing")
            assert restored["diagnostics"]["heartbeat_age_ms"] == 3_000
            assert not restored["advice"]["ready_for_tools"]
            # This is the first new snapshot that can calibrate the queued
            # test preflight. No ordinary cache read primes its clock.
            fresh = rpc(resource.get_editor_state_authoritative, sample)
            resumed = rpc(resource.get_editor_state_authoritative, sample, prior_state="queued")
            assert resumed["advice"]["ready_for_tools"]
        else:
            fresh = rpc(resource.get_editor_state, sample)
        assert fresh["advice"]["ready_for_tools"]
        assert fresh["observed_at_unix_ms"] == sample
        assert cached(client, "0123456789abcdef" if bound else "owner") is None
        stale = rpc(resource.get_editor_state, sample - 35_000)
        assert stale["sequence"] == 99
        assert stale["diagnostics"]["heartbeat_age_ms"] == 35_000
        assert stale["diagnostics"]["status"] == "unresponsive"
        assert not stale["advice"]["ready_for_tools"]

        current = state_message(2, sample)
        wire.send_json(current)
        strict = rpc(resource.get_editor_state_authoritative, sample)
        assert strict["sequence"] == 99
        assert strict["diagnostics"]["heartbeat_age_ms"] == 0
        assert strict["advice"]["ready_for_tools"]
        assert strict["observed_at_unix_ms"] == sample
        pushed = client.portal.call(requester_call, client, "alice", resource.get_editor_state, ctx)
        assert pushed.data["sequence"] == 2
        assert pushed.data["advice"]["ready_for_tools"]
        assert pushed.data["observed_at_unix_ms"] == sample

        # Replay leaves the original receive watermark in place.
        clock["mono"] += 3
        clock["wall"] += 3
        wire.send_json(current)
        assert rpc(resource.get_editor_state, sample)["sequence"] == 99

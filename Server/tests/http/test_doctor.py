"""Doctor receipts require current native evidence and comparable source identities."""

import json
from types import SimpleNamespace
from typing import Literal

import anyio
from fastmcp import Client
from mcp_types import RequestParamsMeta
import pytest

from models.doctor import (
    DoctorCheck,
    DoctorLimits,
    DoctorModel,
    DoctorPackage,
    DoctorServer,
    DoctorTarget,
    SafeVersion,
)
from models.native_recovery import RecoveryAction
from models.source_recovery import RecoveryDiagnostic
from tests.test_http_command_outcome import command_hub  # pylint: disable=unused-import
from tests.http.test_project_capabilities import (
    capability_server,
    install_native_replies,
    native_observations,
    read_capabilities,
)

COMMIT = "a" * 40


class ReleasedDoctorCheck(DoctorCheck):
    """Closed next-action enum from the 2.7.0 doctor client."""

    next_action: (
        RecoveryAction
        | Literal[
            "none",
            "retry_later",
            "select_instance",
            "reconnect_unity",
            "inspect_editor",
            "inspect_native_work_then_restart_editor",
            "restart_client_server",
            "verify_selected_source",
            "use_authenticated_client",
        ]
    )


class ReleasedDoctorReceipt(DoctorModel):
    """The 2.7.0 wire fields, excluding both opt-in diagnostic extensions."""

    schema_version: Literal["unity-mcp/doctor@1"]
    cache_ttl_seconds: Literal[0]
    scope: Literal["current_mcp_request"]
    observed_protocol: str | None
    connection_verified: bool
    server: DoctorServer
    target: DoctorTarget
    package: DoctorPackage
    editor_version: SafeVersion | None
    source_comparison: Literal["matched", "mismatch", "unknown"]
    checks: dict[Literal["target", "native_read", "source", "readiness"], ReleasedDoctorCheck]
    limits: DoctorLimits
    residual_server_work: Literal["unknown"]
    source_recovery: RecoveryDiagnostic | None = None


def doctor_server():
    from services.resources import _serialize_pydantic
    from services.resources.doctor import get_doctor

    server = capability_server()
    server.resource("mcpforunity://doctor")(_serialize_pydantic(get_doctor))
    return server


def observations():
    result = native_observations()
    result["get_project_info"].update(
        unityVersion="6000.0.69f1",
        mcpPackage={
            "name": "com.ykh09242.unity-mcp",
            "version": "1.2.1",
            "packageServerCommit": COMMIT,
            "effectiveSourceKind": "package_pin",
            "effectiveServerCommit": COMMIT,
            "skillRevision": "b" * 40,
        },
    )
    return result


async def read_doctor(client, meta: RequestParamsMeta | None = None):
    blocks = await client.read_resource("mcpforunity://doctor", meta=meta)
    return json.loads(blocks[0].text)["data"]


@pytest.mark.asyncio
@pytest.mark.parametrize("mode,request_owner", [("auto", True), ("legacy", False)])
async def test_public_sdk_discovers_doctor_and_verifies_native_read(
    command_hub, monkeypatch, mode, request_owner
):
    from core.server_build import ServerBuild
    import services.doctor as doctor

    monkeypatch.setattr(doctor, "RUNNING_SERVER", ServerBuild("1.2.0", COMMIT, "c" * 32))
    await install_native_replies(command_hub, observations())
    async with Client(doctor_server(), mode=mode, cache=False) as client:
        assert "mcpforunity://doctor" in [str(item.uri) for item in await client.list_resources()]
        await client.call_tool("select_fixture")
        meta = RequestParamsMeta(include_source_mismatch_owner=True) if request_owner else None
        data = await read_doctor(client, meta=meta)
    assert data["schema_version"] == "unity-mcp/doctor@1"
    assert data["scope"] == "current_mcp_request"
    assert data["connection_verified"] is True
    assert data["source_comparison"] == "matched"
    assert "source_mismatch_owner" not in data
    assert data["package"]["version"] == "1.2.1"
    assert data["server"]["version"] == "1.2.0"
    assert data["package"]["skill_revision"] == "b" * 40
    assert len([m for m in command_hub.sent if m["type"] == "execute"]) == 5
    assert data["residual_server_work"] == "unknown"
    assert len(json.dumps(data).encode()) < 32768


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "commit,comparison,action",
    [
        (COMMIT, "matched", "none"),
        (None, "unknown", "verify_selected_source"),
        ("d" * 40, "mismatch", "verify_selected_source"),
    ],
)
async def test_released_strict_client_can_still_compare_sources(
    command_hub, monkeypatch, commit, comparison, action
):
    from core.server_build import ServerBuild
    import services.doctor as doctor

    monkeypatch.setattr(doctor, "RUNNING_SERVER", ServerBuild("1.2.1", commit, "c" * 32))
    server = doctor_server()
    server._unity_server_launch_owner = "editor_http"
    await install_native_replies(command_hub, observations())
    async with Client(server, mode="legacy") as client:
        await client.call_tool("select_fixture")
        data = await read_doctor(client)
    receipt = ReleasedDoctorReceipt.model_validate(data)
    assert receipt.connection_verified is True
    assert receipt.source_comparison == comparison
    assert receipt.checks["source"].next_action == action
    assert receipt.server.source_commit == commit
    assert receipt.package.effective_server_commit == COMMIT


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "transport,remote,gate,hint,owner,action",
    [
        ("http", False, True, True, "editor_http", "restart_editor_http_server"),
        ("http", False, False, False, "external_http", "restart_external_http_server"),
        ("http", True, False, False, "external_http", "restart_external_http_server"),
        ("stdio", False, False, False, "client_stdio", "restart_client_server"),
        ("http", False, False, True, "unknown", "verify_selected_source"),
    ],
)
async def test_source_mismatch_names_the_launcher_for_the_sdk_request(
    command_hub, monkeypatch, transport, remote, gate, hint, owner, action
):
    from core.server_build import ServerBuild
    import services.doctor as doctor
    from transport.local_server_lifecycle import server_launch_owner

    # Given: the installed server differs from an intentionally overridden project pin.
    monkeypatch.setattr(doctor, "RUNNING_SERVER", ServerBuild("2.7.0", "d" * 40, "c" * 32))
    values = observations()
    values["get_project_info"]["mcpPackage"].update(
        effectiveSourceKind="override_pin", effectiveServerCommit="e" * 40
    )
    await install_native_replies(command_hub, values)
    server = doctor_server()
    server._unity_server_launch_owner = server_launch_owner(
        transport, remote_hosted=remote, editor_launch_gate=gate, lifecycle_hint=hint
    )

    # When: the public doctor resource reports the source mismatch.
    async with Client(server, mode="legacy") as client:
        await client.call_tool("select_fixture")
        data = await read_doctor(client, meta=RequestParamsMeta(include_source_mismatch_owner=True))

    # Then: it directs recovery to the process owner and retains the override pin.
    assert data["source_comparison"] == "mismatch"
    assert data["source_mismatch_owner"] == owner
    assert data["checks"]["source"]["next_action"] == action
    assert data["package"]["effective_source_kind"] == "override_pin"
    assert data["package"]["effective_server_commit"] == "e" * 40


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["auto", "legacy"])
async def test_idle_editor_with_native_recovery_never_passes_readiness(command_hub, mode):
    replies = observations()
    replies["get_editor_state"]["native_coordination"] = {
        "blocked": True,
        "reason": "recovery_required",
        "retryable": False,
        "recovery_action": "inspect_native_work_then_restart_editor",
    }
    await install_native_replies(command_hub, replies)
    async with Client(doctor_server(), mode=mode, cache=False) as client:
        await client.call_tool("select_fixture")
        data = await read_doctor(client)
        capabilities = await read_capabilities(client)
    assert data["connection_verified"] is True
    check = data["checks"]["readiness"]
    assert check["status"] == "not_checked"
    assert check["reason"] == "recovery_required"
    assert check["next_action"] == "inspect_native_work"
    assert check["native_coordination"]["reason"] == "recovery_required"
    assert capabilities["readiness"]["status"] == "blocked"
    assert "recovery_required" in capabilities["readiness"]["blocking_reasons"]
    assert capabilities["readiness"]["next_action"] == "inspect_native_work"


@pytest.mark.asyncio
async def test_ambiguous_source_failure_remains_unknown_without_raw_error(command_hub):
    await install_native_replies(command_hub, {})
    async with Client(doctor_server(), mode="legacy") as client:
        await client.call_tool("select_fixture")
        data = await read_doctor(client)
    assert data["connection_verified"] is False
    assert data["checks"]["native_read"]["status"] == "unknown"
    assert data["checks"]["native_read"]["reason"] == "source_unavailable"


@pytest.mark.asyncio
async def test_final_identity_change_discards_package_and_read_proof(command_hub):
    await install_native_replies(command_hub, observations())
    reply = command_hub.websocket.send_json

    async def replace_generation(message):
        await reply(message)
        command_hub.websocket.state.plugin_generation = "replaced"

    command_hub.websocket.send_json = replace_generation
    async with Client(doctor_server(), mode="legacy") as client:
        await client.call_tool("select_fixture")
        data = await read_doctor(client)
    assert data["connection_verified"] is False
    assert data["target"]["instance_id"] is None
    assert data["package"]["version"] is None
    assert data["source_comparison"] == "unknown"


@pytest.mark.asyncio
async def test_capabilities_wire_contract_unchanged_by_doctor_view(command_hub):
    await install_native_replies(command_hub, observations())
    async with Client(doctor_server(), mode="legacy") as client:
        await client.call_tool("select_fixture")
        data = await read_capabilities(client)
    assert set(data) == {
        "schema_version",
        "cache_ttl_seconds",
        "partial",
        "target",
        "connection",
        "limits",
        "readiness",
        "packages",
        "features",
        "evidence",
    }
    assert data["schema_version"] == "unity-mcp/capabilities@1"
    assert len([m for m in command_hub.sent if m["type"] == "execute"]) == 5


@pytest.mark.asyncio
async def test_doctor_registry_wait_uses_original_capability_budget(command_hub, monkeypatch):
    import services.capabilities as capabilities

    monkeypatch.setattr(capabilities, "_QUERY_TIMEOUT_SECONDS", 0.05)
    async with Client(doctor_server(), mode="legacy") as client:
        await client.call_tool("select_fixture")
        async with command_hub.registry._lock:
            started = anyio.current_time()
            data = await read_doctor(client)
            elapsed = anyio.current_time() - started
    assert elapsed < 0.3
    assert command_hub.sent == []
    assert data["connection_verified"] is False
    assert data["package"]["version"] is None


@pytest.mark.asyncio
@pytest.mark.parametrize("payload", ["credential-bearing-url", "x" * 400, {"nested": "secret"}])
async def test_native_identity_fields_are_allowlisted(command_hub, payload):
    values = observations()
    values["get_project_info"]["mcpPackage"].update(
        version=payload, source_url="https://user:secret@host"
    )
    await install_native_replies(command_hub, values)
    async with Client(doctor_server(), mode="legacy") as client:
        await client.call_tool("select_fixture")
        data = await read_doctor(client)
    wire = json.dumps(data)
    assert "https://user:secret@host" not in wire
    assert "source_url" not in wire
    assert data["package"]["version"] is None


@pytest.mark.asyncio
async def test_cold_stdio_direct_read_does_not_authenticate_or_dispatch(monkeypatch):
    from core.config import config
    import transport.legacy.unity_connection as legacy
    from services.doctor import query_doctor

    monkeypatch.setattr(config, "transport_mode", "stdio")
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(legacy, "_unity_connection_pool", None)

    def forbidden(*args, **kwargs):
        pytest.fail("cold diagnostics must not authenticate, discover or dispatch")

    async def state(key):
        return "Fixture@hash" if key == "unity_instance" else None

    monkeypatch.setattr(legacy, "get_unity_connection_pool", forbidden)
    monkeypatch.setattr(legacy, "get_authenticated_stdio_generation", forbidden)
    monkeypatch.setattr(legacy.UnityConnection, "connect", forbidden)
    monkeypatch.setattr(legacy.UnityConnection, "send_command", forbidden)
    result = await query_doctor(SimpleNamespace(get_state=state, request_context=None))
    assert result.connection_verified is False
    assert result.checks["native_read"].status == "unknown"
    assert result.package.version is None
    assert legacy._unity_connection_pool is None


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["auto", "legacy"])
@pytest.mark.parametrize("greeting", ["v1", "v2"])
async def test_real_cold_stdio_discovery_ping_does_not_create_command_generation(
    monkeypatch, tmp_path, mode, greeting
):
    import asyncio  # noqa: ANYIO_OK -- run the real framed discovery listener.
    import struct
    from core.config import config
    from transport.plugin_hub import PluginHub
    import transport.legacy.unity_connection as legacy
    from tests.timing import await_completion

    monkeypatch.setattr(config, "transport_mode", "stdio")
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(PluginHub, "_registry", None)
    monkeypatch.setenv("UNITY_MCP_STATUS_DIR", str(tmp_path))
    monkeypatch.delenv("UNITY_MCP_DEFAULT_INSTANCE", raising=False)
    pool = legacy.UnityConnectionPool()
    monkeypatch.setattr(legacy, "_unity_connection_pool", pool)
    commands = []
    authentications = []
    probes = []
    probe_handlers = []

    def connect(*args, **kwargs):
        authentications.append(True)
        pytest.fail("cold doctor created an authenticated command connection")

    def command(*args, **kwargs):
        commands.append(True)
        pytest.fail("cold doctor sent a native command")

    monkeypatch.setattr(legacy.UnityConnection, "connect", connect)
    monkeypatch.setattr(legacy.UnityConnection, "send_command", command)

    async def listener(reader, writer):
        probe_handlers.append(asyncio.current_task())
        try:
            banner = (
                b"WELCOME UNITY-MCP 1 FRAMING=1\n"
                if greeting == "v1"
                else b"WELCOME UNITY-MCP 2 FRAMING=1 AUTH=HMAC-SHA256 SERVER="
                + b"a" * 32
                + b" CHALLENGE="
                + b"b" * 64
                + b"\n"
            )
            writer.write(banner)
            await writer.drain()
            if greeting == "v2":
                # Discovery closes the unauthenticated socket after its greeting.
                # Any authentication or business frame would replace/command a peer.
                probes.append(await reader.read())
                return
            length = struct.unpack(">Q", await reader.readexactly(8))[0]
            payload = await reader.readexactly(length)
            probes.append(payload)
            reply = b'{"message":"pong"}'
            writer.write(struct.pack(">Q", len(reply)) + reply)
            await writer.drain()
        finally:
            writer.close()
            await writer.wait_closed()

    async with await asyncio.start_server(listener, "127.0.0.1", 0) as tcp:
        port = tcp.sockets[0].getsockname()[1]
        status = {"project_path": "/Owned/Fixture/Assets", "unity_port": port}
        if greeting == "v2":
            status["listener_generation"] = "a" * 32
        (tmp_path / "unity-mcp-status-aaaa1111.json").write_text(
            json.dumps(status), encoding="utf-8"
        )
        async with Client(doctor_server(), mode=mode, cache=False) as client:
            assert "mcpforunity://doctor" in [
                str(item.uri) for item in await client.list_resources()
            ]
            blocks = await client.read_resource(
                "mcpforunity://doctor", meta={"unity_instance": "Fixture@aaaa1111"}
            )
            data = json.loads(blocks[0].text)["data"]
        await await_completion(asyncio.gather(*probe_handlers), "doctor discovery peers")
    assert probes and all(probe == (b"ping" if greeting == "v1" else b"") for probe in probes)
    assert authentications == commands == []
    assert pool._connections == {}
    assert data["connection_verified"] is False
    assert data["checks"]["native_read"]["status"] == "unknown"
    assert data["residual_server_work"] == "unknown"


@pytest.mark.asyncio
async def test_conflicting_native_target_clears_package_and_fails_read_proof(command_hub):
    values = observations()
    values["get_editor_state"]["unity"]["instance_id"] = "Other@bbbb2222"
    await install_native_replies(command_hub, values)
    async with Client(doctor_server(), mode="legacy") as client:
        await client.call_tool("select_fixture")
        data = await read_doctor(client)
    assert data["connection_verified"] is False
    assert data["checks"]["target"]["reason"] == "wrong_target"
    assert data["checks"]["target"]["status"] == "failed"
    assert data["package"]["version"] is None
    assert data["editor_version"] is None


@pytest.mark.asyncio
async def test_capacity_refusal_dispatches_zero_commands_and_stays_unknown(
    command_hub, monkeypatch
):
    from transport.plugin_hub import PluginHub

    monkeypatch.setattr(PluginHub, "MAX_PENDING_COMMANDS", 0)
    async with Client(doctor_server(), mode="legacy") as client:
        await client.call_tool("select_fixture")
        data = await read_doctor(client)
    assert command_hub.sent == []
    assert data["checks"]["native_read"]["reason"] == "capacity"
    assert data["checks"]["native_read"]["status"] == "unknown"
    assert data["connection_verified"] is False


@pytest.mark.asyncio
async def test_malformed_installed_package_version_cannot_prove_source_match(
    command_hub, monkeypatch
):
    from core.server_build import ServerBuild
    import services.doctor as doctor

    monkeypatch.setattr(doctor, "RUNNING_SERVER", ServerBuild("1.2.0", COMMIT, "c" * 32))
    values = observations()
    values["get_project_info"]["mcpPackage"]["version"] = "https://user:secret@host"
    await install_native_replies(command_hub, values)
    async with Client(doctor_server(), mode="legacy") as client:
        await client.call_tool("select_fixture")
        data = await read_doctor(client)
    assert data["connection_verified"] is True
    assert data["source_comparison"] == "unknown"
    assert data["package"]["effective_server_commit"] is None


@pytest.mark.asyncio
async def test_doctor_recovers_compile_failure_without_another_native_probe(command_hub):
    import time

    values = observations()
    stamp = int(time.time() * 1000)
    values["get_editor_state"]["observed_at_unix_ms"] = stamp
    values["get_editor_state"].update(
        source_observation_age_ms=0,
        source_freshness={
            "schema": "unity-mcp/source_freshness@1",
            "status": "compile_failed",
            "observed_at_unix_ms": stamp,
            "source_token": "b" * 64,
            "compile_id": "c" * 32,
        },
    )
    await install_native_replies(command_hub, values)
    async with Client(doctor_server(), mode="legacy") as client:
        await client.call_tool("select_fixture")
        data = await read_doctor(client)
    assert data["connection_verified"] is True
    assert data["source_recovery"]["reason"] == "compilation_failed"
    assert data["source_recovery"]["compile_id"] == "c" * 32
    assert len([item for item in command_hub.sent if item["type"] == "execute"]) == 5

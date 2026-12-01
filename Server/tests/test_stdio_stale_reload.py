"""A stale file cannot override or manufacture a ready authenticated listener."""

from datetime import datetime, timedelta, timezone
import hashlib
import json
import struct

import pytest

from tests.integration.test_stdio_async_admission import ResponseSocket
from tests.test_port_discovery_greetings import CURRENT, ProbePeer
from transport.legacy import port_discovery as discovery
from transport.legacy import stdio_credentials
from transport.legacy import unity_connection as uc
from transport.legacy.stdio_auth import StdioAuthenticatedSession, authentication_proof


@pytest.mark.parametrize(
    "case",
    [
        "ready",
        "fresh",
        "greeting_only",
        "other_launch",
        "other_path",
        "other_socket",
        "wrong_proof",
        "no_credential",
        "inconsistent",
        "invalid_stamp",
        "fresh_during_probe",
    ],
)
def test_stale_reload_requires_a_fresh_matching_readiness_proof(tmp_path, monkeypatch, case):
    monkeypatch.setenv("UNITY_MCP_STATUS_DIR", str(tmp_path))
    monkeypatch.setattr(uc.config, "http_remote_hosted", False)
    token, generation, path = "t" * 48, "a" * 32, "/Owned/Game/Assets"
    project = hashlib.sha1(path.encode()).hexdigest()[:16]
    age = 1 if case == "fresh" else 180
    stamp = (datetime.now(timezone.utc) - timedelta(seconds=age)).isoformat()
    status = {
        "listener_generation": generation,
        "unity_port": 6411,
        "project_path": "/Other/Game/Assets" if case == "other_path" else path,
        "reason": "reloading",
        "reloading": case != "inconsistent",
        "last_heartbeat": "unknown" if case == "invalid_stamp" else stamp,
    }
    (tmp_path / f"unity-mcp-status-{project}.json").write_text(json.dumps(status))
    monkeypatch.setattr(
        stdio_credentials, "read_stdio_token", lambda _: None if case == "no_credential" else token
    )
    observations = []

    class Peer(ProbePeer):
        def sendall(self, payload):
            request = json.loads(payload[8:])
            assert request["type"] == "observe_readiness"
            nonce = request["client_nonce"]
            observations.append(nonce)
            assert request["proof"] == authentication_proof(
                token, ["observe", generation, "b" * 64, nonce, project]
            )
            if case == "greeting_only":
                return
            expected = authentication_proof(token, ["ready", generation, "b" * 64, nonce, project])
            frame = json.dumps(
                {"ready_proof": expected if case != "wrong_proof" else "1" * 64}
            ).encode()
            self.chunks.append(struct.pack(">Q", len(frame)) + frame)
            if case == "fresh_during_probe" and len(observations) == 2:
                (tmp_path / f"unity-mcp-status-{project}.json").write_text(
                    json.dumps({**status, "last_heartbeat": datetime.now(timezone.utc).isoformat()})
                )

    banner = CURRENT.replace(generation.encode(), b"e" * 32) if case == "other_launch" else CURRENT
    monkeypatch.setattr(discovery.socket, "create_connection", lambda *_: Peer([banner]))
    rows = discovery.PortDiscovery.discover_all_unity_instances()
    if case == "other_launch":
        assert not rows
    else:
        assert [i.status for i in rows] == [
            "running" if case in {"ready", "other_socket", "fresh_during_probe"} else "reloading"
        ]
    target = uc.UnityInstanceInfo(
        id=f"Game@{project}",
        name="Game",
        hash=project,
        path=path,
        port=6411,
        status="reloading",
        listener_generation=generation,
    )
    wire = ResponseSocket()
    wire.release.set()
    conn = uc.UnityConnection(
        port=6411, instance_id=target.id, selected_target=target, sock=wire, use_framing=True
    )
    conn.authenticated_session = StdioAuthenticatedSession(
        "d" * 32 if case == "other_socket" else generation, "c" * 32, frozenset()
    )
    conn.session_generation = conn.authenticated_session.session_generation
    reply = conn.send_command("owned_operation", {"tag": "once"}, max_attempts=0)
    if case == "ready":
        assert reply == {"success": True, "tag": "once"} and wire.tags == ["once"]
        assert conn.sock is wire and not wire.closed
        assert len(set(observations)) == 2
    else:
        assert not reply.success and reply.data["reason"] == "reloading" and not wire.tags
        if case in {
            "fresh",
            "other_launch",
            "no_credential",
            "other_path",
            "inconsistent",
            "invalid_stamp",
        }:
            assert not observations

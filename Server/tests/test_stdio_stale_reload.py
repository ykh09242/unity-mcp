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
        # Neither proof can be reused to dispatch when the next read loses the reload record.
        (tmp_path / f"unity-mcp-status-{project}.json").unlink()
        again = conn.send_command("owned_operation", {"tag": "second"}, max_attempts=0)
        assert not again.success and wire.tags == ["once"]
        fresh_connection = uc.UnityConnection(
            port=6411, instance_id=target.id, selected_target=rows[0]
        )
        assert fresh_connection._reload_blocks_dispatch(project, lambda: None)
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


@pytest.mark.parametrize(
    "loss", ["missing", "malformed", "older_ready", "foreign_ready", "starting", "empty"]
)
@pytest.mark.parametrize("selected_reloading", [True, False])
def test_known_reload_survives_a_status_gap_until_matching_ready(
    tmp_path, monkeypatch, loss, selected_reloading
):
    monkeypatch.setenv("UNITY_MCP_STATUS_DIR", str(tmp_path))
    monkeypatch.setattr(uc.config, "http_remote_hosted", False)
    path = "/Owned/Game/Assets"
    project = hashlib.sha1(path.encode()).hexdigest()[:16]
    generation = "a" * 32
    now = datetime.now(timezone.utc)
    status = {
        "project_path": path,
        "unity_port": 6411,
        "listener_generation": generation,
        "reloading": True,
        "reason": "reloading",
        "last_heartbeat": now.isoformat(),
    }
    target = uc.UnityInstanceInfo(
        id=f"Game@{project}",
        hash=project,
        name="Game",
        path=path,
        port=6411,
        status="reloading" if selected_reloading else "running",
        listener_generation=generation,
        last_heartbeat=now,
    )
    conn = uc.UnityConnection(port=6411, instance_id=target.id, selected_target=target)
    record = tmp_path / f"unity-mcp-status-{project}.json"

    def dispatch():
        wire = ResponseSocket()
        wire.release.set()
        conn.sock, conn.use_framing = wire, True
        conn.authenticated_session = StdioAuthenticatedSession(generation, "c" * 32, frozenset())
        conn.session_generation = conn.authenticated_session.session_generation
        return conn.send_command("owned_operation", {"tag": "once"}, max_attempts=0), wire.tags

    if not selected_reloading:
        record.write_text(json.dumps(status))
        refused, sent = dispatch()
        assert not refused.success and sent == []
    ready = {
        **status,
        "reloading": False,
        "reason": "ready",
        "last_heartbeat": (now + timedelta(milliseconds=1)).isoformat(),
    }
    if loss == "missing":
        record.unlink(missing_ok=True)
    elif loss == "malformed":
        record.write_text("{")
    elif loss == "empty":
        record.write_text("{}")
    else:
        changed = {
            "older_ready": {"last_heartbeat": (now - timedelta(seconds=10)).isoformat()},
            "foreign_ready": {"listener_generation": "b" * 32},
            "starting": {"reason": "starting"},
        }[loss]
        record.write_text(json.dumps({**ready, **changed}))
    refused, sent = dispatch()
    assert sent == [] and not refused.success and refused.data["reason"] == "reloading"
    record.write_text(json.dumps(ready))
    assert dispatch() == ({"success": True, "tag": "once"}, ["once"])
    record.unlink()
    assert not conn._reload_blocks_dispatch(project, lambda: None)


def test_undated_legacy_ready_can_resolve_a_known_reload(monkeypatch):
    target = uc.UnityInstanceInfo(
        id="Game@deadbeef",
        hash="deadbeef",
        name="Game",
        path="/Owned/Game/Assets",
        port=6411,
        status="reloading",
    )
    conn = uc.UnityConnection(port=target.port, instance_id=target.id, selected_target=target)
    status = {}
    monkeypatch.setattr(uc, "read_status_file", lambda _: status)
    assert conn._reload_blocks_dispatch(target.hash, lambda: None)
    status.update(project_path=target.path, unity_port=target.port, reloading=False)
    assert not conn._reload_blocks_dispatch(target.hash, lambda: None)

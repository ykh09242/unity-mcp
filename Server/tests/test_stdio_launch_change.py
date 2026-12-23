"""A domain reload starts a new stdio launch on the same port; the next call follows it."""

import asyncio
from contextlib import contextmanager
from datetime import datetime, timezone
import hashlib
import importlib
import json
import secrets
import socket
import struct
import threading
from types import SimpleNamespace
from unittest.mock import AsyncMock

from fastmcp import Client
import pytest

from core.config import config
from tests.http.test_catalog_selection import catalog_server  # noqa: F401
from tests.timing import watchdog_timeout
from transport.legacy.stdio_auth import authentication_proof
import transport.legacy.unity_connection as uc

TOKEN = "t" * 48
PATH = "/Owned/Game/Assets"
PROJECT = hashlib.sha1(PATH.encode()).hexdigest()[:16]
INSTANCE = f"Game@{PROJECT}"
A, B = "a" * 32, "b" * 32
UNAUTHENTICATED = "unauthenticated"


class Editor:
    """One loopback port. Only the Editor is a double: discovery, handshake and framing are real."""

    def __init__(self, directory):
        self.directory = directory
        self.listener = socket.socket()
        self.listener.bind(("127.0.0.1", 0))
        self.listener.listen(16)
        self.port = self.listener.getsockname()[1]
        self.generation = None
        self.frames = []
        self.forged = set()
        self.replies = {}
        self.failures = []
        self.unauthenticated_bytes = bytearray()
        self.dialled_while_stopped = None
        self._peers = []
        self._lock = threading.Lock()
        threading.Thread(target=self._accept, daemon=True).start()

    def publish(self, generation, *, path=PATH, **status):
        """Write the heartbeat of the project's status file."""
        (self.directory / f"unity-mcp-status-{PROJECT}.json").write_text(
            json.dumps(
                {
                    "project_path": path,
                    "unity_port": self.port,
                    "listener_generation": generation,
                    "reloading": False,
                    "last_heartbeat": datetime.now(timezone.utc).isoformat(),
                    **status,
                }
            ),
            encoding="utf-8",
        )

    def launch(self, generation, *, publish=True):
        """Start a launch and end the previous one's sockets. None answers no greeting."""
        with self._lock:
            self.generation = generation
            peers, self._peers = self._peers, []
        for peer in peers:
            peer.close()
        if publish:
            self.publish(generation)

    def reload(self):
        """Stop the listener's launch and publish the heartbeat an Editor writes before a reload."""
        self.launch(None, publish=False)
        self.publish(None, reloading=True, reason="reloading")

    def sent_to(self, generation):
        return [command for launch, command in self.frames if launch == generation]

    def close(self):
        self.listener.close()
        self.launch(None, publish=False)

    def _accept(self):
        while True:
            try:
                peer, _ = self.listener.accept()
            except OSError:
                return
            with self._lock:
                generation = self.generation
                if generation is not None:
                    self._peers.append(peer)
            if generation is None:
                peer.close()
                if self.dialled_while_stopped is not None:
                    self.dialled_while_stopped()
            else:
                threading.Thread(target=self._serve, args=(peer, generation), daemon=True).start()

    def _serve(self, peer, generation):
        def frame():
            def exact(count):
                data = bytearray()
                while len(data) < count:
                    chunk = peer.recv(count - len(data))
                    if not chunk:
                        raise EOFError
                    data.extend(chunk)
                return bytes(data)

            return exact(struct.unpack(">Q", exact(8))[0])

        def reply(value):
            payload = json.dumps(value).encode("ascii")
            peer.sendall(struct.pack(">Q", len(payload)) + payload)

        try:
            if generation == UNAUTHENTICATED:
                peer.sendall(b"WELCOME UNITY-MCP 1 FRAMING=1\n")
                while data := peer.recv(4096):
                    self.unauthenticated_bytes.extend(data)
                return
            challenge = secrets.token_hex(32)
            peer.sendall(
                f"WELCOME UNITY-MCP 2 FRAMING=1 AUTH=HMAC-SHA256 SERVER={generation} "
                f"CHALLENGE={challenge}\n".encode("ascii")
            )
            request = json.loads(frame())  # A discovery probe closes here without a frame.
            nonce = request["client_nonce"]
            if request["proof"] != authentication_proof(
                TOKEN, ["client", generation, challenge, nonce]
            ):
                self.failures.append("client proof")
                return
            session = secrets.token_hex(16)
            proof = authentication_proof(TOKEN, ["server", generation, challenge, nonce, session])
            reply(
                {
                    "type": "authenticated",
                    "version": 2,
                    "session_id": session,
                    "proof": "0" * 64 if generation in self.forged else proof,
                }
            )
            while True:
                command = json.loads(frame())["type"]
                self.frames.append((generation, command))
                reply(
                    {
                        "status": "success",
                        "result": self.replies.get(
                            command, {"success": True, "data": {"launch": generation}}
                        ),
                    }
                )
        except (EOFError, OSError):
            pass
        finally:
            peer.close()


@pytest.fixture
def editor(tmp_path, monkeypatch):
    monkeypatch.setenv("UNITY_MCP_STATUS_DIR", str(tmp_path))
    monkeypatch.delenv("UNITY_MCP_DEFAULT_INSTANCE", raising=False)
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(config, "transport_mode", "stdio")
    tokens = {A: TOKEN, B: TOKEN}
    monkeypatch.setattr(uc, "read_stdio_token", tokens.get)
    pool = uc.UnityConnectionPool()
    monkeypatch.setattr(uc, "_unity_connection_pool", pool)
    double = Editor(tmp_path)
    double.tokens, double.pool = tokens, pool
    double.launch(A)
    yield double
    for connection in list(pool._connections.values()):
        connection.disconnect()
    double.close()
    assert not double.failures


def call(editor, selector=INSTANCE):
    return editor.pool.get_connection(selector).send_command("probe", {}, max_attempts=0)


def refused(editor, selector=INSTANCE):
    with pytest.raises(uc._StdioTargetUnavailable) as failure:
        editor.pool.get_connection(selector)
    return failure.value.reason


@pytest.mark.parametrize("selector", [INSTANCE, "Game", None])
def test_call_inside_the_cache_window_reaches_the_new_launch_once(editor, selector):
    # Given a launch the pool has selected, by full ID, by name or as the sole Editor.
    assert call(editor, selector)["data"]["launch"] == A
    # When a domain reload replaces it on the same port and publishes its heartbeat.
    editor.launch(B)
    # Then the next call inside the discovery cache window follows the project to it.
    assert call(editor, selector)["data"]["launch"] == B
    assert editor.frames == [(A, "probe"), (B, "probe")]
    assert editor.pool._known_instances[INSTANCE].listener_generation == B


def launch_of(reply):
    """The launch that answered, or None with the refusal left readable in the assertion."""
    reply = reply.model_dump() if isinstance(reply, uc.MCPResponse) else reply
    return (reply.get("data") or {}).get("launch")


@pytest.mark.asyncio
async def test_async_call_reaches_the_new_launch_once(editor):
    first = await uc.async_send_command_with_retry("probe", {}, instance_id=INSTANCE)
    assert launch_of(first) == A, first
    editor.launch(B)
    second = await uc.async_send_command_with_retry("probe", {}, instance_id=INSTANCE)
    assert launch_of(second) == B, second
    assert editor.frames == [(A, "probe"), (B, "probe")]


@pytest.fixture
def wait_for_job(editor, monkeypatch):
    """The public bounded wait on one finished job, through the real waiter and transport."""
    jobs = importlib.import_module("services.tools.run_tests")
    monkeypatch.setattr(jobs, "get_unity_instance_from_context", AsyncMock(return_value=INSTANCE))
    monkeypatch.setattr(jobs, "_update_job_nudge", AsyncMock())
    editor.replies["get_test_job"] = {
        "success": True,
        "data": {"job_id": "job", "status": "succeeded"},
    }
    ctx = SimpleNamespace(get_state=AsyncMock(return_value=None))
    return lambda: jobs.get_test_job(ctx, "job", wait_timeout=max(1, int(watchdog_timeout())))


@pytest.mark.asyncio
async def test_test_job_wait_survives_the_launch_change(editor, wait_for_job):
    assert (await wait_for_job()).success
    editor.launch(B)
    reply = await wait_for_job()
    assert reply.success, reply
    assert reply.data.status == "succeeded"
    # The waiter reads a new session twice, because the first read began before the session
    # existed. The replaced launch is read exactly as the first one was.
    assert editor.sent_to(B).count("get_test_job") == editor.sent_to(A).count("get_test_job")


@pytest.mark.asyncio
async def test_test_job_wait_spans_a_reload(editor, wait_for_job):
    assert (await wait_for_job()).success
    # Given a wait that keeps polling while the Editor reloads.
    editor.reload()
    waiting = asyncio.ensure_future(wait_for_job())
    await asyncio.sleep(1)
    assert not waiting.done()
    # When the new launch publishes its heartbeat.
    editor.launch(B)
    reply = await asyncio.wait_for(waiting, watchdog_timeout())
    assert reply.success, reply
    assert reply.data.status == "succeeded"
    assert "get_test_job" in editor.sent_to(B)


def test_cached_reloading_target_is_never_served(editor):
    assert call(editor)["data"]["launch"] == A
    # Given an inventory read during the reload, which caches the reloading heartbeat.
    editor.reload()
    assert [item.status for item in editor.pool.discover_all_instances(force_refresh=True)] == [
        "reloading"
    ]
    # When the new launch is ready inside the cache window.
    editor.launch(B)
    # Then the cached reloading record is observed again instead of being dialed.
    assert call(editor)["data"]["launch"] == B
    assert editor.sent_to(B) == ["probe"]


def test_reload_in_progress_is_a_missing_session_not_an_authentication_failure(editor):
    assert call(editor)["data"]["launch"] == A
    editor.reload()
    assert refused(editor) == "no_unity_session"
    editor.pool.discover_all_instances(force_refresh=True)
    assert refused(editor) == "no_unity_session"
    assert editor.frames == [(A, "probe")]


def test_unchanged_heartbeat_sends_no_frame(editor):
    assert call(editor)["data"]["launch"] == A
    # The new listener answers, but its ready heartbeat has not been published yet.
    editor.launch(B, publish=False)
    assert refused(editor) == "no_unity_session"
    assert not editor.sent_to(B)
    # The same call succeeds once the heartbeat names the launch.
    editor.publish(B)
    assert call(editor)["data"]["launch"] == B


@pytest.mark.parametrize("fault", ["token", "proof"])
def test_credential_failure_stays_auth_required_and_sends_no_frame(editor, fault):
    assert call(editor)["data"]["launch"] == A
    if fault == "token":
        del editor.tokens[B]
    else:
        editor.forged.add(B)
    editor.launch(B)
    assert refused(editor) == "auth_required"
    assert not editor.sent_to(B)


def test_unauthenticated_listener_is_refused_without_an_authentication_failure(editor):
    assert call(editor)["data"]["launch"] == A
    # When a listener without authentication answers on the authenticated launch's port.
    editor.launch(UNAUTHENTICATED, publish=False)
    # Then the project has no session, and the command is never offered to that listener.
    assert refused(editor) == "no_unity_session"
    assert b"probe" not in editor.unauthenticated_bytes
    editor.launch(B)
    assert call(editor)["data"]["launch"] == B


def test_another_project_path_under_the_same_id_is_not_followed(editor):
    assert call(editor)["data"]["launch"] == A
    # The status file keeps its name, so the ID is unchanged, but names another project root.
    editor.launch(B, publish=False)
    editor.publish(B, path="/Elsewhere/Game/Assets")
    assert refused(editor) == "stale_connection"
    assert not editor.sent_to(B)


@contextmanager
def wire_held_until_selected(editor, connection, monkeypatch):
    """Own the connection's wire, as a running command does, until the pool has selected it."""
    held, selected = threading.Event(), threading.Event()
    real = editor.pool.get_connection

    def select(*args, **kwargs):
        try:
            return real(*args, **kwargs)
        finally:
            selected.set()

    def hold():
        with connection._io_lock:
            held.set()
            selected.wait(watchdog_timeout())

    monkeypatch.setattr(editor.pool, "get_connection", select)
    worker = threading.Thread(target=hold)
    worker.start()
    assert held.wait(watchdog_timeout())
    try:
        yield
    finally:
        selected.set()
        worker.join(watchdog_timeout())


def test_busy_connection_follows_the_new_launch_in_the_command(editor, monkeypatch):
    assert call(editor)["data"]["launch"] == A
    connection = editor.pool.get_connection(INSTANCE)
    editor.launch(B)
    # Given a selection that could not own the wire and so returned the stale endpoint.
    with wire_held_until_selected(editor, connection, monkeypatch):
        assert editor.pool.get_connection(INSTANCE) is connection
        assert connection.selected_target.listener_generation == A
        # When the command itself finds the socket closed and dials again.
        reply = connection.send_command("probe", {}, max_attempts=0)
    assert reply["data"]["launch"] == B
    assert editor.sent_to(B) == ["probe"]
    assert editor.pool._known_instances[INSTANCE].listener_generation == B


@pytest.mark.asyncio
@pytest.mark.parametrize("published", [True, False])
async def test_busy_connection_whose_session_was_lost_keeps_a_reason(
    editor, monkeypatch, published
):
    assert call(editor)["data"]["launch"] == A
    connection = editor.pool.get_connection(INSTANCE)
    editor.launch(B, publish=published)
    # Given the running command's loss handling, which leaves no session to bind the next call.
    connection.disconnect()
    with wire_held_until_selected(editor, connection, monkeypatch):
        reply = await uc.async_send_command_with_retry(
            "probe", {}, instance_id=INSTANCE, retry_on_reload=False
        )
    if published:
        assert launch_of(reply) == B, reply
        assert editor.sent_to(B) == ["probe"]
    else:
        assert isinstance(reply, uc.MCPResponse) and reply.success is False, reply
        assert (reply.data or {}).get("reason") == "no_unity_session", reply
        assert not editor.sent_to(B)


@pytest.mark.asyncio
async def test_reload_that_starts_under_a_command_keeps_a_reason(editor, monkeypatch):
    assert call(editor)["data"]["launch"] == A
    connection = editor.pool.get_connection(INSTANCE)
    # Given a bridge that stops, and writes its reload heartbeat only once the command dials it.
    editor.launch(None, publish=False)
    editor.dialled_while_stopped = editor.reload
    connection.disconnect()
    with wire_held_until_selected(editor, connection, monkeypatch):
        reply = await uc.async_send_command_with_retry("probe", {}, instance_id=INSTANCE)
    # Then the retry's own rediscovery refuses the record without a generation, with a reason.
    assert isinstance(reply, uc.MCPResponse) and reply.success is False, reply
    assert (reply.data or {}).get("reason") == "no_unity_session", reply
    assert editor.frames == [(A, "probe")]


@pytest.mark.asyncio
async def test_stored_selection_is_admitted_after_the_launch_change(
    editor, catalog_server, monkeypatch
):
    server, _, _, selected = catalog_server
    selected["project"] = INSTANCE
    monkeypatch.setattr(config, "transport_mode", "stdio")
    editor.replies["get_tool_states"] = {
        "success": True,
        "data": {"tools": [{"name": "scene_probe", "is_built_in": True, "enabled": True}]},
    }
    # Given a stored selection the pool has discovered, whose launch publishes its catalog.
    editor.pool.discover_all_instances()
    async with Client(server, mode="legacy") as client:
        assert not (await client.call_tool("scene_probe", {})).is_error
        assert editor.sent_to(A) == ["get_tool_states"]
        # When the launch is replaced and the next call arrives inside the cache window.
        editor.launch(B)
        # Then the gate reads the new launch's catalog once instead of refusing the tool.
        assert not (await client.call_tool("scene_probe", {})).is_error
    assert editor.sent_to(B) == ["get_tool_states"]

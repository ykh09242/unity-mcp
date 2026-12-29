"""Exercise the packaged proxy over real stdio pipes and a private loopback HTTP fixture."""

import asyncio
from contextlib import asynccontextmanager
import json
import os
from pathlib import Path
import sys

import pytest
from mcp_types import PROTOCOL_VERSION_META_KEY


PROXY = Path(__file__).resolve().parents[3] / "MCPForUnity/Editor/StdioProxy~/unity_mcp_proxy.py"
TOKEN = "test-only-launch-value"
SESSION = "test-only-session"


def _rpc(**fields):
    return {"jsonrpc": "2.0", **fields}


def _wire(message):
    return json.dumps(message, ensure_ascii=False).encode("utf-8")


async def _start(home, url):
    return await asyncio.create_subprocess_exec(
        sys.executable,
        "-I",
        "-u",
        str(PROXY),
        "--url",
        url,
        cwd=home,
        env={
            **os.environ,
            "HOME": str(home),
            "USERPROFILE": str(home),
            "UNITY_MCP_LOCAL_AUTH_TOKEN": "",
            "UNITY_MCP_LOCAL_AUTH_TOKEN_FILE": "",
            "HTTP_PROXY": "http://127.0.0.1:1",
            "NO_PROXY": "",
        },
        stdin=asyncio.subprocess.PIPE,
        stdout=asyncio.subprocess.PIPE,
        stderr=asyncio.subprocess.PIPE,
        limit=2 * 1024 * 1024,
    )


class Peer:
    def __init__(self):
        self.requests = asyncio.Queue()
        self.connections = {}

    async def accept(self, reader, writer):
        self.connections[writer] = reader
        method, path, _ = (await reader.readline()).decode().split()
        headers = {}
        while (line := await reader.readline()) not in (b"", b"\r\n"):
            name, value = line.decode().split(":", 1)
            headers[name.lower()] = value.strip()
        body = await reader.readexactly(int(headers.get("content-length", 0)))
        self.requests.put_nowait(
            (method, path, headers, json.loads(body) if body else None, writer)
        )

    async def expect(self, method, body=None, *, session=False):
        verb, path, headers, message, writer = await self.requests.get()
        assert (verb, path, message) == (method, "/mcp", body)
        assert headers["x-unity-mcp-token"] == TOKEN
        assert headers.get("mcp-session-id") == (SESSION if session else None)
        if session:
            assert headers["mcp-protocol-version"] == "2025-11-25"
        return writer, headers

    async def receive(self):
        line = await self.proc.stdout.readline()
        assert line, await self.proc.stderr.read()
        assert TOKEN.encode() not in line
        return json.loads(line)

    def send(self, msg):
        self.proc.stdin.write(_wire(msg) + b"\n")


def _respond(writer, body=b"", *, status=200, headers="", sse=False):
    mime = "text/event-stream" if sse else "application/json"
    writer.write(
        (
            f"HTTP/1.1 {status} Test\r\nContent-Type: {mime}\r\n"
            f"Connection: close\r\nContent-Length: {len(body)}\r\n{headers}\r\n"
        ).encode()
        + body
    )
    writer.close()


@asynccontextmanager
async def _proxy(home, *, expected_exit=0):
    peer = Peer()
    async with await asyncio.start_server(peer.accept, "127.0.0.1", 0) as server:
        port = server.sockets[0].getsockname()[1]
        auth = home / ".unity-mcp" / "auth"
        auth.mkdir(parents=True)
        (auth / f"token-{port}").write_text(TOKEN, encoding="utf-8")
        peer.proc = proc = await _start(home, f"http://localhost:{port}/mcp")
        try:
            async with asyncio.timeout(35):
                yield peer
                proc.stdin.close()
                await asyncio.wait_for(proc.wait(), timeout=7)
                stderr = await proc.stderr.read()
                assert proc.returncode == expected_exit, stderr
                assert TOKEN.encode() not in stderr
                assert await proc.stdout.read() == b""
                assert peer.requests.empty()
        finally:
            if proc.returncode is None:
                proc.kill()
                await proc.wait()
            for writer in peer.connections:
                writer.close()


@pytest.mark.asyncio
async def test_stdio_session_sse_and_cancel(tmp_path):
    async with _proxy(tmp_path) as peer:
        init = _rpc(
            method="initialize",
            id="0",
            params={
                "protocolVersion": "2025-11-25",
                "capabilities": {"roots": {"listChanged": True}},
                "clientInfo": {"name": "Desktop", "version": "1"},
            },
        )
        peer.send(init)
        writer, headers = await peer.expect("POST", init)
        assert "mcp-protocol-version" not in headers
        result = _rpc(
            id="0",
            result={
                "protocolVersion": "2025-11-25",
                "capabilities": {"tools": {}, "resources": {}},
                "serverInfo": {"name": "Unity", "version": "1"},
            },
        )
        _respond(writer, _wire(result), headers=f"Mcp-Session-Id: {SESSION}\r\n")
        assert await peer.receive() == result

        ready = _rpc(method="notifications/initialized")
        peer.send(ready)
        # The SDK may open the server-notification stream before or after the notification POST.
        notice = _rpc(method="notifications/tools/list_changed")
        roots = _rpc(method="roots/list", id=9)
        expected = {"GET", "POST"}
        while expected:
            verb, path, headers, body, writer = await peer.requests.get()
            expected.remove(verb)
            assert path == "/mcp"
            assert headers["x-unity-mcp-token"] == TOKEN
            assert headers["mcp-session-id"] == SESSION
            assert headers["mcp-protocol-version"] == "2025-11-25"
            if verb == "POST":
                assert body == ready
                _respond(writer, status=202)
            else:
                assert verb == "GET"
                writer.write(b"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\n\r\n")
                writer.write(b"data: " + _wire(notice) + b"\n\n")
                writer.write(b"data: " + _wire(roots) + b"\n\n")
        assert await peer.receive() == notice
        assert await peer.receive() == roots
        roots_reply = _rpc(id=9, result={"roots": []})
        peer.send(roots_reply)
        writer, _ = await peer.expect("POST", roots_reply, session=True)
        _respond(writer, status=202)

        pending = _rpc(method="tools/call", id=7, params={"name": "wait"})
        peer.send(pending)
        await peer.expect("POST", pending, session=True)
        request = _rpc(method="resources/read", id="7", params={"uri": "unity://editor"})
        peer.send(request)
        writer, _ = await peer.expect("POST", request, session=True)
        progress = _rpc(method="notifications/progress", params={"progressToken": 0, "progress": 1})
        # Unity permits results above the SDK's default single-event limit of one MiB.
        text = "줄\n2" + ("x" * 1024 * 1024)
        reply = _rpc(id="7", result={"contents": [{"uri": "unity://editor", "text": text}]})
        events = b"".join(b"data: " + _wire(m) + b"\n\n" for m in (progress, reply))
        _respond(writer, events, sse=True)
        assert await peer.receive() == progress
        assert await peer.receive() == reply

        cancel = _rpc(method="notifications/cancelled", params={"requestId": 7})
        peer.send(cancel)
        writer, _ = await peer.expect("POST", cancel, session=True)
        _respond(writer, status=202)
        peer.proc.stdin.close()
        # Leave DELETE and the cancelled tool's POST open. EOF must still release the process.
        await peer.expect("DELETE", session=True)


@pytest.mark.asyncio
async def test_stdio_sessionless_headers_and_refusals(tmp_path):
    async with _proxy(tmp_path) as peer:
        for index, (method, selectors, name) in enumerate(
            [
                ("server/discover", {}, None),
                ("tools/list", {}, None),
                ("tools/call", {"name": "select"}, "select"),
                ("resources/read", {"uri": "unity://editor"}, "unity://editor"),
            ]
        ):
            params = {"_meta": {PROTOCOL_VERSION_META_KEY: "2026-07-28"}, **selectors}
            message = _rpc(method=method, id=index, params=params)
            peer.send(message)
            writer, headers = await peer.expect("POST", message)
            assert headers["mcp-protocol-version"] == "2026-07-28"
            assert headers["mcp-method"] == method
            assert headers.get("mcp-name") == name
            if method == "tools/call":
                _respond(writer, status=307, headers=f"Location: /other?key={TOKEN}\r\n")
            elif method == "resources/read":
                _respond(writer, TOKEN.encode(), status=401)
            else:
                body = _rpc(id=index, result={"tools": []})
                _respond(writer, _wire(body))
                assert await peer.receive() == body
                continue
            response = await peer.receive()
            assert response["id"] == index and "error" in response

        # Modern cancellation closes the named POST without sending a notification over HTTP.
        params = {"_meta": {PROTOCOL_VERSION_META_KEY: "2026-07-28"}, "name": "wait"}
        pending = _rpc(method="tools/call", id="cancel-me", params=params)
        peer.send(pending)
        writer, _ = await peer.expect("POST", pending)
        peer.send(_rpc(method="notifications/cancelled", params={"requestId": "cancel-me"}))
        assert await asyncio.wait_for(peer.connections[writer].read(), timeout=5) == b""


@pytest.mark.asyncio
async def test_lost_write_response_disconnects_without_replay_or_waiting_for_stdin(tmp_path):
    async with _proxy(tmp_path, expected_exit=1) as peer:
        message = _rpc(method="tools/call", id=1, params={"name": "write_once"})
        peer.send(message)
        writer, _ = await peer.expect("POST", message)
        writer.close()
        await asyncio.wait_for(peer.proc.wait(), timeout=7)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "url,code",
    [
        ("http://127.0.0.1:8080/mcp", 1),
        ("http://localhost.example:8080/mcp", 2),
        (f"http://127.0.0.1:8080/mcp?token={TOKEN}", 2),
        ("http://127.0.0.1:8080@remote.example/mcp", 2),
    ],
)
async def test_stdio_rejects_invalid_endpoint_or_missing_launch(tmp_path, url, code):
    proc = await _start(tmp_path, url)
    stdout, stderr = await asyncio.wait_for(proc.communicate(), timeout=15)
    assert proc.returncode == code
    assert not stdout and stderr and TOKEN.encode() not in stderr

"""Only synthetic peers and test-only credentials exercise the stress CLIs."""

import asyncio
import json
from pathlib import Path
import sys

import pytest

from tools import stress_editor_state as state
from tools import stress_mcp as stress


@pytest.mark.asyncio
@pytest.mark.parametrize("tool", [stress, state])
@pytest.mark.parametrize("mode", ["ok", "refused", "mismatch", "error", "closed"])
async def test_stress_cli_accepts_only_authenticated_success(tool, mode, tmp_path, monkeypatch):
    from transport.legacy import stdio_credentials
    from transport.legacy.stdio_auth import authentication_proof

    token = "a" * 64
    generation, challenge, session = "1" * 32, "2" * 64, "3" * 32
    sent = []
    commands = []
    errors = []
    work = set()

    def provide(selected):
        sent.append(selected)
        return token

    monkeypatch.setattr(stdio_credentials, "read_stdio_token", provide)

    async def serve(reader, writer):
        work.add(asyncio.current_task())
        try:
            writer.write(
                f"WELCOME UNITY-MCP 2 FRAMING=1 AUTH=HMAC-SHA256 SERVER={generation} CHALLENGE={challenge}\n".encode()
            )
            await writer.drain()
            request = json.loads(await stress.read_frame(reader))
            assert request["type"] == "authenticate"
            nonce = request["client_nonce"]
            assert request["proof"] == authentication_proof(
                token, ["client", generation, challenge, nonce]
            )
            reply = {
                "type": "authenticated",
                "version": 2,
                "session_id": session,
                "proof": authentication_proof(
                    token, ["server", generation, challenge, nonce, session]
                ),
            }
            if mode == "refused":
                reply = {
                    "type": "authentication_refused",
                    "version": 2,
                    "code": "client_admission_refused",
                }
            await stress.write_frame(writer, json.dumps(reply).encode())
            while True:
                command = await stress.read_frame(reader)
                commands.append(command)
                result = (
                    {"message": "pong"} if command == b"ping" else {"success": True, "data": {}}
                )
                response = (
                    {"status": "error"}
                    if mode == "error"
                    else {"status": "success", "result": result}
                )
                await stress.write_frame(writer, json.dumps(response).encode())
        except (ConnectionError, OSError):
            pass
        except Exception as error:
            errors.append(error)
        finally:
            writer.close()
            work.discard(asyncio.current_task())

    server = await asyncio.start_server(serve, "127.0.0.1", 0)
    port = server.sockets[0].getsockname()[1]
    if mode == "closed":
        server.close()
        await server.wait_closed()
    project = tmp_path / "project"
    project.mkdir()
    monkeypatch.setenv("UNITY_MCP_STATUS_DIR", str(tmp_path))
    (tmp_path / "unity-mcp-status-fixture.json").write_text(
        json.dumps(
            {
                "unity_port": port,
                "listener_generation": "4" * 32 if mode == "mismatch" else generation,
                "project_path": (project / "Assets").as_posix(),
            }
        ),
        encoding="utf-8",
    )
    arguments = ["stress", "--project", str(project), "--duration", "0.35"]
    if tool is stress:
        arguments += ["--clients", "1"]
    monkeypatch.setattr(sys, "argv", arguments)
    try:
        code = await asyncio.wait_for(tool.main(), timeout=5)
    finally:
        server.close()
        await server.wait_closed()
        if work:
            await asyncio.wait_for(asyncio.gather(*work), timeout=2)
    assert not errors
    assert code == (0 if mode == "ok" else 1)
    assert bool(sent) == (mode not in {"closed", "mismatch"})
    assert bool(commands) == (mode in {"ok", "error"})
    for command in commands:
        if tool is stress:
            assert command == b"ping"
        else:
            assert json.loads(command)["type"] == "get_editor_state"


@pytest.mark.parametrize("suffix", ["sh", "bat"])
def test_fork_scripts_select_only_fork_beta_and_explicit_push(suffix):
    script = Path(__file__).resolve().parents[1] / f"update_fork.{suffix}"
    commands = [
        line for line in script.read_text(encoding="utf-8").splitlines() if line.startswith("git ")
    ]
    assert commands == [
        "git checkout beta",
        "git fetch --no-tags upstream refs/heads/main",
        "git merge --no-edit FETCH_HEAD",
        "git push origin HEAD:refs/heads/beta",
    ]

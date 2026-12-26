"""An implicit source import must never follow a bare hash to a literal namesake."""

import json

import httpx
import pytest

from cli.utils import connection
from cli.utils.config import CLIConfig
from tests.http.test_local_project_context import (
    A_HASH,
    B_HASH,
    Peer,
    environment,  # noqa: F401
    hub_environment,  # noqa: F401
)
from tests.test_source_freshness_contracts import current


@pytest.mark.asyncio
@pytest.mark.parametrize("guarded", [False, True])
@pytest.mark.parametrize(
    "transition", ["stable", "offline", "return", "after_import", "after_probe"]
)
async def test_automatic_import_cannot_follow_a_namesake(
    environment, monkeypatch, guarded, transition
):
    hub, _, a, b, server = environment
    await b.endpoint.on_disconnect(b.websocket, 1000)
    neighbor = await Peer(hub, b.root, B_HASH).register(A_HASH)
    peers = [a]
    expected = ["get_compile_job", "refresh_unity", "get_compile_job", "run_tests"]
    cut = {"offline": 1, "return": 1, "after_import": 2, "after_probe": 3}.get(transition)
    commands = []

    async def forward(request):
        if request.url.path == "/api/instances":
            return await server.request(request.method, request.url.path, content=request.content)
        assert request.url.path == ("/api/context-command" if guarded else "/api/command")
        body = json.loads(request.content)
        command = body["type"]
        commands.append(command)
        reply = {"success": True}
        if command == "get_compile_job":
            proof = {**current(), "test_job_identity": True}
            if len(commands) == 1:
                proof["status"] = "changed"
            reply["source_freshness"] = proof
            reply["editor_target"] = {"instance": "Same@" + A_HASH, "generation": "d" * 32}
        elif command == "run_tests":
            reply["data"] = {"job_id": body["params"]["mode"]["job_id"]}
        else:
            assert command == "refresh_unity" and body["params"]["compile"] == "none"
        peers[-1].reply = reply
        response = await server.post(request.url.path, json=body)
        if len(commands) == cut:
            await a.endpoint.on_disconnect(a.websocket, 1000)
            if transition == "return":
                peers.append(await Peer(hub, a.root, A_HASH).register())
        return response

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(forward)),
    )
    config = CLIConfig(
        unity_instance=A_HASH, timeout=5, expected_project_root=a.root if guarded else None
    )
    try:
        result = await connection.send_command("run_tests", {"mode": "EditMode"}, config)
    except (connection.UnityConnectionError, connection.UnityCommandError):
        result = {"success": False}
    assert not neighbor.executes
    success = transition in {"stable", "return"}
    assert result["success"] is success, result
    frames = [frame["name"] for peer in peers for frame in peer.executes]
    assert frames == (expected if success else expected[:cut])
    assert config.unity_instance == A_HASH

"""Route Click through real REST and Hub selection with identical simulated files."""

import hashlib
import importlib
import json

import anyio
import httpx
import pytest
from click.testing import CliRunner

from cli.utils import connection
from cli.utils.config import CLIConfig
from tests.http.test_local_project_context import (
    A_HASH,
    B_HASH,
    Peer,
    environment,  # noqa: F401
    hub_environment,  # noqa: F401
)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "selector,guarded,transition",
    [
        (None, False, "disconnect"),
        ("Same", False, "disconnect"),
        (A_HASH, False, "disconnect"),
        ("Same@" + A_HASH, False, "disconnect"),
        (A_HASH, True, "disconnect"),
        (None, False, "return"),
        ("Same", False, "return"),
        (A_HASH, False, "return"),
        (A_HASH, True, "return"),
        (None, False, "default"),
        (None, False, "offline_default"),
        (None, False, "stable"),
    ],
)
async def test_script_lookup_and_edit_share_one_project(
    environment, monkeypatch, selector, guarded, transition
):
    hub, _, a, b, server = environment
    monkeypatch.delenv("UNITY_MCP_DEFAULT_INSTANCE", raising=False)
    if transition == "default":
        monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", A_HASH)
    else:
        await b.endpoint.on_disconnect(b.websocket, 1000)
    if transition == "offline_default":
        monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", B_HASH)
    config = CLIConfig(
        format="json", unity_instance=selector, expected_project_root=a.root if guarded else None
    )
    script = importlib.import_module("cli.commands.script")
    monkeypatch.setattr(script, "get_config", lambda: config)
    monkeypatch.setattr(connection, "get_config", lambda: config)
    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    original = b"class Foo {}"
    buffers = {A_HASH: original, B_HASH: original}
    peers = [a, b]
    commands = []

    async def forward(request):
        if request.url.path == "/api/instances":
            if request.method == "POST":
                response = await server.post(request.url.path, json=json.loads(request.content))
                assert response.status_code == 200, response.text
                return response
            return await server.get(request.url.path)
        assert request.url.path == ("/api/context-command" if guarded else "/api/command")
        payload = json.loads(request.content)
        action = payload["params"]["action"]
        commands.append(action)
        before = [len(peer.executes) for peer in peers]
        for peer in peers:
            digest = hashlib.sha256(buffers[peer.project_hash]).hexdigest()
            if action == "get_sha":
                peer.reply = {"success": True, "data": {"sha256": digest}}
            else:
                assert action == "apply_text_edits"
                assert payload["params"]["precondition_sha256"] == digest
                peer.reply = {"success": True, "data": {"source_saved": True, "editsApplied": 1}}
        response = await server.post(request.url.path, json=payload)
        if action == "apply_text_edits":
            for peer, count in zip(peers, before):
                if len(peer.executes) > count:
                    buffers[peer.project_hash] = b"// " + buffers[peer.project_hash]
        elif transition in {"disconnect", "return"}:
            await a.endpoint.on_disconnect(a.websocket, 1000)
            peers.append(
                await Peer(hub, b.root, B_HASH).register(A_HASH if selector == A_HASH else "Same")
            )
            if transition == "return":
                peers.append(await Peer(hub, a.root, A_HASH).register())
        elif transition == "default":
            monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", B_HASH)
        return response

    def wire(request):
        return anyio.from_thread.run(forward, request)

    monkeypatch.setattr(
        connection, "_http_client", lambda _: httpx.AsyncClient(transport=httpx.MockTransport(wire))
    )
    edits = [{"startLine": 1, "startCol": 1, "endLine": 1, "endCol": 1, "newText": "// "}]
    args = ["edit", "Assets/Foo.cs", "--edits", json.dumps(edits)]
    result = await anyio.to_thread.run_sync(CliRunner().invoke, script.script, args)
    assert all(not peer.executes for peer in peers if peer.project_hash == B_HASH)
    changed = transition in {"return", "stable", "default"}
    assert result.exit_code == (0 if changed else 1), result.output
    assert json.loads(result.stdout)["success"] is changed
    assert buffers == {A_HASH: b"// " + original if changed else original, B_HASH: original}
    assert commands == ([] if transition == "offline_default" else ["get_sha", "apply_text_edits"])
    assert sum(len(peer.executes) for peer in peers) == (
        len(commands) if changed else int(bool(commands))
    )
    assert config.unity_instance == selector

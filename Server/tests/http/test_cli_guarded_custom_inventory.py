"""Guarded custom inventory through Click, local HTTP and the real Editor registry."""

import json
from pathlib import Path

import anyio
from click.testing import CliRunner
import httpx
import pytest

from cli.main import cli
from cli.utils import connection
from cli.utils import config as cli_config
from services.custom_tool_service import CustomToolService
from tests.http.test_local_project_context import (
    A_HASH,
    B_HASH,
    TOKEN,
    Peer,
    environment,
    hub_environment,
)  # noqa: F401
from transport.local_project_context import project_root_digest


@pytest.fixture
def inventory_peer_tools(environment, monkeypatch):
    hub, _, _, _, _ = environment
    service = CustomToolService.get_instance()
    monkeypatch.setattr(hub, "_mcp", service._mcp)
    return service


async def publish(peer, name):
    await peer.endpoint.on_receive(
        peer.websocket, {"type": "register_tools", "tools": [{"name": name}]}
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("command", ["tool", "custom_tool"])
@pytest.mark.parametrize("matches", [True, False])
async def test_cli_guarded_inventory_refuses_a_different_root_on_the_same_server(
    environment, inventory_peer_tools, monkeypatch, tmp_path, command, matches
):
    _, _, a, b, client = environment
    await publish(a, "inventory_a")
    await publish(b, "inventory_b")
    monkeypatch.chdir(tmp_path)
    for option in ("HOST", "HTTP_PORT", "TIMEOUT", "FORMAT", "INSTANCE"):
        monkeypatch.delenv("UNITY_MCP_" + option, raising=False)
    monkeypatch.setattr(cli_config, "_config", None)
    monkeypatch.setattr(connection, "_auth_headers", lambda config: {"X-Unity-MCP-Token": TOKEN})
    root = Path(a.root if matches else b.root)
    (root / "Assets").mkdir(parents=True)
    (root / "ProjectSettings").mkdir()
    (root / "ProjectSettings/ProjectVersion.txt").write_text("6000.0", encoding="utf-8")

    concrete_client = httpx.AsyncClient
    seen = []

    async def forward(request):
        seen.append((request.method, request.url.path))
        response = await client.request(
            request.method, request.url.path, content=request.content, headers=request.headers
        )
        return httpx.Response(
            response.status_code,
            content=response.content,
            headers=response.headers,
            request=request,
        )

    monkeypatch.setattr(
        connection.httpx,
        "AsyncClient",
        lambda **kw: concrete_client(
            transport=httpx.MockTransport(lambda request: anyio.from_thread.run(forward, request)),
            **kw,
        ),
    )

    args = [
        "--expect-project",
        str(root),
        "--instance",
        A_HASH,
        "--format",
        "json",
        command,
        "list",
    ]
    result = await anyio.to_thread.run_sync(lambda: CliRunner().invoke(cli, args))

    assert seen == [("POST", "/api/custom-tools")]
    assert a.executes == b.executes == []
    payload = json.loads(result.stdout)
    if matches:
        assert result.exit_code == 0, result.output
        assert [tool["name"] for tool in payload["tools"]] == ["inventory_a"]
    else:
        assert result.exit_code == 1, result.output
        assert payload["data"]["reason"] == "project_context_mismatch"
        assert "tools" not in payload


@pytest.mark.asyncio
@pytest.mark.parametrize("replace", [True, False])
async def test_guarded_inventory_keeps_its_registration_during_catalog_lookup(
    environment, inventory_peer_tools, monkeypatch, replace
):
    hub, _, a, b, client = environment
    await publish(a, "inventory_a")
    await publish(b, "inventory_b")
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", A_HASH)
    service = inventory_peer_tools
    original = service.list_registered_tools

    async def switch_target(project_id):
        assert project_id == A_HASH
        tools = await original(project_id)
        monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", B_HASH)
        if replace:
            await a.endpoint.on_disconnect(a.websocket, 1000)
            replacement = await Peer(hub, b.root, A_HASH).register()
            await publish(replacement, "inventory_replacement")
        return tools

    with monkeypatch.context() as patch:
        patch.setattr(service, "list_registered_tools", switch_target)
        response = await client.post(
            "/api/custom-tools",
            json={
                "unity_instance": A_HASH,
                "expected_project_root_sha256": project_root_digest(a.root),
            },
        )

    neighbor = await client.get("/api/custom-tools")
    assert [tool["name"] for tool in neighbor.json()["tools"]] == ["inventory_b"]
    if replace:
        assert response.status_code == 409
        assert "tools" not in response.json()
    else:
        assert response.status_code == 200
        assert [tool["name"] for tool in response.json()["tools"]] == ["inventory_a"]

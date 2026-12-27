"""Replay the published job address through the normal MCP selection middleware."""

import asyncio
import ast
from importlib import import_module
import inspect
import json
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import AsyncMock

from fastmcp import Client
from click.testing import CliRunner
import httpx
import pytest

from models.unity_response import MCPResponse
from services.registry.capability_catalog import CAPABILITIES
from services.tools.get_compile_job import get_compile_job
from tests.test_cli_refresh_readiness import TARGET, ready_state, refresh_cli  # noqa: F401
from tests.test_compile_job_contracts import native_job
from tests.test_refresh_selection_budget import routed_refresh  # noqa: F401
from tests.test_response_delivery import register_isolated
from transport.legacy import unity_connection
from transport.local_http_target import addresses_job

OWNER = TARGET["instance"].split("@")[1]
OTHER = "b" * 16
JOB = "c" * 32


def editor(name, digest, port=6401, legacy_hash=None):
    return SimpleNamespace(
        id=f"{name}@{digest}",
        name=name,
        hash=digest,
        port=port,
        path=f"/{name}",
        legacy_hash=legacy_hash,
    )


@pytest.mark.parametrize("cli_start", [True, False])
@pytest.mark.parametrize(
    "tool,action,command",
    [
        ("manage_build", "build", ["build", "run"]),
        ("manage_packages", "resolve_packages", ["packages", "resolve"]),
    ],
)
def test_replay_lost_start_arguments_without_the_cli_wrapper(
    routed_refresh, monkeypatch, tool, action, command, cli_start
):
    from cli.main import cli
    from cli.utils import connection

    lost = {"success": False, "data": {"reason": "outcome_unknown"}}
    module = import_module("services.tools." + tool)
    register_isolated(routed_refresh.server, getattr(module, tool))
    send = AsyncMock(return_value=lost)
    monkeypatch.setattr(module, "send_with_unity_instance", send)
    inventory = [editor("Same", OWNER)]
    pool = unity_connection.UnityConnectionPool()
    monkeypatch.setattr(unity_connection, "get_unity_connection_pool", lambda: pool)
    monkeypatch.setattr(pool, "discover_exact_instance", AsyncMock(return_value=inventory))
    monkeypatch.setattr(
        routed_refresh.middleware, "_discover_instances", AsyncMock(return_value=inventory)
    )
    if cli_start:

        def respond(request):
            return httpx.Response(200, json=lost, headers={"X-Unity-MCP-Accepting-Instance": OWNER})

        with monkeypatch.context() as patch:
            patch.setattr(connection, "_auth_headers", lambda _: {})
            patch.setattr(
                connection,
                "_http_client",
                lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
            )
            result = CliRunner().invoke(
                cli, ["--no-project-context", "--format", "json", "--instance", "Same", *command]
            )
        assert result.exit_code == 1
        reply = json.loads(result.stdout)

    async def replay():
        async with Client(routed_refresh.server) as client:
            if cli_start:
                data = reply["data"]
            else:
                response = await client.call_tool(tool, {"action": action, "unity_instance": OWNER})
                data = response.structured_content["data"]
                send.assert_awaited_once()
                send.reset_mock()
            call = data["next_action"]
            send.return_value = {"success": True, "data": {"job_id": data["job_id"]}}
            inventory[:] = [editor("Same", OTHER)]
            refused = await client.call_tool(call["tool"], call["arguments"], raise_on_error=False)
            send.assert_not_awaited()
            assert refused.is_error
            inventory.append(editor("Same", OWNER, port=6402))
            await client.call_tool(call["tool"], call["arguments"])
            send.assert_awaited_once()
            assert send.await_args.args[1:3] == (f"Same@{OWNER}", tool)
            assert send.await_args.args[3]["job_id"] == data["job_id"]

    asyncio.run(replay())


@pytest.mark.parametrize("wait", [False, True])
@pytest.mark.parametrize("selector", [None, "Fixture"])
@pytest.mark.parametrize("lost", [False, True])
def test_replay_cli_compile_call_through_mcp(
    refresh_cli, routed_refresh, monkeypatch, wait, selector, lost
):
    invoke, requests, _ = refresh_cli

    def reply(payload):
        if payload["type"] == "get_editor_state":
            return httpx.Response(200, json=ready_state())
        header = {"X-Unity-MCP-Accepting-Instance": OWNER}
        if lost:
            return httpx.Response(502, json={"success": False}, headers=header)
        data = {
            "editor_target": TARGET,
            "compilation": native_job(payload["params"]["compile_id"], "success"),
        }
        return httpx.Response(200, json={"success": True, "data": data}, headers=header)

    result = invoke(reply, ["--compile"] + ([] if wait else ["--no-wait"]), selector=selector)
    assert result.exit_code == int(lost)
    call = json.loads(result.stdout)["data"]["follow_up"]["next_call"]
    compile_id = requests[0][0]["params"]["compile_id"]
    assert call["arguments"]["unity_instance"] == OWNER
    assert call["arguments"]["compile_id"] == compile_id
    register_isolated(routed_refresh.server, get_compile_job)
    inventory = []
    monkeypatch.setattr(
        routed_refresh.middleware, "_discover_instances", AsyncMock(return_value=inventory)
    )
    send = routed_refresh.send
    native = {"success": True, "data": native_job(compile_id, "success")}
    send.return_value = MCPResponse(**native) if wait else native

    async def replay():
        async with Client(routed_refresh.server) as client:
            for name in (OWNER, "Fixture"):
                inventory[:] = [editor(name, OTHER)]
                refused = await client.call_tool(
                    call["tool"], call["arguments"], raise_on_error=False
                )
                send.assert_not_awaited()
                assert refused.is_error
            inventory.append(editor("Fixture", OWNER, port=6402))
            restored = await client.call_tool(call["tool"], call["arguments"])
            assert restored.structured_content["data"]["outcome"] == "success"
            send.assert_awaited_once()
            assert send.await_args.args[1:3] == (TARGET["instance"], "get_compile_job")
            assert send.await_args.args[3] == {
                key: value for key, value in call["arguments"].items() if key != "unity_instance"
            }

    asyncio.run(replay())


@pytest.mark.asyncio
@pytest.mark.parametrize("selector", [OWNER.upper(), "00006401", "deadbeef"])
@pytest.mark.parametrize("default", [False, True])
async def test_job_hash_never_becomes_a_name_or_port(
    routed_refresh, monkeypatch, selector, default
):
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", selector)
    pool = unity_connection.UnityConnectionPool()
    monkeypatch.setattr(unity_connection, "get_unity_connection_pool", lambda: pool)
    foreign_hash = "deadbeefaaaaaaaa" if selector == "deadbeef" else OTHER
    inventory = [editor(selector, foreign_hash)]
    monkeypatch.setattr(pool, "discover_fresh_inventory", AsyncMock(return_value=inventory))
    register_isolated(routed_refresh.server, get_compile_job)
    send = routed_refresh.send
    send.return_value = {"success": True, "data": native_job(JOB, "success")}
    args = {"compile_id": JOB}
    if not default:
        args["unity_instance"] = selector
    async with Client(routed_refresh.server) as client:
        refused = await client.call_tool("get_compile_job", args, raise_on_error=False)
        send.assert_not_awaited()
        assert refused.is_error
        # Integer ports are still deliberate port selections, even for job reads.
        await client.call_tool("get_compile_job", {"unity_instance": 6401, "compile_id": JOB})
        assert send.await_args.args[1] == inventory[0].id
        send.reset_mock()
        digest = selector.lower()
        if digest == "deadbeef":
            owner = editor("Fixture", digest + "12345678", port=6402, legacy_hash=digest)
        else:
            owner = editor("Fixture", digest, port=6402)
        inventory.append(owner)
        await client.call_tool("get_compile_job", args)
        send.assert_awaited_once()
        assert send.await_args.args[1] == owner.id


@pytest.mark.asyncio
async def test_addressed_tools_and_mixed_batches_pin_the_selected_mcp_project(
    routed_refresh, monkeypatch
):
    from services.registry import tool_registry
    from services.registry.capability_adapter import register_capability
    from tests.test_batch_settlement import batch

    server, send = routed_refresh.server, routed_refresh.send
    inventory = [editor(OWNER, OTHER)]
    monkeypatch.setattr(
        routed_refresh.middleware, "_discover_instances", AsyncMock(return_value=inventory)
    )
    monkeypatch.setattr(tool_registry, "_tool_registry", list(tool_registry._tool_registry))
    calls = []
    for tool in ("generate_audio", "generate_image", "generate_model", "import_model"):
        module = import_module("services.tools." + tool)
        register_isolated(server, getattr(module, tool))
        monkeypatch.setattr(module, "send_with_unity_instance", send)
        for action in ("status", "cancel"):
            calls.append((tool, {"action": action, "job_id": JOB}))
    scene = import_module("services.tools.manage_scene")
    capability = next(item for item in CAPABILITIES if item.name == "scene_validate")
    server.tool(register_capability(capability, scene.manage_scene))
    register_isolated(server, scene.manage_scene)
    monkeypatch.setattr(scene, "send_with_unity_instance", send)
    monkeypatch.setattr(scene, "preflight", AsyncMock(return_value=None))
    for tool in ("manage_scene", "scene_validate"):
        calls.append((tool, {"action": "validate", "continuation": JOB}))

    batches = import_module("services.tools.batch_execute")
    signature = inspect.signature(batches.batch_execute)
    register_isolated(server, batches.batch_execute)
    # Operation admission binds positional calls against the shared handler's signature.
    assert inspect.signature(batches.batch_execute) == signature
    monkeypatch.setattr(batches, "send_with_unity_instance", send)
    settings = AsyncMock(return_value=None)
    monkeypatch.setattr(batches, "_get_max_commands_from_editor_state", settings)
    members = [
        {"tool": "manage_scene", "params": {"action": "get_active"}},
        {"tool": "generate_audio", "params": {"action": "status", "jobId": JOB}},
    ]
    calls.extend(
        [
            ("batch_execute", {"commands": members}),
            ("batch_execute", {"commands": members[::-1], "preview": {"token": "fixture"}}),
        ]
    )

    async with Client(server) as client:
        for tool, params in calls:
            refused = await client.call_tool(
                tool, {**params, "unity_instance": OWNER}, raise_on_error=False
            )
            assert refused.is_error, (tool, params)
        send.assert_not_awaited()
        settings.assert_not_awaited()
        scene.preflight.assert_not_awaited()

        await client.call_tool("scene_validate", {"action": "validate", "unity_instance": OWNER})
        assert send.await_args.args[1] == inventory[0].id
        inventory.append(editor("Fixture", OWNER, port=6402))
        for tool, params in calls:
            send.reset_mock()
            if "commands" in params:
                send.return_value = batch(params["commands"], {}, {})
            result = await client.call_tool(tool, {**params, "unity_instance": OWNER})
            assert result.structured_content["success"] is True, (tool, params)
            send.assert_awaited_once()
            command = "batch_apply_preview" if "preview" in params else tool
            assert send.await_args.args[1:3] == (TARGET["instance"], command)


def test_public_job_inputs_and_generated_adapters_have_a_routing_decision():
    """A new addressed parameter must be classified before it can reuse name fallback."""
    from tests.http.test_local_job_target import ASSET_TOOLS, FOLLOW_UPS, SCENE_TOOLS, STARTS

    keys = {
        "job_id",
        "compile_id",
        "recording_id",
        "suite_id",
        "audit_id",
        "continuation",
        "build_id",
        "query_id",
        "mutation_id",
    }
    tools = {item.name for item in CAPABILITIES if keys.intersection(item.parameters)}
    root = Path(__file__).resolve().parents[1] / "src/services/tools"
    for path in root.rglob("*.py"):
        source = path.read_text(encoding="utf-8-sig")
        if any(key in source for key in keys):
            for node in ast.parse(source).body:
                if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)) and any(
                    isinstance(decorator, ast.Call)
                    and getattr(decorator.func, "id", None) == "mcp_for_unity_tool"
                    for decorator in node.decorator_list
                ):
                    arguments = {arg.arg for arg in [*node.args.args, *node.args.kwonlyargs]}
                    if arguments & keys:
                        tools.add(node.name)
    cases = [
        *FOLLOW_UPS,
        *STARTS,
        *((name, {"action": "status", "job_id": JOB}) for name in ASSET_TOOLS),
        *((name, {"action": "validate", "continuation": JOB}) for name in SCENE_TOOLS),
        ("view_test_results", {"job_id": JOB}),
        ("wait_for_operation", {"kind": "build", "job_id": JOB}),
    ]
    assert tools == {name for name, _ in cases}
    for name, params in cases:
        assert addresses_job(name, params), (name, params)


@pytest.mark.asyncio
@pytest.mark.parametrize("owner", [OWNER, OWNER[:8]])
async def test_sdk_generated_ids_pin_the_project_before_selection(
    routed_refresh, monkeypatch, owner
):
    from tests.http.test_local_job_target import STARTS

    inventory = [editor(owner, OTHER)]
    monkeypatch.setattr(
        routed_refresh.middleware, "_discover_instances", AsyncMock(return_value=inventory)
    )
    modules = [import_module("services.tools.manage_" + name) for name in ("packages", "build")]
    send = AsyncMock(return_value={"success": True})
    for module, kind in zip(modules, ("packages", "build")):
        register_isolated(routed_refresh.server, getattr(module, "manage_" + kind))
        monkeypatch.setattr(module, "_send_" + kind + "_command", send)
    for tool, params in STARTS:
        if tool in ("manage_packages", "manage_build"):
            assert addresses_job(tool, {"action": params["action"]}, sdk=True)
            assert not addresses_job(tool, {"action": params["action"]})
    async with Client(routed_refresh.server) as client:
        for tool, action in (
            ("manage_packages", "list_packages"),
            ("manage_packages", "resolve_packages"),
            ("manage_build", "build"),
        ):
            args = {"action": action, "unity_instance": owner}
            send.reset_mock()
            refused = await client.call_tool(tool, args, raise_on_error=False)
            assert refused.is_error
            send.assert_not_awaited()
            inventory.append(editor("Fixture", OWNER, port=6402, legacy_hash=OWNER[:8]))
            await client.call_tool(tool, args, raise_on_error=False)
            send.assert_awaited_once()
            target, wire = send.await_args.args
            assert target == inventory[-1].id
            assert any(wire.get(key) for key in ("build_id", "mutation_id", "query_id"))
            inventory.pop()
    assert addresses_job("manage_editor", {"action": "play", "job_id": JOB})
    assert not addresses_job("manage_editor", {"action": "play"})

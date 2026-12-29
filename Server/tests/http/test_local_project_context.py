"""Guarded local REST commands use a real registry/hub and inert native wire peers."""

from tests.timing import watchdog_timeout

import asyncio
import json
import os
import shlex
from importlib import import_module

import anyio
import httpx
import pytest
import pytest_asyncio
from starlette.websockets import WebSocket

from tests.http.test_plugin_session_targeting_and_eviction import hub_environment

A_HASH = "a" * 16
B_HASH = "b" * 16
TOKEN = "owned-project-context-auth"


class Peer:
    """Only downstream native I/O is fake; server selection/admission remain real."""

    def __init__(self, hub, root, project_hash=A_HASH, reply=None):
        self.hub, self.root, self.project_hash = (
            hub,
            str(root) if root is not None else None,
            project_hash,
        )
        self.reply = reply or {"success": True, "data": {"observed": True}}
        self.executes = []
        self.closes = []
        self.before_reply = None
        self.incoming = asyncio.Queue()
        self.incoming.put_nowait({"type": "websocket.connect"})
        scope = {"type": "websocket", "path": "/owned-context-peer", "headers": []}
        self.websocket = WebSocket(scope, self.incoming.get, self.send)
        self.endpoint = hub(scope, self.incoming.get, self.send)

    async def register(self, project_name="Same"):
        await self.websocket.accept()
        await self.endpoint.on_receive(
            self.websocket,
            {
                "type": "register",
                "project_name": project_name,
                "project_hash": self.project_hash,
                "project_path": self.root,
                "unity_version": "6000.0",
            },
        )
        return self

    async def send(self, message):
        if message["type"] == "websocket.close":
            self.closes.append(message)
        if message["type"] != "websocket.send":
            return
        payload = json.loads(message["text"])
        if payload.get("type") == "execute":
            self.executes.append(payload)
            if self.before_reply is not None:
                await self.before_reply()
            await self.endpoint.on_receive(
                self.websocket,
                {
                    "type": "command_result",
                    "id": payload["id"],
                    "result": self.reply,
                },
            )


@pytest_asyncio.fixture
async def environment(hub_environment, prepared_tool_factory, monkeypatch, tmp_path):
    # Given: disposable app config and real hub state with no application sockets.
    main = import_module("main")
    from fastmcp.tools.base import Tool
    from core.config import config

    hub, registry = hub_environment
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(config, "local_auth_token", TOKEN)
    monkeypatch.setattr(
        main, "resolve_project_id_for_unity_instance", lambda value: value.rsplit("@", 1)[-1]
    )
    with pytest.MonkeyPatch.context() as patch:
        patch.setattr(Tool, "from_function", prepared_tool_factory)
        app = main.create_mcp_server(False).http_app()
    hub.configure(registry)
    a = await Peer(hub, tmp_path / "parent-a/Same").register()
    b = await Peer(hub, tmp_path / "parent-b/Same", B_HASH).register()
    try:
        async with httpx.AsyncClient(
            transport=httpx.ASGITransport(app=app),
            base_url="http://owned",
            headers={"X-Unity-MCP-Token": TOKEN},
        ) as client:
            yield hub, registry, a, b, client
    finally:
        await hub.shutdown()


def payload(root, target=A_HASH, command="owned_mutation", params=None):
    return {
        "type": command,
        "params": params or {},
        "unity_instance": target,
        "expected_project": {"root": str(root)},
    }


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "action,output_format,pending",
    [
        ("list", "text", True),
        ("list", "table", True),
        ("search", "json", True),
        ("list", "json", False),
        ("search", "text", False),
    ],
)
async def test_package_query_status_command_keeps_the_accepting_editor(
    environment, monkeypatch, action, output_format, pending
):
    from click.testing import CliRunner

    from cli.main import cli
    from cli.utils import connection

    # Given two Editors with the same name, and a server default initially pointing to A.
    _, _, a, b, client = environment
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", A_HASH)
    monkeypatch.delenv("UNITY_MCP_INSTANCE", raising=False)
    operation = f"{action}_packages"
    job_id = "c" * 32
    complete = {
        "success": True,
        "data": {
            "packages": [{"name": "com.fixture.owned"}],
            "count": 1,
            "job_id": job_id,
            "operation": operation,
            "status": "succeeded",
        },
    }
    a.reply = (
        {
            "success": True,
            "_mcp_status": "pending",
            "data": {"job_id": job_id, "operation": operation, "status": "running"},
        }
        if pending
        else complete
    )
    lost_reply = False

    async def forward(request):
        nonlocal job_id
        payload = json.loads(request.content)
        if payload["params"]["action"] == operation:
            job_id = payload["params"]["query_id"]
            a.reply["data"]["job_id"] = complete["data"]["job_id"] = job_id
        return await client.post(request.url.path, json=payload)

    def wire(request):
        nonlocal lost_reply
        response = anyio.from_thread.run(forward, request)
        if json.loads(request.content)["params"]["action"] == "status" and not lost_reply:
            lost_reply = True
            raise httpx.ReadTimeout("simulated lost status response", request=request)
        return response

    monkeypatch.setattr(
        connection, "_http_client", lambda _: httpx.AsyncClient(transport=httpx.MockTransport(wire))
    )
    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    runner = CliRunner()

    # When Click dispatches without an explicit instance.
    args = [action, "fixture"] if action == "search" else [action]
    start = await anyio.to_thread.run_sync(
        runner.invoke, cli, ["--no-project-context", "--format", output_format, "packages", *args]
    )

    # Then immediate results keep their existing output; pending work exposes a definite owner.
    assert start.exit_code == 0, start.output
    assert [request["params"]["action"] for request in a.executes] == [operation]
    assert not b.executes
    if not pending:
        assert "com.fixture.owned" in start.stdout
        if output_format == "json":
            assert json.loads(start.stdout) == complete
        else:
            assert "Poll with:" not in start.stdout
        return

    if output_format == "json":
        command = json.loads(start.stdout)["next_command"]
    else:
        command = start.stdout.split("Poll with: ", 1)[1].splitlines()[0]
    poll_args = shlex.split(command)[1:]
    target = poll_args[poll_args.index("--instance") + 1]
    assert target == A_HASH

    # A new default and a lost status reply leave retries on the original job and Editor.
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", B_HASH)
    timed_out = await anyio.to_thread.run_sync(runner.invoke, cli, poll_args)
    assert timed_out.exit_code == 1
    a.reply = complete
    completed = await anyio.to_thread.run_sync(runner.invoke, cli, poll_args)
    assert completed.exit_code == 0, completed.output
    assert "com.fixture.owned" in completed.stdout
    assert [request["params"] for request in a.executes[1:]] == [
        {"action": "status", "job_id": job_id},
        {"action": "status", "job_id": job_id},
    ]
    assert not b.executes


@pytest.mark.asyncio
async def test_hash_default_survives_reconnect_without_selecting_its_namesake(
    environment, monkeypatch
):
    from types import SimpleNamespace
    from tests.integration.test_helpers import DummyContext
    from transport.unity_instance_middleware import UnityInstanceMiddleware
    from transport.unity_transport import send_with_unity_instance

    hub, _, a, b, client = environment
    await a.endpoint.on_disconnect(a.websocket, 1000)
    await b.endpoint.on_disconnect(b.websocket, 1000)
    neighbor = await Peer(hub, b.root, B_HASH).register(project_name=A_HASH)
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", A_HASH)
    monkeypatch.setenv("UNITY_MCP_SESSION_RESOLVE_MAX_WAIT_S", "0")
    middleware = UnityInstanceMiddleware()
    ctx = DummyContext()
    ctx.session = SimpleNamespace(client_capabilities=None)

    async def inject():
        await middleware._inject_unity_instance(
            SimpleNamespace(fastmcp_context=ctx, message=SimpleNamespace(arguments={}))
        )
        return await ctx.get_state("unity_instance")

    assert await inject() is None
    assert not (await send_with_unity_instance(None, None, "owned_mutation", {}))["success"]
    command = {"type": "owned_mutation"}
    inventory = (await client.post("/api/instances", json={})).json()
    assert not inventory["target_ready"] and "selected_hash" not in inventory
    assert (await client.post("/api/command", json=command)).status_code == 404
    assert not neighbor.executes

    # A caller may still explicitly select the literal project name.
    explicit = await client.post("/api/command", json={**command, "unity_instance": A_HASH})
    assert explicit.json()["success"] and len(neighbor.executes) == 1
    restored = await Peer(hub, a.root, A_HASH).register()
    target = await inject()
    assert target == "Same@" + A_HASH
    assert (await send_with_unity_instance(None, target, "owned_mutation", {}))["success"]
    inventory = (await client.post("/api/instances", json={})).json()
    assert inventory["target_ready"] and inventory["selected_hash"] == A_HASH
    assert (await client.post("/api/command", json=command)).json()["success"]
    assert len(restored.executes) == 2 and len(neighbor.executes) == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("endpoint", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("batch", [None, "batch_execute", "batch_validate", "batch_apply_preview"])
async def test_raw_http_guards_script_directories_and_preview_before_native_send(
    environment, endpoint, batch
):
    _, _, a, b, client = environment

    async def post(name, parameters):
        body = payload(a.root, command=name, params=parameters)
        if batch:
            body.update(type=batch, params={"commands": [{"tool": name, "params": parameters}]})
        if endpoint == "/api/command":
            body.pop("expected_project")
        return (await client.post(endpoint, json=body)).json()

    for tool in ("manage_gameobject", "manage_ui", "gameobject_edit", "ui_source"):
        for preview in (True, False):
            rejected = await post(tool, {"action": "delete", "preview": preview})
            assert rejected["success"] is False and "preview" in rejected["error"]
    assert not a.executes and not b.executes
    await post("manage_gameobject", {"action": "delete", "target": "Example"})
    for path, expected in (
        ("Assets/Nest.cs", "Assets/Nest.cs/"),
        ("Assets/Nest.cs/", "Assets/Nest.cs/"),
        ("Assets/Foo.cs", "Assets/Foo.cs"),
    ):
        await post("manage_script", {"action": "delete", "name": "Foo", "path": path})
        sent = a.executes[-1]["params"]
        assert (sent["commands"][0]["params"] if batch else sent)["path"] == expected
    rejected = await post(
        "manage_script", {"action": "delete", "name": True, "path": "Assets/Nest.cs"}
    )
    assert not rejected["success"]
    await post("manage_script", {"action": "delete", "name": "ffi", "path": "Assets/\ufb03.cs"})
    sent = a.executes[-1]["params"]
    assert (sent["commands"][0]["params"] if batch else sent)["path"] == "Assets/\ufb03.cs/"
    assert len(a.executes) == 5 and not b.executes


@pytest.mark.asyncio
async def test_guarded_readiness_rejects_closed_socket_before_disconnect_cleanup(environment):
    from transport.local_project_context import project_root_digest

    hub, registry, a, b, client = environment
    target = {
        "unity_instance": "Same@" + A_HASH,
        "expected_project_root_sha256": project_root_digest(a.root),
    }
    await a.websocket.close()
    assert await registry.get_session_id_by_hash(A_HASH) == a.websocket.state.plugin_session_id
    ready = await client.post("/api/instances", json=target)
    assert ready.json()["target_ready"] is False
    refused = await client.post("/api/context-command", json=payload(a.root))
    assert refused.json()["data"]["dispatch"] == "not_dispatched"
    assert a.executes == b.executes == [] and not hub._pending

    replacement = await Peer(hub, a.root, A_HASH).register()
    ready = await client.post("/api/instances", json=target)
    assert ready.json()["target_ready"] is True
    assert replacement.executes == []
    result = await client.post("/api/context-command", json=payload(a.root))
    assert result.json()["success"] is True
    assert len(replacement.executes) == 1 and a.executes == b.executes == []


@pytest.mark.asyncio
async def test_guarded_inventory_observes_join_and_target_in_one_snapshot(environment, monkeypatch):
    from transport.local_project_context import project_root_digest

    hub, registry, a, b, client = environment
    await a.endpoint.on_disconnect(a.websocket, 1000)
    await b.endpoint.on_disconnect(b.websocket, 1000)
    joining, finish, observing = asyncio.Event(), asyncio.Event(), asyncio.Event()
    register = registry.register

    async def pause_registration(*args, **kwargs):
        joining.set()
        await finish.wait()
        return await register(*args, **kwargs)

    monkeypatch.setattr(registry, "register", pause_registration)
    joining_task = asyncio.create_task(Peer(hub, a.root, A_HASH).register())
    try:
        await asyncio.wait_for(joining.wait(), 5)
        lock = hub._lock
        acquire = lock.acquire

        async def observe_lock():
            if lock.locked():
                observing.set()
            return await acquire()

        monkeypatch.setattr(lock, "acquire", observe_lock)
        probe = {
            "unity_instance": A_HASH,
            "expected_project_root_sha256": project_root_digest(a.root),
        }
        request = asyncio.create_task(client.post("/api/instances", json=probe))
        await asyncio.wait_for(observing.wait(), 5)
    finally:
        finish.set()
        restored = await joining_task

    result = (await request).json()
    assert result["target_ready"] is True
    assert [row["session_id"] for row in result["instances"]] == [
        restored.websocket.state.plugin_session_id
    ]
    assert restored.executes == []


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "target,root_index,expected",
    [(None, 0, False), ("Same", 0, False), (A_HASH, 1, False), (B_HASH, 1, True)],
)
async def test_cli_readiness_observes_the_guarded_command_target(
    environment, monkeypatch, target, root_index, expected
):
    from pathlib import Path
    from click.testing import CliRunner
    from cli.main import cli
    from cli.utils import connection

    _, _, a, b, client = environment
    root = Path((a, b)[root_index].root)
    (root / "Assets").mkdir(parents=True)
    (root / "ProjectSettings").mkdir()
    (root / "ProjectSettings/ProjectVersion.txt").touch()
    loop = asyncio.get_running_loop()
    requests = []

    def respond(request):
        requests.append(request)
        forward = client.request(
            request.method,
            request.url.path,
            content=request.content,
            headers={"Content-Type": request.headers.get("Content-Type", "application/json")},
        )
        return asyncio.run_coroutine_threadsafe(forward, loop).result(timeout=5)

    client_type = httpx.AsyncClient
    monkeypatch.setattr(
        connection, "_http_client", lambda _: client_type(transport=httpx.MockTransport(respond))
    )
    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", "Same@" + A_HASH)
    args = ["--expect-project", str(root), "--format", "json"]
    if target:
        args += ["--instance", target]
    ready = await asyncio.to_thread(CliRunner().invoke, cli, [*args, "status", "--ready"])
    assert ready.exit_code == (0 if expected else 1), ready.output
    assert json.loads(ready.stdout)["target_ready"] is expected
    assert str(root) not in ready.output
    assert [request.url.path for request in requests] == ["/health", "/api/instances"]
    assert all(str(root) not in request.content.decode() for request in requests)
    assert a.executes == b.executes == []

    command = await asyncio.to_thread(CliRunner().invoke, cli, [*args, "raw", "owned_mutation"])
    assert (command.exit_code == 0) is expected, command.output
    assert a.executes == [] and len(b.executes) == int(expected)


@pytest.mark.asyncio
@pytest.mark.parametrize("target", [A_HASH, "Same@" + A_HASH])
async def test_guarded_same_name_projects_route_only_exact_expected_root(environment, target):
    # Given: two same-name peers on the same actual app endpoint.
    _, _, a, b, client = environment
    # When: a context-bound command selects A's full hash/root.
    result = await client.post("/api/context-command", json=payload(a.root, target))
    # Then: the actual hub sends exactly one frame to A and none to B.
    assert result.status_code == 200, result.text
    assert result.json()["success"] is True
    assert len(a.executes) == 1 and b.executes == []


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "target,root_source",
    [
        (B_HASH, "a"),
        ("c" * 16, "a"),
        ("Same", "a"),
        (A_HASH, "b"),
        ("Other@" + A_HASH, "a"),
        ("@" + A_HASH, "a"),
    ],
)
async def test_mismatch_has_no_native_frame_pending_reservation_or_epoch(
    environment, target, root_source
):
    # Given: an explicit target/root mismatch or unavailable exact target.
    hub, _, a, b, client = environment
    root = a.root if root_source == "a" else b.root
    before = {id(p): getattr(p.websocket.state, "plugin_command_epoch", 0) for p in (a, b)}
    # When: dispatch is attempted at the real guarded endpoint.
    result = await client.post("/api/context-command", json=payload(root, target))
    # Then: refusal describes only a logical operation with no prior dispatch.
    assert result.status_code == 200, result.text
    data = result.json()["data"]
    assert result.json()["success"] is False and data["dispatch"] == "not_dispatched"
    assert a.executes == b.executes == [] and hub._pending == {}
    assert before == {id(p): getattr(p.websocket.state, "plugin_command_epoch", 0) for p in (a, b)}
    assert a.root not in result.text and b.root not in result.text and TOKEN not in result.text


@pytest.mark.asyncio
async def test_explicit_override_b_is_verified_before_mutation(environment):
    # Given: both independent override values identify B.
    _, _, a, b, client = environment
    # When: using B's full target and expected root.
    result = await client.post("/api/context-command", json=payload(b.root, B_HASH))
    # Then: only B executes.
    assert result.status_code == 200, result.text
    assert result.json()["success"] is True
    assert a.executes == [] and len(b.executes) == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("root", ["other", "missing", "relative"])
async def test_live_local_selector_keeps_its_registered_project(environment, tmp_path, root):
    # A conflicting or unverifiable registration must not displace a known owner.
    hub, registry, a, b, client = environment
    path = {"other": tmp_path / "other/Same", "missing": None, "relative": "Same"}[root]
    contender = await Peer(hub, path, A_HASH).register()

    response = await client.post(
        "/api/command", json={"type": "owned_mutation", "unity_instance": "Same@" + A_HASH}
    )
    assert response.json()["success"] is True
    assert len(a.executes) == 1 and b.executes == contender.executes == []
    assert [frame["code"] for frame in contender.closes] == [4409]
    assert str(tmp_path) not in str(contender.closes)
    await contender.endpoint.on_disconnect(contender.websocket, 4409)
    assert await registry.get_session_id_by_hash(A_HASH) == a.websocket.state.plugin_session_id


@pytest.mark.asyncio
async def test_local_collision_preserves_queued_writes_and_independent_editor(
    environment, tmp_path
):
    from services.registry.operation_context import scheduler

    hub, _, a, b, client = environment
    entered, release = anyio.Event(), anyio.Event()

    async def hold_first():
        entered.set()
        await release.wait()

    async def modify(selector, name):
        response = await client.post(
            "/api/command",
            json={
                "type": "manage_gameobject",
                "unity_instance": selector,
                "params": {"action": "modify", "target": 42, "name": name},
            },
        )
        assert response.json()["success"] is True

    a.before_reply = hold_first
    with anyio.fail_after(watchdog_timeout()):
        async with anyio.create_task_group() as group:
            group.start_soon(modify, "Same@" + A_HASH, "first")
            try:
                await entered.wait()
                group.start_soon(modify, A_HASH, "second")
                while not scheduler().snapshot()["waiting"]:
                    await anyio.sleep(0)
                contender = await Peer(hub, tmp_path / "other/Same", A_HASH).register()
                await modify("Same@" + B_HASH, "independent")
                assert [p["params"]["name"] for p in b.executes] == ["independent"]
                assert [p["params"]["name"] for p in a.executes] == ["first"]
            finally:
                release.set()
    assert [p["params"]["name"] for p in a.executes] == ["first", "second"]
    assert contender.executes == [] and hub._pending == {}


@pytest.mark.asyncio
async def test_local_selector_compares_root_case_using_host_rules(environment):
    hub, registry, a, b, client = environment
    contender = await Peer(hub, a.root.swapcase(), A_HASH).register()
    response = await client.post(
        "/api/command", json={"type": "owned_mutation", "unity_instance": "Same@" + A_HASH}
    )
    expected, other = (contender, a) if os.name == "nt" else (a, contender)
    owner = await registry.get_session_id_by_hash(A_HASH)
    assert owner == expected.websocket.state.plugin_session_id
    assert response.json()["success"] is True
    assert len(expected.executes) == 1 and other.executes == b.executes == []


@pytest.mark.asyncio
async def test_local_reload_accepts_equivalent_root_and_new_name(environment):
    hub, registry, a, b, client = environment
    replacement = await Peer(hub, a.root + "/folder/..", A_HASH).register("Renamed")
    await a.endpoint.on_disconnect(a.websocket, 1000)

    response = await client.post(
        "/api/command", json={"type": "owned_mutation", "unity_instance": "Renamed@" + A_HASH}
    )
    owner = await registry.get_session_id_by_hash(A_HASH)
    assert owner == replacement.websocket.state.plugin_session_id
    assert response.json()["success"] is True
    assert len(replacement.executes) == 1 and a.executes == b.executes == []


@pytest.mark.asyncio
async def test_port_reuse_or_hash_collision_never_substitutes_new_project(environment, tmp_path):
    # Given: a replacement peer claims A's hash but reports another root.
    hub, _, a, b, client = environment
    await a.endpoint.on_disconnect(a.websocket, 1000)
    replacement = await Peer(hub, tmp_path / "other/Same", A_HASH).register()
    assert replacement.websocket.state.plugin_registered
    # When: a stale A context sends to the same server endpoint.
    result = await client.post("/api/context-command", json=payload(a.root))
    # Then: even exact-hash reuse cannot authorize the different project.
    assert result.status_code == 200, result.text
    assert result.json()["success"] is False
    assert result.json()["data"]["dispatch"] == "not_dispatched"
    assert a.executes == b.executes == replacement.executes == []


@pytest.mark.asyncio
async def test_replacement_between_capture_and_admission_is_not_retargeted(
    environment, monkeypatch
):
    # Given: a reconnect is gated exactly before the actual builtin send.
    hub, _, a, b, client = environment
    original = hub.send_command
    replacement = None

    async def replace_then_send(*args, **kwargs):
        nonlocal replacement
        replacement = await Peer(hub, a.root, A_HASH).register()
        return await original(*args, **kwargs)

    monkeypatch.setattr(hub, "send_command", replace_then_send)
    # When: expected root/hash still match, but the captured socket has changed.
    result = await client.post("/api/context-command", json=payload(a.root))
    # Then: there is no native send or reload jump to the new generation.
    assert result.status_code == 200, result.text
    assert result.json()["data"]["dispatch"] == "not_dispatched"
    assert a.executes == b.executes == replacement.executes == []


@pytest.mark.asyncio
async def test_custom_guard_uses_pinned_branch_before_all_resolver_readiness_work(
    environment, monkeypatch
):
    # Given: a real custom service dispatch with all ordinary selection paths forbidden.
    hub, _, a, b, client = environment
    from services.custom_tool_service import CustomToolService
    from models.models import ToolDefinitionModel

    service = CustomToolService.get_instance()
    service._project_tools[A_HASH] = {"owned_custom": ToolDefinitionModel(name="owned_custom")}

    async def forbidden(*args, **kwargs):
        raise AssertionError("Guarded dispatch entered resolver/recovery/readiness")

    for name in (
        "_resolve_session",
        "_ensure_live_connection",
        "_read_identity",
        "_readiness_probe",
    ):
        monkeypatch.setattr(hub, name, forbidden)
    # When: the actual local custom route executes through the common transport.
    result = await client.post(
        "/api/context-command",
        json=payload(a.root, command="execute_custom_tool", params={"tool_name": "owned_custom"}),
    )
    # Then: captured-session admission succeeds without those helpers.
    assert result.status_code == 200, result.text
    assert result.json()["success"] is True
    assert [p["name"] for p in a.executes] == ["owned_custom"] and b.executes == []


@pytest.mark.asyncio
async def test_custom_pending_then_refused_poll_retains_prior_dispatch_and_job(
    environment, monkeypatch
):
    # Given: actual custom polling has received a pending reply and pauses before its poll.
    hub, _, a, b, client = environment
    from services.custom_tool_service import CustomToolService
    from models.models import ToolDefinitionModel

    service = CustomToolService.get_instance()
    service._project_tools[A_HASH] = {
        "owned_custom": ToolDefinitionModel(
            name="owned_custom", requires_polling=True, max_poll_seconds=3
        )
    }
    a.reply = {
        "success": True,
        "_mcp_status": "pending",
        "_mcp_poll_interval": 0.1,
        "data": {"job_id": "owned-job-18"},
    }
    arrived, release = anyio.Event(), anyio.Event()
    original = service._send_custom
    calls = 0

    async def observed(*args, **kwargs):
        nonlocal calls
        calls += 1
        if calls == 2:
            arrived.set()
            await release.wait()
        return await original(*args, **kwargs)

    monkeypatch.setattr(service, "_send_custom", observed)
    responses = []

    async def request():
        responses.append(
            await client.post(
                "/api/context-command",
                json=payload(
                    a.root, command="execute_custom_tool", params={"tool_name": "owned_custom"}
                ),
            )
        )

    # When: replacing the connection before the poll reaches actual admission.
    with anyio.fail_after(watchdog_timeout()):
        async with anyio.create_task_group() as group:
            group.start_soon(request)
            try:
                await arrived.wait()
                replacement = await Peer(hub, a.root, A_HASH).register()
            finally:
                release.set()
    # Then: prior mutation evidence survives; the replacement receives no poll.
    response = responses[0]
    assert response.status_code == 200, response.text
    result = response.json()
    assert result["success"] is False and result["hint"] == "inspect_state_before_retry"
    assert result["data"]["reason"] == "outcome_unknown"
    assert result["data"]["job_id"] == "owned-job-18"
    assert result["data"].get("dispatch") != "not_dispatched"
    assert result["data"]["command_id"] == a.executes[0]["id"]
    assert len(a.executes) == 1 and replacement.executes == b.executes == [] and calls == 2
    assert hub._pending == {}


@pytest.mark.asyncio
async def test_valid_pending_reply_is_not_retroactively_invalidated(environment, monkeypatch):
    # Given: a legitimate native pending receipt from the captured generation.
    hub, _, a, _, client = environment
    expected = {"success": True, "data": {"status": "pending", "job_id": "retained-native-job"}}
    a.reply = expected
    # When: completing the admitted RPC without a later local guard refusal.
    response = await client.post("/api/context-command", json=payload(a.root))
    # Then: its pending data is preserved without claiming operation completion.
    assert response.status_code == 200, response.text
    assert response.json() == expected


@pytest.mark.asyncio
async def test_guard_context_cleanup_allows_next_unscoped_command(environment):
    # Given: a refused guarded request in the same server process.
    _, _, a, b, client = environment
    refused = await client.post("/api/context-command", json=payload(a.root, B_HASH))
    assert refused.status_code == 200, refused.text
    assert refused.json()["success"] is False
    # When: a subsequent legacy command explicitly targets B without a context.
    response = await client.post(
        "/api/command", json={"type": "owned_mutation", "params": {}, "unity_instance": B_HASH}
    )
    # Then: no stale guard/marker leaks across requests.
    assert response.status_code == 200, response.text
    assert response.json()["success"] is True
    assert a.executes == [] and len(b.executes) == 1


@pytest.mark.asyncio
async def test_cancelled_pre_admission_request_does_not_leak_guard_or_send(
    environment, monkeypatch
):
    # Given: a real request is event-gated before its first admission.
    hub, _, a, b, client = environment
    arrived, release = anyio.Event(), anyio.Event()
    original = hub.send_command

    async def paused(*args, **kwargs):
        arrived.set()
        await release.wait()
        return await original(*args, **kwargs)

    async def request():
        await client.post("/api/context-command", json=payload(a.root))

    monkeypatch.setattr(hub, "send_command", paused)
    # When: cancelling the caller while it owns that gated request.
    with anyio.fail_after(watchdog_timeout()):
        async with anyio.create_task_group() as group:
            group.start_soon(request)
            try:
                await arrived.wait()
                group.cancel_scope.cancel()
            finally:
                release.set()
    monkeypatch.setattr(hub, "send_command", original)
    # Then: no mutation was sent; a later unscoped request retains old behavior.
    assert a.executes == b.executes == [] and hub._pending == {}
    result = await client.post(
        "/api/command", json={"type": "owned_mutation", "params": {}, "unity_instance": B_HASH}
    )
    assert result.json()["success"] is True
    assert len(b.executes) == 1 and a.executes == []


@pytest.mark.asyncio
async def test_missing_registered_root_is_unverifiable_not_hash_only_success(environment):
    # Given: the current same-hash registration has no native root metadata.
    hub, _, a, b, client = environment
    await a.endpoint.on_disconnect(a.websocket, 1000)
    replacement = await Peer(hub, None, A_HASH).register()
    assert replacement.websocket.state.plugin_registered
    # When: an otherwise exact full target requests A's expected root.
    response = await client.post("/api/context-command", json=payload(a.root))
    # Then: unavailable identity refuses before reservation/send instead of guessing.
    assert response.status_code == 200, response.text
    assert response.json()["success"] is False
    assert response.json()["data"]["reason"] == "project_context_unavailable"
    assert response.json()["data"]["dispatch"] == "not_dispatched"
    assert a.executes == b.executes == replacement.executes == [] and hub._pending == {}


@pytest.mark.asyncio
@pytest.mark.parametrize("after_dispatch", [False, True])
async def test_total_deadline_retains_actual_execution_evidence(
    environment, monkeypatch, after_dispatch
):
    # Given: the actual request scope can expire at an exact observed phase.
    hub, _, a, b, client = environment
    from transport.plugin_hub import http_request_budget

    reached, cancelled = [], []

    async def expire_scope():
        reached.append(True)
        http_request_budget.get().scope.reschedule(asyncio.get_running_loop().time())
        try:
            await anyio.Event().wait()
        finally:
            cancelled.append(True)

    if after_dispatch:
        a.before_reply = expire_scope
    else:

        async def before_admission(*args, **kwargs):
            await expire_scope()

        monkeypatch.setattr(hub, "send_command", before_admission)
    # When: the owned deadline expires before admission or after a real execute frame.
    with anyio.fail_after(watchdog_timeout()):
        response = await client.post("/api/context-command", json=payload(a.root))
    # Then: only prior execution permits outcome_unknown; all owned work is drained.
    assert response.status_code == 200, response.text
    result = response.json()
    assert result["success"] is False and reached == cancelled == [True]
    assert len(a.executes) == int(after_dispatch) and b.executes == [] and hub._pending == {}
    if after_dispatch:
        assert result["data"]["reason"] == "outcome_unknown"
        assert result["hint"] == "inspect_state_before_retry"
        assert result["data"]["command_id"] == a.executes[0]["id"]
    else:
        assert result["data"]["reason"] == "command_deadline_exceeded"
        assert result["data"].get("command_id") is None


@pytest.mark.asyncio
@pytest.mark.parametrize("override_expected", [False, True])
async def test_actual_click_to_asgi_verifies_override_before_native_wire(
    environment, monkeypatch, override_expected
):
    # Given: real CLI files identify A; same-name peer B shares this server endpoint.
    _, _, a, b, client = environment
    from pathlib import Path
    from click.testing import CliRunner
    from cli.main import cli
    from cli.utils import config as cli_config, connection

    for name in ("HOST", "HTTP_PORT", "TIMEOUT", "FORMAT", "INSTANCE"):
        monkeypatch.delenv("UNITY_MCP_" + name, raising=False)
    for peer in (a, b):
        path = Path(peer.root)
        (path / "Assets").mkdir(parents=True)
        (path / "ProjectSettings").mkdir()
        (path / "ProjectSettings/ProjectVersion.txt").write_text("6000.0", encoding="utf-8")
    (Path(a.root) / ".unity-mcp.json").write_text(
        json.dumps({"schema_version": "unity-mcp/cli-context@1", "instance": A_HASH}),
        encoding="utf-8",
    )
    monkeypatch.chdir(a.root)
    monkeypatch.setattr(cli_config, "_config", None)
    monkeypatch.setattr(connection, "_auth_headers", lambda config: {"X-Unity-MCP-Token": TOKEN})
    concrete_client = httpx.AsyncClient

    async def forward(request):
        response = await client.post(
            request.url.path, content=request.content, headers=request.headers
        )
        return httpx.Response(
            response.status_code,
            content=response.content,
            headers=response.headers,
            request=request,
        )

    def relay(request):
        return anyio.from_thread.run(forward, request)

    monkeypatch.setattr(
        connection.httpx,
        "AsyncClient",
        lambda **kw: concrete_client(transport=httpx.MockTransport(relay), **kw),
    )
    args = ["--instance", B_HASH, "--format", "json"]
    if override_expected:
        args += ["--expect-project", b.root]
    args += ["raw", "owned_mutation", "{}"]
    # When: actual Click executes through real connection decoding and the actual ASGI route/hub.
    result = await anyio.to_thread.run_sync(lambda: CliRunner().invoke(cli, args))
    # Then: an override needs both B's target and expected root before any B frame.
    assert a.executes == []
    if override_expected:
        assert result.exit_code == 0, result.output
        assert json.loads(result.stdout)["success"] is True and len(b.executes) == 1
    else:
        assert result.exit_code == 1, (result.output, len(b.executes))
        assert json.loads(result.stdout)["data"]["dispatch"] == "not_dispatched"
        assert b.executes == []


@pytest.mark.asyncio
@pytest.mark.parametrize("prior_dispatch", [False, True])
@pytest.mark.parametrize("change", ["replacement", "catalog"])
async def test_registered_catalog_refusal_preserves_actual_dispatch_evidence(
    environment, monkeypatch, prior_dispatch, change
):
    # Given: the real register_tools path publishes a generation-bound catalog.
    hub, _, a, b, client = environment
    from services.custom_tool_service import CustomToolService, _CatalogAdmission

    service = CustomToolService.get_instance()
    monkeypatch.setattr(hub, "_mcp", service._mcp)
    rows = [{"name": "owned_custom", "requires_polling": True, "max_poll_seconds": 3}]

    async def publish(peer, descriptors):
        await peer.endpoint.on_receive(
            peer.websocket, {"type": "register_tools", "tools": descriptors}
        )

    await publish(a, rows)
    assert A_HASH not in service._project_tools
    catalog = service._definition_catalog(A_HASH, "owned_custom", None)
    assert catalog is not None and catalog.generation == a.websocket.state.plugin_session_id
    a.reply = {
        "success": True,
        "_mcp_status": "pending",
        "_mcp_poll_interval": 0.1,
        "data": {"job_id": "registered-job-18"},
    }
    original = service._send_custom
    replacement = None
    calls = 0

    async def changed(guard, *args, **kwargs):
        nonlocal calls, replacement
        calls += 1
        assert isinstance(guard, _CatalogAdmission) and guard.catalog is catalog
        if calls == (2 if prior_dispatch else 1):
            if change == "replacement":
                replacement = await Peer(hub, a.root, A_HASH).register()
                await publish(replacement, rows)
            else:
                await publish(a, [{**rows[0], "description": "new registered revision"}])
            assert not guard.current()
        return await original(guard, *args, **kwargs)

    monkeypatch.setattr(service, "_send_custom", changed)
    # When: a real catalog refuses either the first send or a later job poll.
    with anyio.fail_after(watchdog_timeout()):
        response = await client.post(
            "/api/context-command",
            json=payload(
                a.root, command="execute_custom_tool", params={"tool_name": "owned_custom"}
            ),
        )
    # Then: only an earlier native send makes the logical outcome uncertain.
    assert response.status_code == 200, response.text
    result = response.json()
    assert result["success"] is False and result["hint"] == "inspect_state_before_retry"
    data = result["data"]
    if prior_dispatch:
        assert data["reason"] == "outcome_unknown"
        assert data["cause"] == "custom_tool_catalog_changed"
        assert data["job_id"] == "registered-job-18"
        assert data["command_id"] == a.executes[0]["id"]
        assert data["session_id"] == a.websocket.state.plugin_session_id
        assert data.get("dispatched") is not False and data.get("dispatch") != "not_dispatched"
    else:
        assert data == {"reason": "custom_tool_catalog_changed", "dispatched": False}
    assert len(a.executes) == int(prior_dispatch) and calls == (2 if prior_dispatch else 1)
    assert b.executes == [] and (replacement is None or replacement.executes == [])
    assert hub._pending == {}
    # The route-local context is reset even after a terminal catalog refusal.
    later = await client.post(
        "/api/command", json={"type": "owned_query", "params": {}, "unity_instance": B_HASH}
    )
    assert later.json()["success"] is True and len(b.executes) == 1


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "receipt",
    [
        {"success": True, "data": {"status": "pending", "job_id": "registered-pending"}},
        {"success": True, "data": {"status": "completed", "owned_result": 18}},
        {
            "success": False,
            "error": "Owned native domain failure",
            "hint": "inspect_state_before_retry",
            "data": {"reason": "custom_tool_catalog_changed", "dispatched": True},
        },
    ],
)
async def test_registered_catalog_native_results_remain_unchanged(
    environment, monkeypatch, receipt
):
    # Given: a real registered tool and a legitimate native response from its admitted generation.
    hub, _, a, b, client = environment
    from services.custom_tool_service import CustomToolService

    service = CustomToolService.get_instance()
    monkeypatch.setattr(hub, "_mcp", service._mcp)
    await a.endpoint.on_receive(
        a.websocket, {"type": "register_tools", "tools": [{"name": "owned_custom"}]}
    )
    assert service._definition_catalog(A_HASH, "owned_custom", None) is not None
    a.reply = receipt
    # When: the registered tool returns without a terminal local catalog refusal.
    response = await client.post(
        "/api/context-command",
        json=payload(a.root, command="execute_custom_tool", params={"tool_name": "owned_custom"}),
    )
    # Then: the project fence does not rewrite pending, completed, or domain outcomes.
    assert response.status_code == 200, response.text
    unguarded = await client.post(
        "/api/command",
        json={
            "type": "execute_custom_tool",
            "params": {"tool_name": "owned_custom"},
            "unity_instance": A_HASH,
        },
    )
    assert unguarded.status_code == 200, unguarded.text
    assert response.json() == unguarded.json()
    assert all(response.json()[key] == value for key, value in receipt.items())
    assert len(a.executes) == 2 and b.executes == [] and hub._pending == {}


@pytest.mark.asyncio
@pytest.mark.parametrize("guarded", [False, True])
async def test_outer_test_start_deadline_retains_only_dispatched_job(
    environment, monkeypatch, guarded
):
    from transport.plugin_hub import PluginHub

    _, _, peer, other, client = environment
    sent = []

    async def stalled(_session, command, params, *, _budget=None):
        if command == "get_compile_job":
            return {
                "success": True,
                "source_freshness": {"test_job_identity": True, "session_id": "owned"},
            }
        assert command == "run_tests"
        sent.append(params["mode"]["job_id"])
        _budget.dispatched = True
        _budget.phase = "result"
        await asyncio.Event().wait()

    monkeypatch.setattr(PluginHub, "send_command", stalled)
    monkeypatch.setattr(PluginHub, "_command_timeouts", staticmethod(lambda *_: (0.25, 0.25)))
    body = payload(
        peer.root, command="run_tests", params={"mode": "EditMode", "source_token": "a" * 64}
    )
    if not guarded:
        body.pop("expected_project")
    reply = await client.post("/api/context-command" if guarded else "/api/command", json=body)
    data = reply.json()["data"]
    assert reply.status_code == 200 and data["reason"] == "outcome_unknown"
    assert len(sent) == 1 and data["job_id"] == sent[0] == data["next_read"]["job_id"]
    assert data["unity_instance"] == A_HASH and not other.executes


@pytest.mark.asyncio
@pytest.mark.parametrize("outcome", ["cancel", "deadline", "send", "peer_refusal"])
async def test_queued_verification_uses_final_dispatch_evidence(environment, outcome):
    from threading import Event

    from services.registry.operation_context import scheduler
    from transport.native_arbitration import (
        VerifiedNotDispatched,
        start_cancelled,
        wait_for_dispatch,
    )
    from transport.unity_transport import send_with_unity_instance

    hub, _, a, _, _ = environment
    entered, release = asyncio.Event(), asyncio.Event()
    stop = Event()

    async def hold_first():
        entered.set()
        await release.wait()

    a.before_reply = hold_first
    owner = asyncio.create_task(
        hub.send_command_for_instance(A_HASH, "manage_scene", {"action": "save"})
    )
    waiter = None
    try:
        async with asyncio.timeout(watchdog_timeout(10)):
            await entered.wait()
            a.before_reply = None
            token = start_cancelled.set(stop)
            try:
                waiter = asyncio.create_task(
                    wait_for_dispatch(
                        send_with_unity_instance(
                            None, A_HASH, "run_tests", {"mode": "EditMode"}, retry_on_reload=False
                        ),
                        2 if outcome == "deadline" else watchdog_timeout(10),
                        command="run_tests",
                        starting=True,
                        on_refusal=None,
                    )
                )
            finally:
                start_cancelled.reset(token)
            while not scheduler().snapshot()["waiting"]:
                if waiter.done():
                    pytest.fail(f"Did not wait for admission: {await waiter}")
                await asyncio.sleep(0.005)
            if outcome == "cancel":
                stop.set()
            if outcome == "peer_refusal":
                a.reply = {
                    "success": False,
                    "error": "deadline",
                    "data": {"dispatch": "not_dispatched"},
                }
            if outcome != "deadline":
                release.set()
            response = await waiter
            unsent = outcome in {"cancel", "deadline"}
            assert isinstance(response, VerifiedNotDispatched) is unsent, response
            assert [request["name"] for request in a.executes] == (
                ["manage_scene"] if unsent else ["manage_scene", "run_tests"]
            )
    finally:
        release.set()
        await owner
        if waiter is not None and not waiter.done():
            waiter.cancel()
            await asyncio.gather(waiter, return_exceptions=True)

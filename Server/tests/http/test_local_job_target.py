"""A job address must survive replacement by a project named after the original hash."""

import pytest

from models.unity_response import JOB_COMMANDS
from tests.test_http_command_outcome import command_hub  # noqa: F401
from tests.http.test_local_project_context import (
    A_HASH,
    B_HASH,
    Peer,
    environment,  # noqa: F401
    hub_environment,  # noqa: F401
)

JOB = "c" * 32
ASSET_TOOLS = ("generate_image", "generate_audio", "generate_model", "import_model")
SCENE_TOOLS = ("manage_scene", "scene_validate")
STARTS = [
    ("manage_recording", {"action": "start", "job_id": JOB}),
    ("manage_recording", {"action": "start", "jobId": JOB}),
    ("manage_editor", {"action": "play", "wait_until": "first_frame", "job_id": JOB}),
    ("manage_project_auditor", {"action": "start", "audit_id": JOB}),
    ("manage_play_scenario", {"action": "run", "name": "fixture", "job_id": JOB}),
    ("manage_play_scenario", {"action": "suite_run", "name": "fixture", "suite_id": JOB}),
    *(
        ("manage_build", {"action": action, "build_id": JOB})
        for action in ("build", "batch", "build_from_plan")
    ),
    *(
        ("manage_packages", {"action": action, key: JOB})
        for action in ("list_packages", "search_packages")
        for key in ("query_id", "queryId")
    ),
    *(
        ("manage_packages", {"action": action, key: JOB})
        for action in ("add_package", "remove_package", "embed_package", "resolve_packages")
        for key in ("mutation_id", "mutationId")
    ),
]
FOLLOW_UPS = [
    ("get_test_job", {"job_id": JOB}),
    ("cancel_test_job", {"job_id": JOB}),
    ("export_test_job", {"job_id": JOB}),
    ("get_compile_job", {"compile_id": JOB}),
    ("get_compile_job", {"compile_id": JOB, "observe_source": True}),
    ("manage_build", {"action": "cancel", "job_id": JOB}),
    ("manage_build", {"action": "status", "jobId": JOB}),
    ("manage_packages", {"action": "status", "jobId": JOB}),
    ("manage_editor", {"action": "get_play_mode_job", "job_id": JOB}),
    ("manage_editor", {"action": "cancel_play_mode_job", "job_id": JOB}),
    ("manage_navigation", {"action": "bake_status", "job_id": JOB}),
    ("manage_navigation", {"action": "cancel_bake", "job_id": JOB}),
    ("manage_project_auditor", {"action": "issues", "audit_id": JOB}),
    ("manage_project_auditor", {"action": "status", "audit_id": JOB}),
    ("manage_play_scenario", {"action": "status", "job_id": JOB}),
    ("manage_play_scenario", {"action": "cancel", "job_id": JOB}),
    ("manage_play_scenario", {"action": "suite_status", "job_id": JOB}),
    ("manage_play_scenario", {"action": "suite_cancel", "suite_id": JOB}),
    ("manage_recording", {"action": "status", "job_id": JOB}),
    ("manage_recording", {"action": "stop", "job_id": JOB}),
    ("manage_scenario_recording", {"action": "status", "recordingId": JOB}),
    ("manage_scenario_recording", {"action": "cancel", "recording_id": JOB}),
    ("manage_scenario_recording", {"action": "stop", "recording_id": JOB}),
    ("manage_scenario_recording", {"action": "checkpoint", "recording_id": JOB}),
]


@pytest.mark.asyncio
@pytest.mark.parametrize("command", ["run_tests", "batch_execute", "batch_apply_preview"])
async def test_disconnected_job_does_not_select_a_project_named_like_its_hash(
    environment, monkeypatch, command
):
    from tests.http.test_cli_test_target import request_and_reply, start_result

    hub, _, a, b, server = environment
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", A_HASH)
    params, a.reply = request_and_reply(
        command, {"success": False, "error": "Failed to start test job: lost"}
    )
    response = await server.post("/api/command", json={"type": command, "params": params})
    data = start_result(command, response.json())["data"]
    target = data["unity_instance"]
    read = dict(data["next_read"])
    follow_up = {"type": read.pop("tool"), "params": read, "unity_instance": target}
    assert target == A_HASH and read["job_id"] == data["job_id"]

    await a.endpoint.on_disconnect(a.websocket, 1000)
    await b.endpoint.on_disconnect(b.websocket, 1000)
    neighbor = await Peer(hub, b.root, B_HASH).register(project_name=A_HASH)
    refused = await server.post("/api/command", json=follow_up)
    assert refused.status_code == 404 and refused.json()["data"]["dispatch"] == "not_dispatched"
    assert not neighbor.executes

    # The same read reaches only the reconnected original, even with mixed-case hex.
    restored = await Peer(hub, a.root, A_HASH).register()
    restored.reply = {"success": True, "data": {"job_id": read["job_id"], "status": "running"}}
    for address in (target, target.upper(), "Same@" + target.upper()):
        retry = await server.post("/api/command", json={**follow_up, "unity_instance": address})
        assert retry.json()["success"] is True
    assert [frame["name"] for frame in restored.executes] == ["get_test_job"] * 3
    assert not neighbor.executes


@pytest.mark.asyncio
@pytest.mark.parametrize("command", ["run_tests", "batch_execute", "batch_apply_preview"])
async def test_a_missing_project_cannot_start_a_job_on_its_namesake(environment, command):
    from tests.http.test_cli_test_target import request_and_reply

    hub, _, a, b, server = environment
    await a.endpoint.on_disconnect(a.websocket, 1000)
    await b.endpoint.on_disconnect(b.websocket, 1000)
    neighbor = await Peer(hub, b.root, B_HASH).register(project_name=A_HASH)
    params, neighbor.reply = request_and_reply(
        command, {"success": False, "error": "Failed to start test job: lost"}
    )
    body = {"type": command, "params": params, "unity_instance": A_HASH}
    refused = await server.post("/api/command", json=body)
    assert refused.status_code == 404 and refused.json()["data"]["dispatch"] == "not_dispatched"
    assert not neighbor.executes
    restored = await Peer(hub, a.root, A_HASH).register()
    await server.post("/api/command", json=body)
    assert [frame["name"] for frame in restored.executes] == [command] and not neighbor.executes


@pytest.mark.asyncio
async def test_hash_names_remain_selectable_except_for_addressed_jobs(environment):
    hub, _, a, b, server = environment
    await a.endpoint.on_disconnect(a.websocket, 1000)
    await b.endpoint.on_disconnect(b.websocket, 1000)
    neighbor = await Peer(hub, b.root, B_HASH).register(project_name=A_HASH)
    assert {name for name, _ in FOLLOW_UPS if name.startswith("manage_")} == JOB_COMMANDS

    async def send(command, params):
        return await server.post(
            "/api/command", json={"type": command, "params": params, "unity_instance": A_HASH}
        )

    for command, params in [*FOLLOW_UPS, ("refresh_unity", {"compile": "Request"})]:
        for operation in (command, "batch_execute", "batch_apply_preview"):
            body = (
                params
                if operation == command
                else {"commands": [{"tool": command, "params": params}]}
            )
            if operation == "batch_apply_preview":
                body["preview"] = {"token": "fixture"}
            refused = await send(operation, body)
            assert refused.status_code == 404, (command, operation, refused.text)
            assert refused.json()["data"]["dispatch"] == "not_dispatched"
    assert not neighbor.executes
    for command, params in [
        ("owned_mutation", {}),
        ("refresh_unity", {"compile": "none"}),
        ("manage_build", {"action": "status"}),
        ("manage_packages", {"action": "list_packages"}),
        ("get_compile_job", {"observe_source": True}),
    ]:
        assert (await send(command, params)).status_code == 200
        assert neighbor.executes[-1]["name"] == command
    assert len(neighbor.executes) == 5


@pytest.mark.asyncio
@pytest.mark.parametrize("owner", [A_HASH, A_HASH[:8]])
async def test_generation_and_scene_recovery_keep_their_owner_across_batch_forms(
    environment, owner
):
    from tests.test_batch_settlement import batch

    hub, _, a, b, server = environment
    await a.endpoint.on_disconnect(a.websocket, 1000)
    await b.endpoint.on_disconnect(b.websocket, 1000)
    neighbor = await Peer(hub, b.root, B_HASH).register(project_name=owner)

    async def send(command, params):
        return await server.post(
            "/api/command", json={"type": command, "params": params, "unity_instance": owner}
        )

    for tool, params in [
        ("manage_scene", {"action": "validate"}),
        ("scene_validate", {"action": "validate", "continuation": None}),
        ("generate_model", {"action": "list_models"}),
    ]:
        assert (await send(tool, params)).status_code == 200
        assert neighbor.executes[-1]["name"] == tool
    assert len(neighbor.executes) == 3

    requests = []
    for tool, params in [
        *(
            (tool, {"action": action, key: JOB})
            for tool in ASSET_TOOLS
            for action in ("status", "cancel")
            for key in ("jobId", "job_id")
        ),
        *((tool, {"action": "validate", "continuation": JOB}) for tool in SCENE_TOOLS),
    ]:
        requests.append((tool, params))
        for operation in ("batch_execute", "batch_apply_preview"):
            members = [
                {"tool": "manage_scene", "params": {"action": "get_active"}},
                {"tool": tool, "params": params},
            ]
            if operation == "batch_apply_preview":
                members.reverse()
            body = {"commands": members}
            if operation == "batch_apply_preview":
                body["preview"] = {"token": "fixture"}
            requests.append((operation, body))

    for command, params in requests:
        refused = await send(command, params)
        assert refused.status_code == 404, (command, params, refused.text)
        assert refused.json()["data"]["dispatch"] == "not_dispatched"
    assert len(neighbor.executes) == 3

    restored = await Peer(hub, a.root, owner).register()
    for command, params in requests:
        if "commands" in params:
            restored.reply = batch(params["commands"], {}, {})
        else:
            restored.reply = {"success": True, "data": {"observed": True}}
        result = await send(command, params)
        assert result.status_code == 200 and result.json()["success"], result.text
        assert restored.executes[-1]["name"] == command
    assert len(restored.executes) == len(requests)
    assert len(neighbor.executes) == 3


@pytest.mark.asyncio
@pytest.mark.parametrize("owner", ["deadbeef", "00006401"])
async def test_http_mcp_legacy_job_hash_cannot_select_a_longer_prefix(command_hub, owner):
    from fastmcp import Client
    from fastmcp.exceptions import ToolError
    from tests.http.test_http_request_deadline import request_server
    from tests.test_compile_job_contracts import native_job
    from transport.models import CommandResultMessage

    async def reply(message):
        command_hub.sent.append(message)
        await command_hub.endpoint._handle_command_result(
            command_hub.websocket,
            CommandResultMessage(
                id=message["id"], result={"success": True, "data": native_job(JOB, "success")}
            ),
        )

    command_hub.websocket.send_json = reply
    args = {"unity_instance": owner, "compile_id": JOB}
    await command_hub.registry.register("session", owner, owner + "cccccccc", "6000")
    async with Client(request_server(), mode="legacy") as client:
        with pytest.raises(ToolError, match="No running Unity instance"):
            await client.call_tool("get_compile_job", args)
        assert not command_hub.sent
        await command_hub.registry.register("session", "Original", owner, "6000")
        result = await client.call_tool("get_compile_job", args)
        assert result.structured_content["data"]["outcome"] == "success"
        assert [frame["name"] for frame in command_hub.sent] == ["get_compile_job"]


@pytest.mark.asyncio
@pytest.mark.parametrize("owner", [A_HASH, A_HASH[:8]])
async def test_identical_job_start_never_retargets_a_literal_name(environment, owner):
    hub, _, a, b, server = environment
    if owner != A_HASH:
        await a.endpoint.on_disconnect(a.websocket, 1000)
        a = await Peer(hub, a.root, owner).register()
    await b.endpoint.on_disconnect(b.websocket, 1000)
    neighbor = await Peer(hub, b.root, B_HASH).register(project_name=owner)

    async def issue(selected):
        for tool, params in STARTS:
            members = [
                {"tool": "manage_scene", "params": {"action": "get_active"}},
                {"tool": tool, "params": params},
            ]
            for command, payload in (
                (tool, params),
                ("batch_execute", {"commands": members}),
                ("batch_apply_preview", {"commands": members, "preview": {"token": "fixture"}}),
            ):
                response = await server.post(
                    "/api/command",
                    json={"type": command, "params": payload, "unity_instance": owner},
                )
                if selected:
                    assert selected.executes[-1]["name"] == command, response.text
                else:
                    assert (
                        response.status_code == 404
                        and response.json()["data"]["dispatch"] == "not_dispatched"
                    ), (tool, params, response.text)
                assert not neighbor.executes
        if selected:
            assert len(selected.executes) == len(STARTS) * 3

    await issue(a)
    await a.endpoint.on_disconnect(a.websocket, 1000)
    await issue(None)
    restored = await Peer(hub, a.root, owner).register()
    await issue(restored)

"""Recording schema, routing and failure contracts, with no live Unity or socket server."""

import importlib
from unittest.mock import AsyncMock
from uuid import UUID

import anyio
import pytest
from fastmcp import Client, FastMCP

from services.registry import get_registered_tools


@pytest.mark.asyncio
@pytest.mark.parametrize("accepted", [False, True])
async def test_wait_only_observes_an_accepted_recording_start(monkeypatch, accepted):
    import services.job_completion as completion
    from services.tools import manage_recording as recording
    from services.tools import wait_for_operation as waiting

    job_id = "a" * 32
    receipt = {"success": accepted, "data": {"job_id": job_id, "status": "recording"}}
    if not accepted:
        receipt["error"] = "A recording is already active."
    target = waiting.ObservationTarget("Project@recording", None, "generation", None)
    start = AsyncMock(return_value=receipt)
    poll = AsyncMock(
        return_value={"success": True, "data": {"job_id": job_id, "status": "completed"}}
    )
    monkeypatch.setattr(
        recording, "get_unity_instance_from_context", AsyncMock(return_value=target.instance)
    )
    monkeypatch.setattr(recording, "send_with_unity_instance", start)
    monkeypatch.setattr(completion, "capture_target", AsyncMock(return_value=target))
    monkeypatch.setattr(completion, "authorize_remote_operation", AsyncMock())
    monkeypatch.setattr(waiting, "capture_target", AsyncMock(return_value=target))
    monkeypatch.setattr(waiting, "fetch_status", poll)

    result = await recording.manage_recording(None, "start", job_id=job_id, wait_timeout=5)

    start.assert_awaited_once()
    if accepted:
        poll.assert_awaited_once_with(target, "recording", job_id)
        assert result["data"]["completion"]["complete"] is True
    else:
        poll.assert_not_awaited()
        assert result == receipt


@pytest.mark.parametrize("mode", ["2026-07-28", "legacy"])
def test_recording_registered_schema_and_routed_jobs(monkeypatch, mode):
    module = importlib.import_module("services.tools.manage_recording")
    calls = []
    responses = [
        {
            "success": True,
            "data": {"job_id": "fixture", "status": "recording", "frames_recorded": 0},
        },
        {
            "success": True,
            "data": {
                "job_id": "fixture",
                "status": "completed",
                "frames_recorded": 2,
                "output_path": "E:/Project/Captures/Recordings/fixture.mp4",
                "variable_frame_rate": True,
            },
        },
        {"success": False, "error": "Unknown recording job", "data": {"diagnostic": "preserved"}},
        {"success": True, "data": {"supported": False, "reason": "Linux unsupported"}},
    ]

    async def instance(ctx):
        return "Project@recording-fixture"

    async def send(sender, unity_instance, command, params):
        calls.append((unity_instance, command, params))
        if params["action"] == "start":
            responses[0]["data"]["job_id"] = params["job_id"]
        return responses[len(calls) - 1]

    monkeypatch.setattr(module, "get_unity_instance_from_context", instance)
    monkeypatch.setattr(module, "send_with_unity_instance", send)
    metadata = next(tool for tool in get_registered_tools() if tool["name"] == "manage_recording")
    server = FastMCP("recording-contract")
    server.tool(name="manage_recording", **metadata["kwargs"])(module.manage_recording)

    async def exercise():
        async with Client(server, mode=mode) as client:
            tool = next(
                item for item in await client.list_tools() if item.name == "manage_recording"
            )
            properties = tool.input_schema["properties"]
            assert properties["action"]["enum"] == ["capabilities", "start", "status", "stop"]
            assert properties["fps"]["minimum"] == 1
            assert properties["fps"]["maximum"] == 60
            assert properties["duration_seconds"]["maximum"] == 3600
            assert properties["width"]["maximum"] == 4096
            assert "job_id" in properties
            payloads = [
                {
                    "action": "start",
                    "capture_source": "scene_view",
                    "duration_seconds": 3600,
                    "width": 3840,
                    "height": 2160,
                    "fps": 60,
                    "file_name": "fixture.mp4",
                    "output_folder": "Captures/Recordings/Fixture",
                },
                {"action": "status", "job_id": "fixture"},
                {"action": "stop", "job_id": "missing"},
                {"action": "capabilities"},
            ]
            for index, payload in enumerate(payloads):
                result = await client.call_tool("manage_recording", payload)
                assert result.data == responses[index]
                if payload["action"] == "start":
                    generated = calls[index][2]["job_id"]
                    assert UUID(hex=generated).hex == generated
                    payload = {**payload, "job_id": generated}
                assert calls[index] == ("Project@recording-fixture", "manage_recording", payload)
            assert len(calls) == 4  # start returns immediately and does not transparently poll.

    anyio.run(exercise)


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["2026-07-28", "legacy"])
@pytest.mark.parametrize("supplied", [None, "b" * 32])
async def test_lost_start_reply_preserves_the_submitted_recording_id(monkeypatch, mode, supplied):
    module = importlib.import_module("services.tools.manage_recording")
    send = AsyncMock(
        return_value={"success": False, "data": {"reason": "outcome_unknown", "cause": "timeout"}}
    )
    monkeypatch.setattr(
        module, "get_unity_instance_from_context", AsyncMock(return_value="Project@recording")
    )
    monkeypatch.setattr(module, "send_with_unity_instance", send)
    app = FastMCP("recover-recording")
    app.tool(module.manage_recording)
    async with Client(app, mode=mode) as client:
        request = {"action": "start", **({"job_id": supplied} if supplied else {})}
        lost = await client.call_tool("manage_recording", request)
        job_id = lost.data["data"]["job_id"]
        assert UUID(hex=job_id).hex == job_id == send.await_args.args[-1]["job_id"]
        assert supplied is None or supplied == job_id
        assert lost.data["success"] is False
        assert lost.data["data"]["cause"] == "timeout"
        send.assert_awaited_once()
        for status, action in (("recording", "status"), ("completed", "start")):
            send.return_value = {"success": True, "data": {"job_id": job_id, "status": status}}
            observed = await client.call_tool(
                "manage_recording", {"action": action, "job_id": job_id}
            )
            assert send.await_args.args[-1]["job_id"] == job_id
            assert observed.data == send.return_value


def test_recording_rejects_invalid_request_before_transport(monkeypatch):
    module = importlib.import_module("services.tools.manage_recording")
    calls = []

    async def instance(ctx):
        return "Project@recording-fixture"

    async def send(*args, **kwargs):
        calls.append(args)
        return {"success": True}

    monkeypatch.setattr(module, "get_unity_instance_from_context", instance)
    monkeypatch.setattr(module, "send_with_unity_instance", send)
    server = FastMCP("recording-validation")
    server.tool(name="manage_recording")(module.manage_recording)

    async def exercise():
        async with Client(server) as client:
            schema_invalid = (
                [
                    {"action": "start", "duration_seconds": value}
                    for value in (0, 3601, "2", True, float("nan"), float("inf"))
                ]
                + [{"action": "start", "fps": value} for value in (0, 61, 1.5, "15", True)]
                + [{"action": "start", "width": value} for value in (0, 4098, 640.0, True)]
                + [{"action": "start", "capture_source": "camera"}, {"action": "erase"}]
            )
            for payload in schema_invalid:
                result = await client.call_tool("manage_recording", payload, raise_on_error=False)
                assert result.is_error, payload
            contract_invalid = [
                {"action": "start", "job_id": " "},
                {"action": "start", "job_id": "../unsafe"},
                {"action": "start", "width": 641},
                {"action": "start", "output_folder": "Captures/Recordings/../Recordings"},
                {"action": "start", "file_name": "../fixture.mp4"},
                {"action": "status"},
                {"action": "stop", "job_id": " "},
            ]
            for payload in contract_invalid:
                result = await client.call_tool("manage_recording", payload)
                assert result.data["success"] is False, payload
                assert result.data["error"]
            assert calls == []

    anyio.run(exercise)


@pytest.mark.asyncio
@pytest.mark.parametrize("execution", ["not_dispatched", "unknown", "completed"])
async def test_start_result_capacity_keeps_the_transport_evidence(monkeypatch, execution):
    from services.tools import manage_recording as recording
    from transport.plugin_hub import _result_limit_response

    dispatched = execution != "not_dispatched"
    receipt = _result_limit_response(
        "result_capacity",
        phase="result_delivery" if dispatched else "readiness",
        command_id="command" if dispatched else None,
        may_mutate=True,
        completed_command="manage_recording" if execution == "completed" else None,
    )
    sender = AsyncMock(return_value=receipt)
    monkeypatch.setattr(recording, "get_unity_instance_from_context", AsyncMock(return_value="one"))
    monkeypatch.setattr(recording, "send_with_unity_instance", sender)
    result = await recording.manage_recording(None, "start")
    sender.assert_awaited_once()
    if dispatched:
        job_id = sender.await_args.args[-1]["job_id"]
        assert result["data"] == {**receipt["data"], "job_id": job_id}
        assert result["error"] == receipt["error"]
        if execution == "completed":
            assert result["message"] == receipt["message"]
    else:
        assert result == receipt

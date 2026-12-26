"""Project-owned argument names survive admission. Ambiguous wrappers never dispatch."""

import importlib
import json
from unittest.mock import AsyncMock, Mock

import pytest

from models.models import MCPResponse, ToolDefinitionModel
from services.custom_tool_service import CustomToolService
from tests.http.test_local_project_context import environment, hub_environment, payload  # noqa: F401
from tests.test_execution_receipt_integration import options
from transport.execution_receipts import ExecutionReceipts


INVALID_WRAPPERS = (
    '{"name":"echo","tool_name":"other"}',
    '{"tool_name":"echo","name":"echo"}',
    '{"name":"echo","parameters":{},"params":{"mode":"X"}}',
    '{"name":"echo","params":{"mode":"X"},"parameters":{}}',
    '{"name":"echo","parameter":{}}',
    '{"name":"echo","name":"other"}',
    '{"tool_name":"echo","parameters":{},"parameters":{"mode":"X"}}',
    '{"name":"echo","params":null}',
    '{"tool_name":"echo","parameters":[]}',
    '{"name":" "}',
)
ARGUMENTS = {"Value": {"parameters": 3, "params": False}, "input_id": None, "inputId": False}


@pytest.mark.asyncio
@pytest.mark.parametrize("path", ["/api/command", "/api/context-command"])
async def test_custom_wrapper_precedes_receipt_and_dispatch(
    environment, monkeypatch, tmp_path, path
):
    import main
    from services.execution_receipt_identity import ReceiptInvalid

    hub, _, a, b, client = environment
    timeouts = Mock(wraps=hub._command_timeouts)
    monkeypatch.setattr(hub, "_command_timeouts", timeouts)
    runtime = ExecutionReceipts(tmp_path / "custom-ledger", private_root=True)
    await runtime.start()
    forward = main.execute_receipted_rest
    prepare = AsyncMock(wraps=runtime.prepare)
    monkeypatch.setattr(runtime, "prepare", prepare)

    async def owned_runtime(_, *args, **kwargs):
        return await forward(runtime, *args, **kwargs)

    monkeypatch.setattr(main, "execute_receipted_rest", owned_runtime)
    dispatch = AsyncMock(return_value=MCPResponse(success=True))
    monkeypatch.setattr(CustomToolService.get_instance(), "execute_tool", dispatch)
    body = payload(a.root, command="execute_custom_tool", params={"placeholder": True})
    if path == "/api/command":
        body.pop("expected_project")
    try:
        for receipted in (False, True):
            if receipted:
                body["execution"] = options(runtime, project=a.project_hash)
            for wrapper in INVALID_WRAPPERS:
                raw = json.dumps(body).replace('{"placeholder": true}', wrapper)
                response = await client.post(
                    path, content=raw, headers={"content-type": "application/json"}
                )
                assert response.status_code == 400, (wrapper, response.text)
                assert response.json()["data"]["dispatch"] == "not_dispatched"
        ambiguous = {"name": "echo", "params": ARGUMENTS, "parameters": {}}
        with pytest.raises(ReceiptInvalid, match="invalid_custom_command"):
            await forward(runtime, None, {**body, "params": ambiguous}, path, None)
        prepare.assert_not_awaited()
        timeouts.assert_not_called()
        dispatch.assert_not_awaited()
        assert not a.executes and not b.executes

        # The alias spelling is part of receipt identity, even after forwarding.
        body["params"] = {"name": "echo", "params": ARGUMENTS}
        for replayed in (False, True):
            response = await client.post(path, json=body)
            assert response.status_code == 200, response.text
            assert response.json()["execution_receipt"]["replayed"] is replayed
        dispatch.assert_awaited_once_with(a.project_hash, "echo", a.project_hash, ARGUMENTS)
        timeouts.assert_called_once_with("echo", ARGUMENTS)
        assert prepare.await_args.kwargs["arguments"] == body["params"]
        del body["execution"]
        body["params"] = {"tool_name": "echo", "parameters": {}}
        assert (await client.post(path, json=body)).json()["success"]
        assert dispatch.await_args.args[-1] == {}
    finally:
        runtime.close()


def test_raw_and_receipt_cli_keep_the_original_custom_wrapper():
    from cli.utils.parsers import native_json_params

    for wrapper in INVALID_WRAPPERS:
        with pytest.raises(ValueError):
            native_json_params("execute_custom_tool", wrapper)
    for value in ({"name": "echo", "params": ARGUMENTS}, {"tool_name": "echo"}):
        assert native_json_params("execute_custom_tool", json.dumps(value)) == value


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["http", "stdio"])
async def test_custom_batch_preserves_only_selected_project_names(environment, mode, monkeypatch):
    import services.custom_tool_service as custom

    batch = importlib.import_module("services.tools.batch_execute")
    _, _, a, b, _ = environment
    monkeypatch.setattr(batch.config, "transport_mode", mode)
    monkeypatch.setattr(batch, "_get_max_commands_from_editor_state", AsyncMock(return_value=10))
    target = AsyncMock(return_value=a.project_hash)
    monkeypatch.setattr(batch, "get_unity_instance_from_context", target)
    monkeypatch.setattr(custom, "run_project_discovery", AsyncMock(return_value=a.project_hash))
    send = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(batch, "send_with_unity_instance", send)
    monkeypatch.setattr(custom, "send_with_unity_instance", send)
    service = CustomToolService.get_instance()
    echo = ToolDefinitionModel(
        name="echo",
        schema_version=1,
        input_schema={
            "type": "object",
            "additionalProperties": False,
            "properties": {
                "Value": {"type": "object"},
                "input_id": {"type": ["integer", "null"]},
                "inputId": {"type": "boolean"},
            },
        },
    )
    service.replace_project_catalog(a.project_hash, [echo], kind=mode, publish_global=False)
    service._register_tool(b.project_hash, ToolDefinitionModel(name="other"))
    member = {"tool": "echo", "params": ARGUMENTS}
    for invalid in (
        {"tool": "other", "params": ARGUMENTS},
        {"tool": "unknown"},
        {"tool": "ping", "params": {"inputId": 0, "input_id": 1}},
        {"tool": "echo", "params": {"unityInstance": "other"}},
        {**member, "unity_instance": "other"},
    ):
        with pytest.raises(ValueError):
            await batch.batch_execute(None, [member, invalid])
    send.assert_not_awaited()
    batch._get_max_commands_from_editor_state.assert_not_awaited()
    assert (await service.execute_tool(a.project_hash, "echo", a.project_hash, ARGUMENTS)).success
    assert send.await_args.args[3] == ARGUMENTS
    for validate in (False, True):
        await batch.batch_execute(None, [member], validate_only=validate)
        assert send.await_args.args[2] == ("batch_validate" if validate else "batch_execute")
        assert send.await_args.args[3]["commands"] == [member]

"""Check the installed server's adapter gates and a real MCP schema exchange."""

import asyncio
from contextlib import ExitStack
from dataclasses import is_dataclass
from importlib import import_module
from importlib.metadata import distributions
from importlib.util import find_spec
import json
import logging
import os
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
from unittest.mock import AsyncMock, patch

import anyio
from fastmcp import Client, FastMCP
from fastmcp.utilities.json_schema_type import json_schema_to_type_adapter
from mcp.shared.subscriptions import ToolsListChanged
from mcp.types import CallToolResult, TextContent

from core.config import config
from core.sdk_compatibility import runtime_sdk_report
from models.response_limits import response_size
from services.execution_receipt_identity import ReceiptUnavailable
from services.registry.response_schema import direct_object_output_schema


def reject_network(event, _args):
    if event in {"socket.bind", "socket.connect"}:
        raise RuntimeError(f"SDK comparison must not use network sockets: {event}")


async def probe_adapters(root: Path):
    from main import create_mcp_server

    config.transport_mode = "stdio"
    config.http_remote_hosted = False
    receipts_root = root / "receipts"
    waits_root = root / "waits"
    server = create_mcp_server(
        project_scoped_tools=False,
        test_wait_tasks_root=waits_root,
        execution_receipts_root=receipts_root,
        execution_receipts_private_root=True,
    )
    receipts = server._execution_receipts
    tasks = getattr(server, "_test_job_tasks", None)
    receipt_admission = "opened"
    try:
        try:
            await receipts.start()
        except ReceiptUnavailable as error:
            if str(error) != "execution_receipt_sdk_unsupported":
                raise
            receipt_admission = str(error)
        if tasks is None:
            report = runtime_sdk_report(server)
        else:
            async with tasks.lifespan():
                report = runtime_sdk_report(server)
        resources = await server.list_resources(run_middleware=False)
        assert "mcpforunity://doctor/runtime" in {str(item.uri) for item in resources}
        return {
            "runtime": report,
            "receipt_admission": receipt_admission,
            "tasks_installed": tasks is not None,
            "store_paths_present": [receipts_root.exists(), waits_root.exists()],
        }
    finally:
        receipts.close()
        if tasks is not None:
            await tasks.close()


async def probe_tool_result():
    """Use the production envelope adapter and real SDK client-side hydration."""
    result_object = {
        "type": "object",
        "required": ["inventory"],
        "properties": {
            "inventory": {
                "type": "object",
                "required": ["slot"],
                "properties": {
                    "slot": {
                        "type": "array",
                        "prefixItems": [{"type": "string"}, {"type": "integer"}],
                    }
                },
                "additionalProperties": {"type": "string"},
            }
        },
    }
    schema = direct_object_output_schema(
        {"x-fastmcp-wrap-result": True, "properties": {"result": result_object}}
    )
    serializer = json_schema_to_type_adapter(schema)
    server = FastMCP("inventory-schema-fixture")

    @server.tool(output_schema=schema)
    def inventory_slot(short: bool) -> dict:
        slot = ["Fixture"] if short else ["Fixture", 7]
        return {"inventory": {"slot": slot, "source": "fixture"}}

    outcomes = {}
    delivered = False
    for mode in ("legacy", "auto"):
        async with Client(server, mode=mode, cache=False) as client:
            # Discovery is required for the server to advertise its listener.
            if mode == "auto":
                assert client.protocol_version == "2026-07-28"
            catalog = {tool.name: tool for tool in await client.list_tools()}
            assert catalog["inventory_slot"].output_schema == result_object
            if mode == "auto" and client.server_capabilities.tools.list_changed:
                with anyio.fail_after(5):
                    async with client.listen(tools_list_changed=True) as subscription:
                        await server.notify_tools_changed()
                        delivered = isinstance(await anext(aiter(subscription)), ToolsListChanged)
            cases = {}
            for name, short in (("complete", False), ("short", True)):
                result = await client.call_tool("inventory_slot", {"short": short})
                wire = {
                    "inventory": {
                        "slot": ["Fixture"] if short else ["Fixture", 7],
                        "source": "fixture",
                    }
                }
                assert not result.is_error and result.structured_content == wire
                raw = CallToolResult(content=[TextContent(text=name)], structuredContent=wire)
                wire_bytes = len(raw.model_dump_json(by_alias=True, exclude_none=True).encode())
                assert response_size(raw, max_bytes=wire_bytes + 32) is not None
                assert response_size(raw, max_bytes=wire_bytes - 1) is None
                data = None
                if result.data is not None:
                    # FastMCP hydrates the root as a dataclass with a typed nested model.
                    assert is_dataclass(result.data), type(result.data)
                    data = serializer.dump_python(result.data, mode="json", warnings="error")
                cases[name] = {"wire": wire, "hydrated": data, "model_bytes": wire_bytes}
            outcomes["legacy" if mode == "legacy" else client.protocol_version] = cases
    return outcomes, delivered


async def checked_dispatch(client, send, name, arguments, expected):
    """Compare JSON before and after dispatch, distinguishing false from integer zero."""
    is_batch = name == "batch_execute"
    wanted = json.dumps(expected, sort_keys=True)
    send.reset_mock()
    reply = await client.call_tool(name, arguments)
    assert not reply.is_error, reply.content
    body = json.loads(reply.content[0].text)
    assert body["success"] is True, body
    send.assert_awaited_once()
    target, command, payload = send.await_args.args[1:4]
    assert target == "A@probe"
    assert command == ("batch_execute" if is_batch else "probe_echo")
    actual = payload["commands"] if is_batch else payload
    assert json.dumps(actual, sort_keys=True) == wanted
    if is_batch:
        rows = body["data"]["results"]
        assert [row["tool"] for row in rows] == [member["tool"] for member in expected]
        assert all(row["callSucceeded"] is True for row in rows)
    return {"name": name, "command": command, "payload": actual}


def editor_reply(_context, _target, command, params, **_kwargs):
    """A successful batch acknowledges each dispatched member in request order."""
    if command != "batch_execute":
        return {"success": True, "data": {}}
    rows = [
        {"tool": member["tool"], "callSucceeded": True, "result": {"success": True}}
        for member in params["commands"]
    ]
    return {"success": True, "data": {"results": rows}}


async def probe_dispatch():
    """Exercise production SDK handlers up to the simulated Editor boundary."""
    from models.models import ToolDefinitionModel
    import services.custom_tool_service as custom

    batch = import_module("services.tools.batch_execute")
    execute = import_module("services.tools.execute_custom_tool")
    app = FastMCP("dispatch-fixture")
    app.tool(batch.batch_execute)
    app.tool(execute.execute_custom_tool)
    definition = ToolDefinitionModel(
        name="probe_echo",
        schema_version=1,
        input_schema={
            "type": "object",
            "additionalProperties": False,
            "properties": {
                "input_id": {"type": ["integer", "null"], "default": 7},
                "inputId": {"type": "boolean"},
                "Value": {"type": "object"},
            },
        },
    )
    outcomes = {}
    with ExitStack() as stack:
        stack.enter_context(patch.object(custom.CustomToolService, "_instance", None))
        service = custom.CustomToolService(app, project_scoped_tools=False)
        service.replace_project_catalog("probe", [definition], kind="manual", publish_global=True)
        send = AsyncMock(side_effect=editor_reply)
        for module in (custom, batch, execute):
            stack.enter_context(
                patch.object(
                    module, "get_unity_instance_from_context", AsyncMock(return_value="A@probe")
                )
            )
        for module in (custom, batch):
            stack.enter_context(patch.object(module, "send_with_unity_instance", send))
        for module in (custom, execute):
            stack.enter_context(
                patch.object(module, "run_project_discovery", AsyncMock(return_value="probe"))
            )
        stack.enter_context(
            patch.object(batch, "_get_max_commands_from_editor_state", AsyncMock(return_value=10))
        )
        for mode in ("legacy", "2026-07-28"):
            async with Client(app, mode=mode, cache=False) as client:
                listed = {tool.name: tool.input_schema for tool in await client.list_tools()}
                assert set(listed) == {"probe_echo", "batch_execute", "execute_custom_tool"}
                native = {"tool": "ping", "params": {}}
                calls = [
                    await checked_dispatch(
                        client, send, "batch_execute", {"commands": [native]}, [native]
                    )
                ]
                for token in ({}, {"input_id": None}, {"input_id": 0}):
                    params = {"inputId": False, "Value": {"count": 0, "optional": None}, **token}
                    member = {"tool": "probe_echo", "params": params}
                    expected = {"input_id": 7, **params}
                    wrapper = {"tool_name": "probe_echo", "parameters": params}
                    calls.append(
                        await checked_dispatch(client, send, "probe_echo", params, expected)
                    )
                    calls.append(
                        await checked_dispatch(
                            client, send, "execute_custom_tool", wrapper, expected
                        )
                    )
                    for commands in ([member], [native, member]):
                        calls.append(
                            await checked_dispatch(
                                client, send, "batch_execute", {"commands": commands}, commands
                            )
                        )
                send.reset_mock()
                denied = await client.call_tool(
                    "batch_execute",
                    {"commands": [member, {"tool": "unregistered_probe"}]},
                    raise_on_error=False,
                )
                assert denied.is_error
                send.assert_not_awaited()
                outcomes[mode] = {"schemas": listed, "calls": calls}
    return outcomes


async def probe(root: Path):
    sys.addaudithook(reject_network)
    adapters = await probe_adapters(root)
    results, delivered = await probe_tool_result()
    return {
        "adapters": adapters,
        "results": results,
        "modern_tools_changed": delivered,
        "dispatch": await probe_dispatch(),
    }


def main():
    os.environ["DISABLE_TELEMETRY"] = "true"
    os.environ["UNITY_MCP_TELEMETRY_ENABLED"] = "false"
    spec = find_spec("main")
    assert spec is not None and spec.origin is not None
    assert Path(spec.origin).resolve().is_relative_to(Path(sys.prefix).resolve())
    versions = {
        package.name.lower().replace("_", "-"): package.version for package in distributions()
    }
    with TemporaryDirectory(prefix="unity-mcp-sdk-ab-") as directory:
        root = Path(directory).resolve(strict=True)
        os.environ["UNITY_MCP_LOG_DIR"] = str(root)
        try:
            outcome = asyncio.run(probe(root))
        finally:
            logging.shutdown()
    print(json.dumps({"python": sys.version.split()[0], "packages": versions, **outcome}, indent=2))


if __name__ == "__main__":
    main()

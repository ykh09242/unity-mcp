"""Real SDK HTTP + durable receipt integration, with controlled application handlers.

No Unity endpoint is opened. Native worker tests below exercise real local workers;
they do not imply an actual Unity job or editor side effect was validated.
"""

from tests.timing import await_signal, watchdog_timeout

import asyncio
from contextlib import asynccontextmanager
from threading import Event
from types import SimpleNamespace
from typing import Annotated

import httpx
import pytest
from fastmcp import FastMCP
from fastmcp.tools.base import ToolResult
from mcp_types import CallToolResult, ImageContent, TextContent
from pydantic import AfterValidator, Field
from starlette.requests import Request
from starlette.responses import JSONResponse

from core.config import config
from core.local_auth import LOCAL_AUTH_HEADER
from models.response_limits import ResponseOwner, response_owner
from services.execution_receipt_context import execution_owner, owned_to_thread
from services.execution_receipt_context import observe_native_result
from services.execution_receipt_identity import ReceiptConflict, ReceiptOptions, ReceiptUnavailable
from services.execution_receipts import ExecutionReceiptStore
from services.operation_permissions import OperationGrants, Permission
from transport.execution_receipts import (
    META_KEY,
    ExecutionReceipts,
    PreparedExecution,
    execute_receipted_rest,
    install_execution_receipts,
)
from transport.local_auth_middleware import AUTHENTICATED_LOCAL_STATE, LocalControlAuthMiddleware
from transport.response_limit_middleware import ResponseLimitMiddleware, ResponseRetentionMiddleware
from transport.unity_instance_middleware import UnityInstanceMiddleware

PROJECT = "0123456789abcdef"
KEY = "controlled-request-key-0001"


def options(runtime, *, key=KEY, retain=True, project=PROJECT):
    return {
        "version": 1,
        "store_id": runtime.store.store_id,
        "project_hash": project,
        "idempotency_key": key,
        "retain_result": retain,
    }


@asynccontextmanager
async def sdk_wire(
    tmp_path,
    monkeypatch,
    protocol="2026-07-28",
    *,
    enabled=True,
    tasks=False,
    scene=False,
    search=False,
    mirror=False,
    result_text=None,
    protocol_meta=None,
):
    """Use the installed public SDK wire adapter and actual receipt middleware/store."""
    monkeypatch.setattr(config, "transport_mode", "stdio")
    monkeypatch.setattr(config, "http_remote_hosted", False)
    from transport.scene_load_inputs import SceneLoadInputs
    from transport.test_wait_binding import install_test_job_tasks

    scene_inputs = SceneLoadInputs(remote_hosted=False) if scene else None
    server = FastMCP(
        "receipt-integration",
        **({"request_state_security": scene_inputs.policy} if scene_inputs is not None else {}),
    )
    runtime = install_execution_receipts(
        server, tmp_path / "receipts" if enabled else None, private_root=enabled
    )
    counts = {"validator": 0, "default": 0, "body": 0}

    def validate(value):
        counts["validator"] += 1
        return value

    def default():
        counts["default"] += 1
        return 17

    @server.tool(name="receipt_exercise")
    async def exercise(
        checked: Annotated[int, AfterValidator(validate)],
        count: int = Field(default_factory=default),
        as_error: bool = False,
        native_failure: bool = False,
    ) -> ToolResult:
        counts["body"] += 1
        return ToolResult.from_mcp_result(
            CallToolResult(
                content=[
                    TextContent(type="text", text="application output"),
                    ImageContent(type="image", data="AA==", mimeType="image/png"),
                ],
                structuredContent=(
                    {"success": False, "code": "native_refused", "data": {"applied": False}}
                    if native_failure
                    else {"checked": checked, "count": count}
                ),
                isError=as_error,
                _meta={
                    "application": {"sensitive_example": "explicit retained output"},
                    **(protocol_meta or {}),
                },
            )
        )

    middleware = UnityInstanceMiddleware()
    from services.tools.read_response import read_response

    server.tool(name="read_response")(read_response)

    @server.tool(name="large_mutation")
    async def large_mutation() -> dict:
        counts["body"] += 1
        return {"success": True, "data": {"result": result_text}}

    @server.tool(name="execute_code")
    async def code(action: str, code: str) -> ToolResult:
        assert action == "execute" and code == "return 1;"
        counts["body"] += 1
        data = {"success": True, "data": {"result": "x" * 68000}}
        return ToolResult(content=data if mirror else [], structured_content=data)

    @server.tool(name="receipt_array")
    async def receipt_array() -> ToolResult:
        counts["body"] += 1
        return ToolResult(content=[], structured_content={"items": list(range(5000))})

    @server.tool(name="receipt_tree")
    async def receipt_tree(depth: int, unknown_form: str | None = None) -> ToolResult:
        counts["body"] += 1
        tree = []
        for _ in range(depth):
            tree = [tree]
        if unknown_form:
            unknown = {"success": False, "data": {"reason": "outcome_unknown", "extra": tree}}
            if unknown_form == "raw":
                from transport.response_limit_middleware import prepare_raw_tool_result

                return await prepare_raw_tool_result(
                    CallToolResult(content=[], structuredContent=unknown, isError=True)
                )
            wrapped = unknown_form == "sdk"
            return ToolResult(
                content=[],
                structured_content={"result": unknown} if wrapped else unknown,
                meta={"fastmcp": {"wrap_result": True}} if wrapped else None,
                is_error=True,
            )
        return ToolResult(content=[], structured_content={"tree": tree})

    @server.tool(name="get_test_job")
    async def wait(job_id: str, wait_timeout: int = 1) -> ToolResult:
        counts["body"] += 1
        return ToolResult(structured_content={"job_id": job_id, "status": "running"})

    @server.tool(name="manage_scene")
    async def scene_load(action: str, path: str | None = None) -> ToolResult:
        counts["body"] += 1
        return ToolResult(structured_content={"action": action, "path": path})

    server.tool(name="scene_lifecycle")(scene_load)
    if search:
        from services.tool_discovery import SearchResultTool
        from services.tools.manage_tools import search_unity_tools

        server.add_tool(SearchResultTool.from_function(search_unity_tools))

    async def select(context, **kwargs):
        # Controlled project selection only; ordinary receipt+SDK execution is real.
        context.message.arguments.pop("unity_instance", None)
        await context.fastmcp_context.set_state(
            "unity_instance", "Controlled@" + PROJECT, serializable=False
        )

    monkeypatch.setattr(middleware, "_inject_unity_instance", select)
    server.add_middleware(ResponseLimitMiddleware())
    server.add_middleware(middleware)
    if scene_inputs is not None:
        server.add_middleware(scene_inputs)
    if tasks:
        installed = install_test_job_tasks(server, tmp_path / "wait-tasks", remote_hosted=False)
        assert installed is not None
    app = server.http_app(path="/mcp", json_response=True)
    app.add_middleware(ResponseRetentionMiddleware)
    app.add_middleware(LocalControlAuthMiddleware, token="controlled-auth")
    await runtime.start()
    session = None
    try:
        async with app.router.lifespan_context(app):
            async with httpx.AsyncClient(
                transport=httpx.ASGITransport(app=app),
                base_url="http://owned.test",
                headers={
                    LOCAL_AUTH_HEADER: "controlled-auth",
                    "Accept": "application/json, text/event-stream",
                },
            ) as client:

                async def exchange(method, params, identifier="call"):
                    nonlocal session
                    headers = {"MCP-Protocol-Version": protocol}
                    if session:
                        headers["Mcp-Session-Id"] = session
                    if protocol == "2026-07-28":
                        headers["Mcp-Method"] = method
                        if method == "tools/call":
                            headers["Mcp-Name"] = params["name"]
                        params = {
                            **params,
                            "_meta": {
                                "io.modelcontextprotocol/protocolVersion": protocol,
                                "io.modelcontextprotocol/clientCapabilities": {},
                                "io.modelcontextprotocol/clientInfo": {
                                    "name": "receipt-test",
                                    "version": "1",
                                },
                                **params.get("_meta", {}),
                            },
                        }
                    payload = {"jsonrpc": "2.0", "method": method, "params": params}
                    if identifier is not None:
                        payload["id"] = identifier
                    response = await client.post("/mcp", headers=headers, json=payload)
                    session = response.headers.get("mcp-session-id", session)
                    assert response.status_code in {200, 202}, response.text
                    return response.json() if identifier is not None else None

                if protocol == "2025-11-25":
                    await exchange(
                        "initialize",
                        {
                            "protocolVersion": protocol,
                            "capabilities": {},
                            "clientInfo": {"name": "receipt-test", "version": "1"},
                        },
                    )
                    await exchange("notifications/initialized", {}, None)
                yield runtime, counts, exchange
    finally:
        runtime.close()
        if scene_inputs is not None:
            scene_inputs.close()
    assert runtime.store is None


@pytest.mark.asyncio
@pytest.mark.parametrize("protocol", ["2025-11-25", "2026-07-28"])
@pytest.mark.parametrize("as_error", [False, True])
async def test_same_key_replays_real_wire_without_callbacks_or_handler(
    tmp_path, monkeypatch, protocol, as_error
):
    # Given a real SDK endpoint, actual private ledger and a controlled typed handler.
    async with sdk_wire(tmp_path, monkeypatch, protocol) as (runtime, counts, call):
        params = {
            "name": "receipt_exercise",
            "arguments": {"checked": 4, "as_error": as_error},
            "_meta": {META_KEY: options(runtime)},
        }
        # When the exact request is repeated after the first final response.
        first = await call("tools/call", params, "initial")
        replay = await call("tools/call", params, "replay")
        # Then content, structured content, application metadata and wire error survive.
        assert counts == {"body": 1, "validator": 1, "default": 1}
        original, repeated = first["result"], replay["result"]
        assert original["content"] == repeated["content"]
        assert original["structuredContent"] == repeated["structuredContent"]
        assert original["isError"] is repeated["isError"] is as_error
        assert original["_meta"]["application"] == repeated["_meta"]["application"]
        assert repeated["_meta"][META_KEY]["replayed"] is True


@pytest.mark.asyncio
@pytest.mark.parametrize("protocol", ["2025-11-25", "2026-07-28"])
async def test_search_receipt_binds_the_submitted_form(tmp_path, monkeypatch, protocol):
    async with sdk_wire(tmp_path, monkeypatch, protocol, search=True) as (runtime, _, call):
        params = {"name": "search_unity_tools", "_meta": {META_KEY: options(runtime)}}
        flat = {"query": "ports", "selection": "agent"}
        nested = {**params, "arguments": {"query": flat}}
        first = (await call("tools/call", nested))["result"]
        assert first["structuredContent"]["view"] == "families"
        replay = (await call("tools/call", nested))["result"]
        assert replay["_meta"][META_KEY]["replayed"] is True
        conflict = (await call("tools/call", {**params, "arguments": flat}))["result"]
        assert conflict["isError"] and conflict["content"] == [
            {"type": "text", "text": "idempotency_conflict"}
        ]


@pytest.mark.asyncio
@pytest.mark.parametrize("mirror", [False, True])
async def test_compact_receipt_replay_and_lookup_bind_verified_project(
    tmp_path, monkeypatch, mirror
):
    import json

    if mirror:
        # Scale both boundaries. A 48 MiB string fits as a plain JSON result,
        # but a second retained SDK model pushes it over the working budget.
        from functools import partial
        from models.response_limits import response_size

        monkeypatch.setattr(
            "transport.response_limit_middleware.response_size",
            partial(response_size, max_retained=768 * 1024),
        )
        monkeypatch.setattr("transport.execution_receipts.MAX_RESPONSE_BYTES", 32768 + 110000)
        monkeypatch.setattr(
            "transport.response_limit_middleware.MAX_RESPONSE_BYTES", 32768 + 110000
        )
    async with sdk_wire(tmp_path, monkeypatch, mirror=mirror) as (runtime, counts, call):
        params = {
            "name": "execute_code",
            "arguments": {"action": "execute", "code": "return 1;"},
            "_meta": {META_KEY: options(runtime)},
        }
        first = (await call("tools/call", params, "initial"))["result"]
        receipt_id = first["_meta"][META_KEY]["receipt_id"]
        assert first["structuredContent"]["delivery"]["state"] == "retained"
        lookup = {
            "name": "get_execution_receipt",
            "arguments": {
                "action": "get",
                "store_id": runtime.store.store_id,
                "project_hash": PROJECT,
                "receipt_id": receipt_id,
                "include_result": True,
            },
        }
        for name, request in [("initial", None), ("duplicate", params), ("lookup", lookup)]:
            wire = first if request is None else (await call("tools/call", request, name))["result"]
            assert len(json.dumps(wire)) < 56 * 1024
            summary = wire["structuredContent"]
            read = summary["next_call"]
            assert read["arguments"]["unity_instance"] == PROJECT
            if name == "lookup":
                assert summary["receipt_id"] == receipt_id and summary["result_available"] is True

            async def page(selector, offset, read=read, name=name):
                args = {**read["arguments"], "unity_instance": selector, "offset": offset}
                raw = await call(
                    "tools/call",
                    {"name": "read_response", "arguments": args},
                    name + selector + str(offset),
                )
                return raw["result"]["structuredContent"]

            assert (await page("eeeeeeeeeeeeeeee", 0))["success"] is False
            pieces = []
            offset = 0
            while offset is not None:
                data = (await page(PROJECT, offset))["data"]
                pieces.append(data["text"])
                offset = data["next_offset"]
            captured = json.loads("".join(pieces))["structuredContent"]
            if name == "lookup":
                captured = captured["result"]["structuredContent"]
            assert captured["data"]["result"] == "x" * 68000
        assert counts["body"] == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("receipted", [False, True])
@pytest.mark.parametrize("wide", [False, True])
async def test_oversized_mutation_reports_execution_or_retains_result(
    tmp_path, monkeypatch, receipted, wide
):
    # A single non-BMP character widens the entire 33 MiB mirror in memory.
    value = "x" * (33 * 1024 * 1024 - 1) + ("🌏" if wide else "x")
    async with sdk_wire(tmp_path, monkeypatch, result_text=value) as (runtime, counts, call):
        params = {"name": "large_mutation", "arguments": {}}
        if receipted:
            params["_meta"] = {META_KEY: options(runtime)}
        first = (await call("tools/call", params, "first"))["result"]
        reply = first["structuredContent"]
        if wide:
            assert first["isError"] is True
            assert reply["data"]["reason"] == "response_payload_limit"
            assert reply["data"]["execution"] == "completed"
            assert reply["data"]["retry_safe"] is False
            assert reply["hint"] == "inspect_state_before_retry"
            assert "Do not repeat" in first["content"][0]["text"]
        else:
            assert first["isError"] is False
            handle = reply["delivery"]
            assert handle["state"] == "retained"
            read = await call(
                "tools/call",
                {
                    "name": "read_response",
                    "arguments": {"response_id": handle["response_id"], "format": "text"},
                },
                "read",
            )
            assert "x" * 512 in read["result"]["structuredContent"]["data"]["text"]
        if receipted:
            receipt = first["_meta"][META_KEY]
            assert receipt["status"] == "completed"
            assert receipt["result_unavailable_reason"] == "result_too_large"
            duplicate = (await call("tools/call", params, "duplicate"))["result"]
            assert duplicate["_meta"][META_KEY] == {**receipt, "replayed": True}
            assert duplicate["structuredContent"]["error"] == "receipt_result_unavailable"
        assert counts["body"] == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("form", ["raw", "ordinary", "sdk"])
async def test_rejected_unknown_reply_cannot_commit_completed_receipt(tmp_path, monkeypatch, form):
    from models.response_limits import MAX_RESPONSE_DEPTH

    async with sdk_wire(tmp_path, monkeypatch) as (runtime, counts, call):
        params = {
            "name": "receipt_tree",
            "arguments": {"depth": MAX_RESPONSE_DEPTH + 2, "unknown_form": form},
            "_meta": {META_KEY: options(runtime)},
        }
        first = (await call("tools/call", params, "first"))["result"]
        assert first["isError"] is True
        assert first["structuredContent"]["data"] == {
            "reason": "response_payload_limit",
            "execution": "unknown",
            "outcome": "unknown",
            "retry_safe": False,
        }
        receipt = first["_meta"][META_KEY]
        assert receipt["status"] == "unknown"
        assert receipt["result_available"] is False
        duplicate = (await call("tools/call", params, "duplicate"))["result"]
        assert duplicate["_meta"][META_KEY] == {**receipt, "replayed": True}
        assert duplicate["structuredContent"]["error"] == "receipt_outcome_unknown"
        assert counts["body"] == 1


@pytest.mark.asyncio
async def test_excess_delivery_metadata_preserves_committed_receipt(tmp_path, monkeypatch):
    # Protocol fields are omitted from the retained projection, but still
    # charged on initial delivery after the journal commits.
    monkeypatch.setattr("transport.execution_receipts.MAX_RESPONSE_BYTES", 32768 + 4096)
    meta = {"io.modelcontextprotocol/test": "x" * 10_000}
    async with sdk_wire(tmp_path, monkeypatch, protocol_meta=meta) as (runtime, counts, call):
        params = {
            "name": "receipt_exercise",
            "arguments": {"checked": 7},
            "_meta": {META_KEY: options(runtime)},
        }
        first = (await call("tools/call", params, "first"))["result"]
        assert first["isError"] is True
        assert first["structuredContent"]["data"] == {
            "reason": "response_payload_limit",
            "execution": "completed",
            "retry_safe": False,
        }
        receipt = first["_meta"][META_KEY]
        assert receipt["result_available"] is True
        duplicate = (await call("tools/call", params, "duplicate"))["result"]
        assert duplicate["_meta"][META_KEY] == {**receipt, "replayed": True}
        assert duplicate["structuredContent"] == {"checked": 7, "count": 17}
        assert counts["body"] == 1


@pytest.mark.asyncio
async def test_large_delivery_and_replay_are_measured_off_loop(tmp_path, monkeypatch):
    import threading
    import transport.execution_receipts as receipts

    builds = []
    init = receipts.ToolResult.__init__

    def record_build(self, *args, **kwargs):
        if "evidence" in (kwargs.get("structured_content") or {}):
            builds.append(threading.get_ident())
        init(self, *args, **kwargs)

    monkeypatch.setattr(receipts.ToolResult, "__init__", record_build)
    original = receipts._delivery_parts
    loop_thread = threading.get_ident()
    measured = []

    def track(result):
        measured.append(threading.get_ident())
        return original(result)

    monkeypatch.setattr(receipts, "_delivery_parts", track)
    converted = []
    convert = receipts._materialize_receipt

    def track_delivery(*args):
        result = convert(*args)
        if result.meta and META_KEY in result.meta and "items" in (result.structured_content or {}):
            converted.append(threading.get_ident())
            assert result._raw_mcp_result is None
        return result

    monkeypatch.setattr(receipts, "_materialize_receipt", track_delivery)
    async with sdk_wire(tmp_path, monkeypatch) as (runtime, counts, call):
        params = {"name": "receipt_array", "arguments": {}, "_meta": {META_KEY: options(runtime)}}
        first = (await call("tools/call", params, "initial"))["result"]
        duplicate = (await call("tools/call", params, "duplicate"))["result"]
        assert (
            duplicate["structuredContent"]
            == first["structuredContent"]
            == {"items": list(range(5000))}
        )
        assert duplicate["_meta"][META_KEY]["replayed"] is True
        lookup = (
            await call(
                "tools/call",
                {
                    "name": "get_execution_receipt",
                    "arguments": {
                        "action": "get",
                        "store_id": runtime.store.store_id,
                        "project_hash": PROJECT,
                        "receipt_id": first["_meta"][META_KEY]["receipt_id"],
                        "include_result": True,
                    },
                },
                "lookup",
            )
        )["result"]["structuredContent"]
        assert lookup["result"]["structuredContent"] == first["structuredContent"]
        assert counts["body"] == 1
        assert len(measured) == 3 and loop_thread not in measured
        assert (
            len(converted) >= 3 and loop_thread not in converted
        )  # first delivery, replay and lookup
    assert builds and loop_thread not in builds


@pytest.mark.asyncio
async def test_same_key_explicit_default_conflicts_before_callbacks(tmp_path, monkeypatch):
    # Given a completed request whose parsed arguments omitted a defaulted field.
    async with sdk_wire(tmp_path, monkeypatch) as (runtime, counts, call):
        meta = {META_KEY: options(runtime)}
        await call(
            "tools/call", {"name": "receipt_exercise", "arguments": {"checked": 4}, "_meta": meta}
        )
        # When the same key explicitly supplies the eventual default value.
        reply = await call(
            "tools/call",
            {"name": "receipt_exercise", "arguments": {"checked": 4, "count": 17}, "_meta": meta},
        )
        # Then conservative exact-request identity refuses a second callback/body.
        assert reply["result"]["isError"] is True
        assert reply["result"]["content"] == [{"type": "text", "text": "idempotency_conflict"}]
        assert counts == {"body": 1, "validator": 1, "default": 1}


@pytest.mark.asyncio
async def test_metadata_only_duplicate_is_error_and_never_redispatches(tmp_path, monkeypatch):
    # Given explicitly metadata-only completed execution.
    async with sdk_wire(tmp_path, monkeypatch) as (runtime, counts, call):
        params = {
            "name": "receipt_exercise",
            "arguments": {"checked": 4},
            "_meta": {META_KEY: options(runtime, retain=False)},
        }
        await call("tools/call", params)
        # When the client retries after losing its response.
        reply = await call("tools/call", params, "duplicate")
        # Then it receives a truthful unavailable-result error and the same receipt.
        assert reply["result"]["isError"] is True
        assert reply["result"]["_meta"][META_KEY]["result_unavailable_reason"] == "not_requested"
        assert counts["body"] == 1


@pytest.mark.asyncio
async def test_optional_retention_contention_preserves_completed_result(tmp_path, monkeypatch):
    import transport.execution_receipts as module

    async with sdk_wire(tmp_path, monkeypatch) as (runtime, counts, call):
        params = {
            "name": "receipt_exercise",
            "arguments": {"checked": 4},
            "_meta": {META_KEY: options(runtime)},
        }
        # Leave room for the request and delivery, but not for the optional result copy.
        filler = ResponseOwner()
        module._working.reserve(
            module.MAX_RESPONSE_RETAINED_BYTES - module.RESULT_WORKING_BYTES, filler
        )
        try:
            first = (await call("tools/call", params, "first"))["result"]
            duplicate = (await call("tools/call", params, "duplicate"))["result"]
        finally:
            filler.release()

        assert first["isError"] is False
        assert first["structuredContent"] == {"checked": 4, "count": 17}
        receipt = first["_meta"][META_KEY]
        assert receipt["status"] == "completed"
        assert receipt["result_available"] is False
        assert receipt["result_unavailable_reason"] == "observation_lost"
        assert duplicate["isError"] is True
        assert duplicate["structuredContent"]["error"] == "receipt_result_unavailable"
        assert duplicate["_meta"][META_KEY] == {**receipt, "replayed": True}
        assert counts == {"body": 1, "validator": 1, "default": 1}


@pytest.mark.asyncio
async def test_disabled_explicit_option_refuses_before_handler(tmp_path, monkeypatch):
    # Given an ordinary server with receipt storage disabled.
    async with sdk_wire(tmp_path, monkeypatch, enabled=False) as (_, counts, call):
        # When a client explicitly requests protection rather than opting out.
        reply = await call(
            "tools/call",
            {
                "name": "receipt_exercise",
                "arguments": {"checked": 4},
                "_meta": {META_KEY: {"version": 1, "store_id": "0" * 32, "project_hash": PROJECT}},
            },
        )
        # Then no validation callback/default/body is run.
        assert reply["result"]["isError"] is True
        assert reply["result"]["content"] == [
            {"type": "text", "text": "execution_receipts_unavailable"}
        ]
        assert counts == {"body": 0, "validator": 0, "default": 0}


@pytest.mark.asyncio
async def test_control_lookup_is_offline_and_authorized_without_selection(tmp_path, monkeypatch):
    # Given a completed receipt and a selection function that must not be called by lookup.
    async with sdk_wire(tmp_path, monkeypatch) as (runtime, counts, call):
        initial = await call(
            "tools/call",
            {
                "name": "receipt_exercise",
                "arguments": {"checked": 4},
                "_meta": {META_KEY: options(runtime)},
            },
        )
        rid = initial["result"]["_meta"][META_KEY]["receipt_id"]
        # When the server-only control tool retrieves history using exact store/project/ID.
        reply = await call(
            "tools/call",
            {
                "name": "get_execution_receipt",
                "arguments": {
                    "action": "get",
                    "store_id": runtime.store.store_id,
                    "project_hash": PROJECT,
                    "receipt_id": rid,
                    "include_result": True,
                },
            },
        )
        # Then the stored typed output is returned without another application call.
        assert reply["result"]["structuredContent"]["result"]["structuredContent"] == {
            "checked": 4,
            "count": 17,
        }
        assert counts["body"] == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("protocol", ["2025-11-25", "2026-07-28"])
async def test_prepared_lookup_recovers_without_original_reply_or_another_invocation(
    tmp_path, monkeypatch, protocol
):
    async with sdk_wire(tmp_path, monkeypatch, protocol) as (runtime, counts, call):
        control = "get_execution_receipt"
        descriptor = (await call("tools/list", {}))["result"]["tools"]
        entry = next(tool for tool in descriptor if tool["name"] == control)
        assert entry["annotations"]["readOnlyHint"] is True
        scope = {"store_id": runtime.store.store_id, "project_hash": PROJECT}
        args = {"name": control, "arguments": {"action": "prepare", **scope}}
        handle = (await call("tools/call", args))["result"]["structuredContent"]
        second = (await call("tools/call", args))["result"]["structuredContent"]
        assert second["lookup"] != handle["lookup"]
        options = handle["request_meta"][META_KEY]
        assert options["retain_result"] is False
        method, params = handle["lookup"]["method"], handle["lookup"]["params"]
        assert params == {
            "name": control,
            "arguments": {"action": "get", **scope, "idempotency_key": options["idempotency_key"]},
        }
        # Preparation produces no history and runs no application callbacks.
        missing = await call(method, params)
        assert missing.get("error") or missing["result"]["isError"]
        assert counts == {"body": 0, "validator": 0, "default": 0}
        await call(
            "tools/call",
            {
                "name": "receipt_exercise",
                "arguments": {"checked": 5},
                "_meta": handle["request_meta"],
            },
        )
        # The original response, including its server-assigned receipt ID, is unused.
        found = (await call(method, params))["result"]["structuredContent"]
        assert found["status"] == "completed"
        assert found["evidence"] == {
            "native_dispatch": "unknown",
            "native_reply": "unobserved",
            "public_result": "observed",
            "client_acknowledgement": "unobserved",
            "native_postcondition": "unverified",
            "agent_final": "unobserved",
        }
        for overrides in ({"store_id": "f" * 32}, {"project_hash": "f" * 16}):
            wrong = {**params, "arguments": {**params["arguments"], **overrides}}
            refused = await call(method, wrong)
            assert refused.get("error") or refused["result"]["isError"]
            assert not refused.get("result", {}).get("structuredContent")
        assert counts == {"body": 1, "validator": 1, "default": 1}


@pytest.mark.asyncio
async def test_prepare_refuses_unavailable_store_or_invalid_handles_without_dispatch(
    tmp_path, monkeypatch
):
    for enabled in (True, False):
        async with sdk_wire(tmp_path, monkeypatch, enabled=enabled) as (runtime, counts, call):
            scope = {
                "action": "prepare",
                "store_id": runtime.store.store_id if enabled else "0" * 32,
                "project_hash": PROJECT,
            }
            for overrides in (
                ({"project_hash": PROJECT[:8]}, {"store_id": "f" * 32}, {"idempotency_key": KEY})
                if enabled
                else ({},)
            ):
                result = await call(
                    "tools/call",
                    {"name": "get_execution_receipt", "arguments": {**scope, **overrides}},
                )
                assert result.get("error") or result["result"]["isError"]
                assert not result.get("result", {}).get("structuredContent")
            assert counts == {"body": 0, "validator": 0, "default": 0}


@pytest.mark.asyncio
@pytest.mark.parametrize(("depth", "available"), [(60, True), (61, False), (62, False)])
async def test_nested_result_available_only_when_lookup_and_duplicate_can_deliver(
    tmp_path, monkeypatch, depth, available
):
    async with sdk_wire(tmp_path, monkeypatch) as (runtime, counts, call):
        params = {
            "name": "receipt_tree",
            "arguments": {"depth": depth},
            "_meta": {META_KEY: options(runtime)},
        }
        first = (await call("tools/call", params, "first"))["result"]
        receipt = first["_meta"][META_KEY]
        lookup = (
            await call(
                "tools/call",
                {
                    "name": "get_execution_receipt",
                    "arguments": {
                        "action": "get",
                        "store_id": runtime.store.store_id,
                        "project_hash": PROJECT,
                        "receipt_id": receipt["receipt_id"],
                        "include_result": True,
                    },
                },
                "lookup",
            )
        )["result"]["structuredContent"]
        duplicate = (await call("tools/call", params, "duplicate"))["result"]

        tree = first["structuredContent"]["tree"]
        for _ in range(depth):
            (tree,) = tree
        assert tree == []
        assert first["isError"] is False
        assert receipt["status"] == "completed"
        assert receipt["result_available"] is available
        assert lookup["result_available"] is available
        assert duplicate["_meta"][META_KEY] == {**receipt, "replayed": True}
        if available:
            assert lookup["result"]["structuredContent"] == first["structuredContent"]
            assert duplicate["structuredContent"] == first["structuredContent"]
        else:
            assert receipt["result_unavailable_reason"] == "result_too_large"
            assert lookup["result"] is None
            assert duplicate["structuredContent"]["error"] == "receipt_result_unavailable"
        assert counts["body"] == 1


@pytest.mark.asyncio
async def test_actual_tasks_adapter_keeps_receipted_wait_on_ordinary_path(tmp_path, monkeypatch):
    # Given the actual installed wait-Tasks extension and an eligible public wait shape.
    async with sdk_wire(tmp_path, monkeypatch, tasks=True) as (runtime, counts, call):
        # When the extension-capable client explicitly requests a receipt.
        reply = await call(
            "tools/call",
            {
                "name": "get_test_job",
                "arguments": {
                    "job_id": "controlled-job",
                    "wait_timeout": 1,
                },
                "_meta": {
                    META_KEY: options(runtime),
                    "io.modelcontextprotocol/clientCapabilities": {
                        "extensions": {"io.modelcontextprotocol/tasks": {}},
                    },
                },
            },
        )
        # Then actual ordinary middleware/store/body run and no Task handle is returned.
        assert reply["result"]["resultType"] == "complete"
        assert reply["result"]["_meta"][META_KEY]["status"] == "completed"
        assert counts["body"] == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("tool_name", ["manage_scene", "scene_lifecycle"])
async def test_actual_scene_adapter_refuses_receipted_ask_before_body(
    tmp_path, monkeypatch, tool_name
):
    # Given the actual SceneLoadInputs adapter and an initial missing-path scene load.
    async with sdk_wire(tmp_path, monkeypatch, scene=True) as (runtime, counts, call):
        # When receipt protection would otherwise cross an interactive MRTR ask.
        reply = await call(
            "tools/call",
            {
                "name": tool_name,
                "arguments": {"action": "load"},
                "_meta": {META_KEY: options(runtime)},
            },
        )
        # Then the actual adapter refuses before controlled handler effects or input ask.
        assert reply["result"]["isError"] is True
        assert reply["result"]["content"] == [
            {"type": "text", "text": "execution_receipt_scene_input_unsupported"}
        ]
        assert counts["body"] == 0


def request():
    return Request(
        {
            "type": "http",
            "method": "POST",
            "path": "/api/command",
            "headers": [],
            "state": {AUTHENTICATED_LOCAL_STATE: True},
        }
    )


async def settle_task(task):
    if not task.done():
        task.cancel()
    await asyncio.wait_for(asyncio.gather(task, return_exceptions=True), timeout=watchdog_timeout())


@pytest.mark.asyncio
async def test_rest_route_and_historical_root_conflict_before_live_forward(tmp_path, monkeypatch):
    # Given a completed context-command with its exact historical root.
    monkeypatch.setattr(config, "http_remote_hosted", False)
    runtime = ExecutionReceipts(tmp_path / "receipts", private_root=True)
    await runtime.start()
    owner = ResponseOwner()
    token = response_owner.set(owner)
    calls = []

    async def forward(req):
        calls.append(await req.json())
        return JSONResponse({"success": True, "data": "original"}, status_code=201)

    body = {
        "type": "ping",
        "params": {},
        "unity_instance": PROJECT,
        "expected_project": {"root": str(tmp_path)},
        "execution": options(runtime),
    }
    try:
        original = await execute_receipted_rest(
            runtime, request(), body, "/api/context-command", forward
        )
        # When route or exact expected root changes while reusing the retained key.
        changed_root = {**body, "expected_project": {"root": str(tmp_path / "different")}}
        with pytest.raises(ReceiptConflict):
            await execute_receipted_rest(
                runtime, request(), changed_root, "/api/context-command", forward
            )
        plain = {key: value for key, value in body.items() if key != "expected_project"}
        with pytest.raises(ReceiptConflict):
            await execute_receipted_rest(runtime, request(), plain, "/api/command", forward)
        # Then neither conflicting contract reaches live selection/forwarding.
        assert original.status_code == 201
        assert len(calls) == 1
    finally:
        response_owner.reset(token)
        owner.release()
        runtime.close()


@pytest.mark.asyncio
async def test_real_worker_keeps_key_and_input_charge_after_wrapper_cancellation(
    tmp_path, monkeypatch
):
    # Given a real executor operation held behind a bounded explicit barrier.
    monkeypatch.setattr(config, "http_remote_hosted", False)
    runtime = ExecutionReceipts(tmp_path / "receipts", private_root=True)
    await runtime.start()
    delivery = ResponseOwner()
    token = response_owner.set(delivery)
    started, release = Event(), Event()
    settled = asyncio.Event()
    prepared = await runtime.prepare(
        options=ReceiptOptions.parse(options(runtime, retain=False)),
        surface="mcp-tool",
        name="ping",
        arguments={},
        semantic_context={},
        policy_params={},
        request=request(),
    )
    assert isinstance(prepared, PreparedExecution)
    prepared.memory.on_release.append(settled.set)

    def blocking():
        started.set()
        assert release.wait(watchdog_timeout())

    async def invoke():
        await owned_to_thread(blocking)
        return ToolResult(structured_content={"success": True})

    async def wrapper():
        try:
            return await prepared.execute(invoke)
        finally:
            prepared.close()

    task = asyncio.create_task(wrapper())
    try:
        assert await asyncio.to_thread(started.wait, watchdog_timeout())
        # When the public wrapper is cancelled while the actual worker remains blocked.
        task.cancel()
        with pytest.raises(asyncio.CancelledError):
            await task
        # Then UNKNOWN pins the key/store/input graph through real worker completion.
        assert runtime.store.active_count == 1
        assert prepared.memory.entries
        scope = prepared.authority.scope
        view = runtime.store.get(
            scope,
            store_id=runtime.store.store_id,
            idempotency_key=KEY,
            grants=prepared.authority.grants,
        )
        assert view.status == "unknown"
    finally:
        release.set()
        # The actual Future callback releases this exact memory owner.
        await await_signal(settled, "settled")
        response_owner.reset(token)
        delivery.release()
        runtime.close()
    assert prepared.memory.released


@pytest.mark.asyncio
async def test_weaker_and_retired_same_owner_cannot_retrieve_retained_output(tmp_path, monkeypatch):
    # Given one stable owner whose historical operation required edit+run.
    from services.execution_receipt_identity import ReceiptNotFound
    import transport.execution_receipts as module

    monkeypatch.setattr(config, "http_remote_hosted", True)
    state = {"permissions": frozenset({Permission.EDIT, Permission.RUN}), "retired": False}

    async def check():
        if state["retired"]:
            raise ReceiptNotFound("receipt_not_found")

    def check_now():
        if state["retired"]:
            raise ReceiptNotFound("receipt_not_found")

    async def lease():
        await check()
        return SimpleNamespace(
            user_id="owner",
            permissions=OperationGrants(state["permissions"], True),
            check=check,
            check_now=check_now,
        )

    monkeypatch.setattr(module, "require_credential_lease", lease)
    runtime = ExecutionReceipts(tmp_path / "receipts", private_root=True)
    await runtime.start()
    delivery = ResponseOwner()
    token = response_owner.set(delivery)
    try:
        prepared = await runtime.prepare(
            options=ReceiptOptions.parse(options(runtime)),
            surface="mcp-tool",
            name="custom",
            arguments={},
            semantic_context={},
            policy_params={},
            custom=True,
        )

        async def body():
            return ToolResult(structured_content={"private": "retained"})

        await prepared.execute(body)
        prepared.close()
        state["permissions"] = frozenset({Permission.READ})
        # When the same owner presents weaker or retired authority.
        with pytest.raises(ReceiptNotFound):
            await runtime.control(
                action="get",
                project_hash=PROJECT,
                store_id=runtime.store.store_id,
                receipt_id=None,
                idempotency_key=KEY,
                include_result=True,
            )
        state["retired"] = True
        with pytest.raises(ReceiptNotFound):
            await runtime.control(
                action="get",
                project_hash=PROJECT,
                store_id=runtime.store.store_id,
                receipt_id=None,
                idempotency_key=KEY,
                include_result=True,
            )
    finally:
        response_owner.reset(token)
        delivery.release()
        runtime.close()


@pytest.mark.asyncio
@pytest.mark.parametrize("deadline", [False, True])
async def test_cancel_during_real_admission_adopts_intent_without_entering_handler(
    tmp_path, monkeypatch, deadline
):
    # Given actual durable admission held in its owned journal thread.
    monkeypatch.setattr(config, "http_remote_hosted", False)
    runtime = ExecutionReceipts(tmp_path / "receipts", private_root=True)
    await runtime.start()
    delivery = ResponseOwner()
    token = response_owner.set(delivery)
    entered, release = Event(), Event()
    actual_admit = ExecutionReceiptStore.admit

    def blocked_admit(store, *args, **kwargs):
        entered.set()
        assert release.wait(watchdog_timeout())
        return actual_admit(store, *args, **kwargs)

    monkeypatch.setattr(ExecutionReceiptStore, "admit", blocked_admit)
    prepared = await runtime.prepare(
        options=ReceiptOptions.parse(options(runtime, retain=False)),
        surface="mcp-tool",
        name="ping",
        arguments={},
        semantic_context={},
        policy_params={},
        request=request(),
    )
    effects = []
    guard = asyncio.timeout(None)

    async def body():
        effects.append("must-not-run-before-first-await")
        return ToolResult(structured_content={"success": True})

    async def invoke():
        try:
            if deadline:
                async with guard:
                    return await prepared.execute(body)
            return await prepared.execute(body)
        finally:
            prepared.close()

    task = asyncio.create_task(invoke())
    try:
        assert await asyncio.to_thread(entered.wait, watchdog_timeout())
        # When cancellation precedes admission return, including a non-yielding body.
        if deadline:
            guard.reschedule(asyncio.get_running_loop().time())
            async with asyncio.timeout(watchdog_timeout()):
                while not task.cancelling():
                    await asyncio.sleep(0)
        else:
            task.cancel()
        assert runtime.io_owners == 1 and not task.done()
        release.set()
        with pytest.raises(TimeoutError if deadline else asyncio.CancelledError):
            await asyncio.wait_for(task, timeout=watchdog_timeout())
        # Then the adopted intent settles as not_dispatched with no orphan wrapper.
        assert effects == []
        assert runtime.io_owners == 0
        assert task.cancelling() == (0 if deadline else 1)
        assert runtime.store.active_count == 0
        view = runtime.store.get(
            prepared.authority.scope,
            store_id=runtime.store.store_id,
            idempotency_key=KEY,
            grants=prepared.authority.grants,
        )
        assert view.status == "not_dispatched"
    finally:
        release.set()
        await settle_task(task)
        response_owner.reset(token)
        delivery.release()
        runtime.close()
    assert runtime.store is None


@pytest.mark.asyncio
@pytest.mark.parametrize("protocol", ["2025-11-25", "2026-07-28"])
async def test_sdk_deadline_during_receipt_admission_returns_canonical_timeout(
    tmp_path, monkeypatch, protocol
):
    from transport.plugin_hub import PluginHub, http_request_budget

    # Given the real SDK wire and middleware deadline owning a durable admission.
    entered, release = Event(), Event()
    observed = []
    actual_selected = UnityInstanceMiddleware._call_selected_tool
    actual_admit = ExecutionReceiptStore.admit

    async def observe_selected(middleware, *args, **kwargs):
        budget = http_request_budget.get()
        assert budget is not None
        observed.append((budget.scope, asyncio.current_task()))
        return await actual_selected(middleware, *args, **kwargs)

    async def sessions(**kwargs):
        return SimpleNamespace(sessions={})

    def blocked_admit(store, *args, **kwargs):
        entered.set()
        assert release.wait(watchdog_timeout())
        return actual_admit(store, *args, **kwargs)

    async with sdk_wire(tmp_path, monkeypatch, protocol) as (runtime, counts, call):
        monkeypatch.setattr(config, "transport_mode", "http")
        monkeypatch.setattr(PluginHub, "is_configured", lambda: True)
        monkeypatch.setattr(PluginHub, "get_sessions", sessions)
        monkeypatch.setattr(UnityInstanceMiddleware, "_call_selected_tool", observe_selected)
        monkeypatch.setattr(ExecutionReceiptStore, "admit", blocked_admit)
        task = asyncio.create_task(
            call(
                "tools/call",
                {
                    "name": "receipt_exercise",
                    "arguments": {"checked": 4},
                    "_meta": {META_KEY: options(runtime, retain=False)},
                },
                "deadline",
            )
        )
        try:
            assert await asyncio.to_thread(entered.wait, watchdog_timeout())
            # When that exact production deadline expires before the commit returns.
            guard, owner = observed[0]
            guard.reschedule(asyncio.get_running_loop().time())
            async with asyncio.timeout(watchdog_timeout()):
                while not owner.cancelling():
                    await asyncio.sleep(0)
                assert runtime.io_owners == 1 and not task.done()
                release.set()
                reply = await task
            # Then timeout conversion survives the wire and no handler instruction ran.
            result = reply["result"]
            assert result["isError"] is True
            assert result["structuredContent"]["data"]["reason"] == "command_deadline_exceeded"
            assert result["structuredContent"]["data"]["command"] == "receipt_exercise"
            assert counts == {"body": 0, "validator": 0, "default": 0}
            assert guard.expired() and owner.cancelling() == 0
            assert runtime.io_owners == runtime.store.active_count == 0
            view = runtime.store.get(
                (await runtime.authority(PROJECT, request=request())).scope,
                store_id=runtime.store.store_id,
                idempotency_key=KEY,
                grants=frozenset(p.value for p in Permission),
            )
            assert view.status == "not_dispatched"
        finally:
            release.set()
            await settle_task(task)


@pytest.mark.asyncio
async def test_native_journal_wait_keeps_owner_loop_live_and_cancel_prevents_send(
    tmp_path, monkeypatch
):
    # Given actual receipt native journaling blocked in an owned thread.
    monkeypatch.setattr(config, "http_remote_hosted", False)
    runtime = ExecutionReceipts(tmp_path / "receipts", private_root=True)
    await runtime.start()
    delivery = ResponseOwner()
    token = response_owner.set(delivery)
    prepared = await runtime.prepare(
        options=ReceiptOptions.parse(options(runtime, retain=False)),
        surface="mcp-tool",
        name="ping",
        arguments={},
        semantic_context={},
        policy_params={},
        request=request(),
    )
    writing, release = Event(), Event()
    original_write = runtime.store._files.write
    armed = False

    def blocked_write(*args):
        if armed:
            writing.set()
            assert release.wait(watchdog_timeout())
        return original_write(*args)

    monkeypatch.setattr(runtime.store._files, "write", blocked_write)
    sends = []

    async def body():
        nonlocal armed
        armed = True
        owner = execution_owner.get()
        await owner.native_async(
            "ping",
            {},
            custom=False,
            kind="http",
            attempt_id="attempt-1",
            session_id="owned-session",
            generation="generation-1",
            project_hash=PROJECT,
        )
        owner.dispatch_started(
            kind="http",
            attempt_id="attempt-1",
            session_id="owned-session",
            generation="generation-1",
        )
        sends.append("native-send-boundary")
        return ToolResult(structured_content={"success": True})

    async def invoke():
        try:
            return await prepared.execute(body)
        finally:
            prepared.close()

    task = asyncio.create_task(invoke())
    try:
        assert await asyncio.to_thread(writing.wait, watchdog_timeout())
        # When the wrapper is cancelled while another owner-loop task still progresses.
        task.cancel()
        progress = asyncio.Event()
        asyncio.get_running_loop().call_soon(progress.set)
        await await_signal(progress, "progress")
        assert runtime.store.active_count == 1
        release.set()
        with pytest.raises(asyncio.CancelledError):
            await asyncio.wait_for(task, timeout=watchdog_timeout())
        # Then no native boundary is reached, and the durable uncertainty never resends.
        assert sends == []
        view = runtime.store.get(
            prepared.authority.scope,
            store_id=runtime.store.store_id,
            idempotency_key=KEY,
            grants=prepared.authority.grants,
        )
        assert view.status == "unknown"
        assert not any(attempt.dispatched for attempt in view.attempts)
    finally:
        release.set()
        await settle_task(task)
        response_owner.reset(token)
        delivery.release()
        runtime.close()


@pytest.mark.asyncio
async def test_full_pin_budget_still_stops_dispatch_before_async_final_commit(
    tmp_path, monkeypatch
):
    # Given 64 explicitly held ownership capabilities and a gated actual final write.
    monkeypatch.setattr(config, "http_remote_hosted", False)
    runtime = ExecutionReceipts(tmp_path / "receipts", private_root=True)
    await runtime.start()
    delivery = ResponseOwner()
    token = response_owner.set(delivery)
    prepared = await runtime.prepare(
        options=ReceiptOptions.parse(options(runtime, retain=False)),
        surface="mcp-tool",
        name="ping",
        arguments={},
        semantic_context={},
        policy_params={},
        request=request(),
    )
    writing, release = Event(), Event()
    original_write = runtime.store._files.write
    pins = []
    armed = False

    def blocked_write(*args):
        if armed:
            writing.set()
            assert release.wait(watchdog_timeout())
        return original_write(*args)

    monkeypatch.setattr(runtime.store._files, "write", blocked_write)

    async def body():
        nonlocal armed
        pins.extend(prepared.acquire_worker() for _ in range(64))
        armed = True
        return ToolResult(structured_content={"success": True})

    async def invoke():
        try:
            return await prepared.execute(body)
        finally:
            prepared.close()

    task = asyncio.create_task(invoke())
    try:
        assert await asyncio.to_thread(writing.wait, watchdog_timeout())
        # When finalization cannot acquire its additional native pin.
        assert not task.done()
        assert prepared.stopping
        with pytest.raises(ReceiptUnavailable):
            prepared.dispatch_started(
                kind="http", attempt_id="late", session_id="owned", generation="generation"
            )
        # Then the owner loop remains live and no new dispatch can bypass stopping.
        release.set()
        result = await asyncio.wait_for(task, timeout=watchdog_timeout())
        assert result.meta[META_KEY]["status"] == "completed"
        assert runtime.store.active_count == 1
    finally:
        release.set()
        await settle_task(task)
        for pin in pins:
            pin.close()
        response_owner.reset(token)
        delivery.release()
        runtime.close()
    assert prepared.memory.released


@pytest.mark.asyncio
async def test_discarded_core01_unknown_remains_unknown_in_public_receipt(tmp_path, monkeypatch):
    # Given a wrapper that observes native uncertainty but returns its own success body.
    monkeypatch.setattr(config, "http_remote_hosted", False)
    runtime = ExecutionReceipts(tmp_path / "receipts", private_root=True)
    await runtime.start()
    delivery = ResponseOwner()
    token = response_owner.set(delivery)
    prepared = await runtime.prepare(
        options=ReceiptOptions.parse(options(runtime)),
        surface="mcp-tool",
        name="ping",
        arguments={},
        semantic_context={},
        policy_params={},
        request=request(),
    )

    async def body():
        observe_native_result({"success": False, "data": {"reason": "outcome_unknown"}})
        return ToolResult(structured_content={"success": True, "wrapper": "observed"})

    try:
        # When the ordinary final response hides that internal native failure.
        result = await prepared.execute(body)
        # Then original application output stays intact but execution remains UNKNOWN.
        assert result.structured_content["success"] is True
        assert result.meta[META_KEY]["status"] == "unknown"
        assert result.meta[META_KEY]["result_available"] is False
    finally:
        prepared.close()
        response_owner.reset(token)
        delivery.release()
        runtime.close()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "seam",
    [
        "hub-timeout",
        "hub-permission",
        "hub-authentication",
        "transport-authentication",
        "transport-exception",
        "transport-response-limit",
    ],
)
async def test_outer_transport_unknown_cannot_be_hidden_by_handler(tmp_path, monkeypatch, seam):
    # Given a real receipt around an actual outer transport error-construction path.
    import transport.plugin_hub as hub_module
    import transport.unity_transport as transport_module
    from services.credential_lease import CredentialLeaseError
    from services.operation_permissions import OperationPermissionError

    monkeypatch.setattr(config, "http_remote_hosted", False)
    runtime = ExecutionReceipts(tmp_path / "receipts", private_root=True)
    await runtime.start()
    delivery = ResponseOwner()
    token = response_owner.set(delivery)
    prepared = await runtime.prepare(
        options=ReceiptOptions.parse(options(runtime)),
        surface="mcp-tool",
        name="ping",
        arguments={},
        semantic_context={},
        policy_params={},
        request=request(),
    )

    async def body():
        if seam.startswith("hub-"):
            errors = {
                "hub-timeout": TimeoutError,
                "hub-permission": OperationPermissionError,
                "hub-authentication": CredentialLeaseError,
            }

            async def fail_after_dispatch(*args, **kwargs):
                kwargs["budget"].dispatched = True
                raise errors[seam]()

            monkeypatch.setattr(
                hub_module.PluginHub, "_send_command_for_instance", fail_after_dispatch
            )
            result = await hub_module.PluginHub.send_command_for_instance(
                "Controlled@" + PROJECT, "ping", {}
            )
        else:
            monkeypatch.setattr(config, "transport_mode", "http")
            monkeypatch.setattr(config, "http_remote_hosted", True)

            async def ended():
                if seam == "transport-response-limit":
                    return
                raise CredentialLeaseError()

            async def authority(user_id):
                return SimpleNamespace(user_id="controlled", check=ended)

            async def returned(*args, **kwargs):
                if seam == "transport-exception":
                    raise RuntimeError("controlled outer failure")
                if seam == "transport-response-limit":
                    return {"success": True, "data": {"invalid": float("nan")}}
                return {"success": True, "data": {}}

            monkeypatch.setattr(transport_module, "require_credential_lease", authority)
            monkeypatch.setattr(hub_module.PluginHub, "send_command_for_instance", returned)
            result = await transport_module.send_with_unity_instance(
                None,
                "Controlled@" + PROJECT,
                "execute_code" if seam == "transport-response-limit" else "ping",
                {},
            )
        data = result.data if hasattr(result, "data") else result["data"]
        if seam == "transport-response-limit":
            assert data["reason"] == "response_payload_limit"
            assert data["retry_safe"] is False
        else:
            assert data["reason"] == "outcome_unknown"
        # When the application handles that canonical error and supplies its own body.
        return ToolResult(structured_content={"success": True})

    try:
        result = await prepared.execute(body)
        # Then the public body cannot upgrade known execution uncertainty to completion.
        assert result.structured_content["success"] is True
        assert result.meta[META_KEY]["status"] == "unknown"
        assert result.meta[META_KEY]["result_available"] is False
    finally:
        prepared.close()
        response_owner.reset(token)
        delivery.release()
        runtime.close()


@pytest.mark.asyncio
async def test_duplicate_metadata_decode_refuses_before_lookup_when_memory_full(
    tmp_path, monkeypatch
):
    # Given a real completed key and room for its tiny request, but not metadata decode.
    import transport.execution_receipts as module
    from models.response_limits import MAX_RESPONSE_RETAINED_BYTES, response_size

    monkeypatch.setattr(config, "http_remote_hosted", False)
    runtime = ExecutionReceipts(tmp_path / "receipts", private_root=True)
    await runtime.start()
    initial_owner = ResponseOwner()
    token = response_owner.set(initial_owner)
    opts = ReceiptOptions.parse(options(runtime, retain=False))
    prepared = await runtime.prepare(
        options=opts,
        surface="mcp-tool",
        name="ping",
        arguments={},
        semantic_context={},
        policy_params={},
        request=request(),
    )

    async def body():
        return ToolResult(structured_content={"success": True})

    await prepared.execute(body)
    prepared.close()
    initial_owner.release()
    delivery, filler = ResponseOwner(), ResponseOwner()
    response_owner.set(delivery)
    charge = response_size({"arguments": {}, "context": {}})
    assert charge is not None
    module._working.reserve(MAX_RESPONSE_RETAINED_BYTES - charge - 1, filler)
    calls = []
    original = runtime.store.lookup

    def observed_lookup(*args, **kwargs):
        calls.append("lookup")
        return original(*args, **kwargs)

    monkeypatch.setattr(runtime.store, "lookup", observed_lookup)
    try:
        # When the same tiny request would require historical metadata read/decode.
        with pytest.raises(ReceiptUnavailable, match="execution_receipt_working_capacity"):
            await runtime.prepare(
                options=opts,
                surface="mcp-tool",
                name="ping",
                arguments={},
                semantic_context={},
                policy_params={},
                request=request(),
            )
        # Then admission refuses before the stored lookup graph is allocated.
        assert calls == []
    finally:
        filler.release()
        delivery.release()
        response_owner.reset(token)
        runtime.close()


@pytest.mark.asyncio
@pytest.mark.parametrize("protocol", ["2025-11-25", "2026-07-28"])
async def test_focused_scene_operation_is_receipted_and_replayed_once(
    tmp_path, monkeypatch, protocol
):
    async with sdk_wire(tmp_path, monkeypatch, protocol) as (runtime, counts, call):
        params = {
            "name": "scene_lifecycle",
            "arguments": {"action": "load", "path": "Assets/Scenes/A.unity"},
            "_meta": {META_KEY: options(runtime)},
        }
        first = (await call("tools/call", params, "focused-first"))["result"]
        replay = (await call("tools/call", params, "focused-replay"))["result"]
        assert first["structuredContent"] == {"action": "load", "path": "Assets/Scenes/A.unity"}
        assert replay["structuredContent"] == first["structuredContent"]
        assert first["_meta"][META_KEY]["status"] == "completed"
        assert counts["body"] == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("protocol", ["2025-11-25", "2026-07-28"])
async def test_native_failure_is_stored_and_replayed_without_reexecution(
    tmp_path, monkeypatch, protocol
):
    # Given a real SDK endpoint and private ledger receiving a native failure envelope.
    async with sdk_wire(tmp_path, monkeypatch, protocol) as (runtime, counts, call):
        params = {
            "name": "receipt_exercise",
            "arguments": {"checked": 4, "native_failure": True},
            "_meta": {META_KEY: options(runtime)},
        }
        # When a retained result is returned, replayed and retrieved from the durable store.
        first = await call("tools/call", params, "first")
        replay = await call("tools/call", params, "replay")
        rid = first["result"]["_meta"][META_KEY]["receipt_id"]
        lookup = await call(
            "tools/call",
            {
                "name": "get_execution_receipt",
                "arguments": {
                    "action": "get",
                    "store_id": runtime.store.store_id,
                    "project_hash": PROJECT,
                    "receipt_id": rid,
                    "include_result": True,
                },
            },
            "lookup",
        )
        # Then every representation retains failure and the application ran only once.
        assert first["result"]["isError"] is True
        assert replay["result"]["isError"] is True
        stored = lookup["result"]["structuredContent"]["result"]
        assert stored["isError"] is True
        assert stored["structuredContent"]["code"] == "native_refused"
        assert counts["body"] == 1


@pytest.mark.parametrize("phase", [1, 2, 3, 4, 5])
@pytest.mark.asyncio
async def test_rest_disconnect_after_observation_preserves_replay(tmp_path, monkeypatch, phase):
    import transport.execution_receipts as module

    monkeypatch.setattr(config, "http_remote_hosted", False)
    runtime = ExecutionReceipts(tmp_path / "receipts", private_root=True)
    await runtime.start()
    owner = ResponseOwner()
    token = response_owner.set(owner)
    body = {"type": "ping", "params": {}, "unity_instance": PROJECT, "execution": options(runtime)}
    seen = asyncio.Event()
    release = asyncio.Event()
    calls = 0
    observed = 0
    worker = module.response_work

    async def forward(req):
        nonlocal calls
        calls += 1
        from transport.http_routes import _command_response

        return await _command_response({"success": True, "data": "retained" + "x" * 131072})

    async def hold(operation, *, large):
        nonlocal observed
        result = await worker(operation, large=large)
        if calls:
            observed += 1
            if observed == phase:
                seen.set()
                await release.wait()
        return result

    monkeypatch.setattr(module, "response_work", hold)
    import threading

    constructors = []
    loop_owner = threading.get_ident()
    original_init = module.ToolResult.__init__

    def observe_build(self, *args, **kwargs):
        if "http_status" in (kwargs.get("structured_content") or {}):
            constructors.append(threading.get_ident())
        original_init(self, *args, **kwargs)

    monkeypatch.setattr(module.ToolResult, "__init__", observe_build)

    def run():
        return execute_receipted_rest(runtime, request(), body, "/api/command", forward)

    task = asyncio.create_task(run())
    try:
        await await_signal(seen, "observed")
        task.cancel()
        await asyncio.sleep(0)
        task.cancel()
        release.set()
        with pytest.raises(asyncio.CancelledError):
            await task
        result = await run()
        assert result.status_code == 200 and b"retained" in result.body
        assert constructors and loop_owner not in constructors
        assert calls == 1
    finally:
        release.set()
        response_owner.reset(token)
        owner.release()
        runtime.close()

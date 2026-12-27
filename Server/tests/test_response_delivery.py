"""Client-sized responses retain the complete operation result for bounded reads."""

import base64
from functools import wraps
import hashlib
import inspect
import json
from types import SimpleNamespace

import pytest
from fastmcp import Client, Context, FastMCP
from fastmcp.tools import ToolResult
from fastmcp.exceptions import ToolError
from mcp_types import TextContent

from services.response_delivery import ResponseAuthority, ResponseScope, ResponseStore
from services.tools.read_response import read_response
from services.response_delivery import response_store
from transport.response_limit_middleware import ResponseLimitMiddleware
from transport.unity_instance_middleware import UnityInstanceMiddleware
from utils.retained_response import assemble_response


def register_isolated(server, handler):
    # FastMCP injects Context by rewriting the registered function's
    # signature. Other tests still bind the original positional arguments.
    @wraps(handler)
    async def isolated(*args, **kwargs):
        return await handler(*args, **kwargs)

    server.tool(isolated)


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["2026-07-28", "legacy"])
@pytest.mark.parametrize(
    "value", ["한글🌏" * 3600, 'a"\\\n' * 6000, "x" * 30000], ids=["utf8", "escaped", "ascii"]
)
async def test_interactive_execution_is_recoverable_within_the_transcript_limit(
    monkeypatch, mode, value
):
    from services.tools import execute_code as tool

    calls = []

    async def send(_sender, _instance, command, params):
        calls.append((command, params))
        return {"success": True, "data": {"result": value}}

    async def selected(_ctx):
        return None

    monkeypatch.setattr(tool, "send_with_unity_instance", send)
    monkeypatch.setattr(tool, "get_unity_instance_from_context", selected)
    server = FastMCP("interactive-delivery")
    server.add_middleware(ResponseLimitMiddleware())
    register_isolated(server, tool.execute_code)
    register_isolated(server, read_response)

    def check_size(result):
        wire = {
            "content": [item.model_dump(mode="json", exclude_none=True) for item in result.content],
            "structuredContent": result.structured_content,
            "isError": result.is_error,
            "_meta": result.meta,
        }
        assert len(json.dumps(wire, ensure_ascii=False).encode()) < 65536

    async with Client(server, mode=mode, cache=False) as client:
        params = {"action": "execute", "code": "return 1;"}
        reply = await client.call_tool("execute_code", params)
        check_size(reply)
        summary = reply.structured_content
        handle = summary["delivery"]
        assert handle["state"] == "retained" and summary["success"]
        assert summary["preview"] == value[:512]
        assert handle["page_bytes"] == 16384
        assembled = await assemble_response(client.call_tool, handle)
        assert assembled["structuredContent"]["data"]["result"] == value
        for encoding in ["text", "base64"]:
            offset = 0
            chunks = []
            while offset is not None:
                page = await client.call_tool(
                    "read_response",
                    {"response_id": handle["response_id"], "offset": offset, "format": encoding},
                )
                check_size(page)
                row = page.structured_content["data"]
                assert row["offset"] == offset
                chunks.append(
                    row["text"].encode()
                    if encoding == "text"
                    else base64.b64decode(row["data_base64"])
                )
                offset = row["next_offset"]
            raw = b"".join(chunks)
            assert hashlib.sha256(raw).hexdigest() == handle["sha256"]
            assert json.loads(raw) == assembled
        assert len(calls) == 1
        inline = await client.call_tool("execute_code", {**params, "response_mode": "inline"})
        assert inline.structured_content["data"]["result"] == value
        assert "response_mode" not in calls[-1][1]


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["2026-07-28", "legacy"])
@pytest.mark.parametrize("mirrored_overflow", [False, True])
async def test_batch_with_execution_is_recoverable_without_resending(
    monkeypatch, mode, mirrored_overflow
):
    from services.tools import batch_execute as tool

    from transport.response_limit_middleware import MAX_RESPONSE_BYTES as original_limit

    if mirrored_overflow:
        monkeypatch.setattr("transport.response_limit_middleware.MAX_RESPONSE_BYTES", 32768 + 60000)
    value = "x" * 34000
    calls = []

    async def selected(*args, **kwargs):
        return None

    async def send(_sender, _instance, command, params, **kwargs):
        calls.append((command, params))
        return {
            "success": True,
            "data": {
                "results": [
                    {
                        "tool": params["commands"][0]["tool"],
                        "callSucceeded": True,
                        "result": {"success": True, "data": {"result": value}},
                    }
                ]
            },
        }

    monkeypatch.setattr(tool, "send_with_unity_instance", send)
    monkeypatch.setattr(tool, "get_unity_instance_from_context", selected)
    monkeypatch.setattr(tool, "_get_max_commands_from_editor_state", selected)
    server = FastMCP("batch-delivery")
    server.add_middleware(ResponseLimitMiddleware())
    signature = inspect.signature(tool.batch_execute)
    register_isolated(server, tool.batch_execute)
    assert inspect.signature(tool.batch_execute) == signature
    register_isolated(server, read_response)

    async with Client(server, mode=mode, cache=False) as client:
        commands = [{"tool": "execute_code", "params": {"action": "execute", "code": "return 1;"}}]
        reply = await client.call_tool("batch_execute", {"commands": commands})
        handle = reply.structured_content["delivery"]
        assert handle["state"] == "retained"
        assert len(json.dumps(reply.structured_content).encode()) < 65536
        assembled = await assemble_response(client.call_tool, handle)
        row = assembled["structuredContent"]["data"]["results"][0]
        assert row["result"]["data"]["result"] == value
        assert len(calls) == 1 and calls[0][1]["commands"] == commands
        ordinary = await client.call_tool(
            "batch_execute", {"commands": [{"tool": "get_editor_state"}]}
        )
        if mirrored_overflow:
            # The fake returns the same oversized graph to this ordinary
            # batch too. Remove the synthetic limit before reading its
            # normal (larger, base64-encoded) pages.
            page = ordinary.structured_content
            assert "next_call" not in page
            monkeypatch.setattr(
                "transport.response_limit_middleware.MAX_RESPONSE_BYTES", original_limit
            )
            stored = await assemble_response(client.call_tool, page["delivery"])
            expected = assembled["structuredContent"]
            expected["data"]["results"][0]["tool"] = "get_editor_state"
            assert stored["structuredContent"] == expected
        else:
            assert "delivery" not in ordinary.structured_content


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["2026-07-28", "legacy"])
async def test_oversized_mirrored_text_keeps_original_structured_result(monkeypatch, mode):
    from services.tools import execute_code as tool

    monkeypatch.setattr("transport.response_limit_middleware.MAX_RESPONSE_BYTES", 32768 + 110000)
    calls = []
    value = '🌎"\\\n' * 8100

    async def send(*args, **kwargs):
        calls.append(1)
        return {"success": True, "message": "ok", "data": {"result": value, "nullable": None}}

    async def selected(ctx):
        return None

    monkeypatch.setattr(tool, "send_with_unity_instance", send)
    monkeypatch.setattr(tool, "get_unity_instance_from_context", selected)
    server = FastMCP("single-projection")
    server.add_middleware(ResponseLimitMiddleware())
    register_isolated(server, tool.execute_code)
    register_isolated(server, read_response)
    async with Client(server, mode=mode, cache=False) as client:
        reply = await client.call_tool(
            "execute_code", {"action": "execute", "code": "return 1;"}, raise_on_error=False
        )
        assert not reply.is_error
        summary = reply.structured_content
        assert summary["success"] and summary["preview"] == value[:512]
        original = await assemble_response(client.call_tool, summary["delivery"])
        assert original["structuredContent"] == {
            "success": True,
            "message": "ok",
            "data": {"result": value, "nullable": None},
        }
        assert "structuredContent" in original["content"][0]["text"]
        assert len(calls) == 1


@pytest.mark.parametrize("variant", ["different", "annotated", "extra", "oversized", "multiple"])
def test_overflow_never_discards_independent_content_or_bypasses_limits(monkeypatch, variant):
    monkeypatch.setattr("transport.response_limit_middleware.MAX_RESPONSE_BYTES", 32768 + 90000)
    data = {"success": True, "data": {"result": "x" * (91000 if variant == "oversized" else 68000)}}
    result = ToolResult(content=data, structured_content=data)
    if variant == "different":
        result.content[0].text += "!"
    if variant == "annotated":
        result.content[0].meta = {"owner": "original"}
    if variant == "extra":
        result.content[0] = TextContent(
            type="text", text=result.content[0].text, annotations={"priority": 1}
        )
    if variant == "multiple":
        result.content.append(TextContent(type="text", text="additional evidence"))
    checked = ResponseLimitMiddleware().admit_tool_result(result, compact=True)
    assert (
        checked.is_error
        and checked.structured_content["data"]["reason"] == "response_payload_limit"
    )


def test_compact_burst_keeps_all_handles_and_rejects_mid_character_reads():
    store = ResponseStore()
    grants = authority()
    handles = [store.put(("한" + str(n)).encode(), grants, compact=True) for n in range(32)]
    assert all(handles)
    assert store.put(b"overflow", grants, compact=True) is None
    assert store.put(b"ordinary", grants) is not None
    first = handles[0]["response_id"]
    with pytest.raises(ValueError):
        store.read(first, grants, offset=1, text=True)
    assert store.read(first, grants, text=True)["text"] == "한0"
    assert store.read(first, authority(owner="other"), text=True) is None


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["2026-07-28", "legacy"])
@pytest.mark.parametrize(
    "text", ["x" * (8 * 1024 * 1024), "한" * (3 * 1024 * 1024)], ids=["ascii", "unicode"]
)
async def test_oversized_mutation_runs_once_and_all_bytes_can_be_read(mode, text):
    server = FastMCP("bounded-delivery")
    server.add_middleware(ResponseLimitMiddleware())
    executions = 0

    @server.tool
    def mutation() -> ToolResult:
        nonlocal executions
        executions += 1
        return ToolResult(content=[TextContent(text=text)])

    register_isolated(server, read_response)
    async with Client(server, mode=mode, cache=False) as client:
        result = await client.call_tool("mutation", {})
        summary = result.structured_content
        assert summary["delivery"]["state"] == "retained"
        assert result.is_error is False
        handle = summary["delivery"]
        offset = 0
        chunks = []
        while offset is not None:
            page = await client.call_tool(
                "read_response", {"response_id": handle["response_id"], "offset": offset}
            )
            data = page.structured_content["data"]
            chunk = base64.b64decode(data["data_base64"], validate=True)
            assert len(chunk) <= 256 * 1024
            chunks.append(chunk)
            offset = data["next_offset"]
        raw = b"".join(chunks)
        assert hashlib.sha256(raw).hexdigest() == handle["sha256"]
        assert json.loads(raw)["content"][0]["text"] == text
        assembled = await assemble_response(
            client.call_tool, handle, max_bytes=16 * 1024 * 1024, max_pages=64, fields=["content"]
        )
        assert assembled["content"][0]["text"] == text
        released = await client.call_tool(
            "read_response", {"response_id": handle["response_id"], "release": True}
        )
        assert released.structured_content["data"]["state"] == "released"
        missing = await client.call_tool(
            "read_response", {"response_id": handle["response_id"]}, raise_on_error=False
        )
        assert missing.is_error
        assert missing.structured_content["error"] == "response_not_found"
    assert executions == 1


def authority(owner="alice", project="project", session="session", grants=("read", "edit")):
    return ResponseAuthority(ResponseScope(owner, project, session), frozenset(grants))


def test_artifacts_are_scope_and_grant_isolated_and_expire_without_sliding():
    clock = [100.0]
    store = ResponseStore(clock=lambda: clock[0])
    original = authority()
    handle = store.put(b"complete", original)
    assert handle is not None
    response_id = handle["response_id"]
    for foreign in (
        authority(owner="bob"),
        authority(project="other"),
        authority(session="other"),
        authority(grants=("read",)),
    ):
        assert store.read(response_id, foreign) is None
        assert store.release(response_id, foreign) is False
    clock[0] = 699.0
    assert store.read(response_id, original)["data_base64"] == "Y29tcGxldGU="
    clock[0] = 700.0
    assert store.read(response_id, original) is None
    assert store.retained_bytes == 0


def test_capacity_does_not_evict_an_existing_result_or_admit_unbounded_pages():
    store = ResponseStore(max_bytes=10)
    first = store.put(b"123456", authority())
    assert store.put(b"abcdef", authority()) is None
    assert store.read(first["response_id"], authority())["total_bytes"] == 6
    with pytest.raises(ValueError, match="offset"):
        store.read(first["response_id"], authority(), offset=7)
    assert store.release(first["response_id"], authority())
    assert store.retained_bytes == 0


@pytest.mark.asyncio
@pytest.mark.parametrize("success", [True, False])
@pytest.mark.parametrize("wrapped", [True, False])
async def test_retention_refusal_preserves_outcome_and_receipt_without_retry(
    monkeypatch, success, wrapped
):
    import transport.response_delivery as delivery

    server = FastMCP("cache-full-outcome")
    server.add_middleware(ResponseLimitMiddleware())
    monkeypatch.setattr(delivery, "response_store", lambda _server: ResponseStore(max_bytes=1))
    calls = []
    receipt = {"receipt_id": "a" * 32, "status": "SUCCEEDED" if success else "UNKNOWN"}

    @server.tool
    def mutation() -> ToolResult:
        calls.append(1)
        evidence = {
            "reason": "observed" if success else "outcome_unknown",
            "command_id": "native-id",
        }
        outcome = {"success": success, "status": "done" if success else "unknown", "data": evidence}
        meta = {"io.github.ykh09242.unity-mcp/execution": receipt}
        if wrapped:
            meta["fastmcp"] = {"wrap_result": True}
        return ToolResult(
            content=[TextContent(text="x" * (8 * 1024 * 1024))],
            structured_content={"result": outcome} if wrapped else outcome,
            meta=meta,
        )

    async with Client(server, cache=False) as client:
        result = await client.call_tool("mutation", {}, raise_on_error=False)
    assert calls == [1]
    assert result.is_error is (not success)
    assert result.structured_content["success"] is success
    assert result.structured_content["data"]["command_id"] == "native-id"
    assert result.structured_content["data"]["reason"] == (
        "observed" if success else "outcome_unknown"
    )
    assert result.structured_content["delivery"]["state"] == "unavailable"
    assert result.structured_content["delivery"]["retry_safe"] is False
    assert result.meta["io.github.ykh09242.unity-mcp/execution"] == receipt


@pytest.mark.asyncio
async def test_legacy_handle_cannot_be_read_from_another_session():
    server = FastMCP("isolated-legacy-results")
    server.add_middleware(ResponseLimitMiddleware())

    @server.tool
    def pressure() -> ToolResult:
        return ToolResult(content=[TextContent(text="x" * (8 * 1024 * 1024))])

    register_isolated(server, read_response)
    async with Client(server, mode="legacy", cache=False) as original:
        result = await original.call_tool("pressure", {})
        handle = result.structured_content["delivery"]
        async with Client(server, mode="legacy", cache=False) as foreign:
            denied = await foreign.call_tool(
                "read_response", {"response_id": handle["response_id"]}, raise_on_error=False
            )
            assert denied.structured_content["error"] == "response_not_found"
        page = await original.call_tool("read_response", {"response_id": handle["response_id"]})
        assert page.structured_content["success"] is True
    assert response_store(server).retained_bytes > 0


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["2026-07-28", "legacy"])
async def test_exact_artifact_selector_recovers_after_disconnect_without_routing(mode, monkeypatch):
    from core.config import config
    from services.registry.operation_invocation import wrap_tool
    from transport.response_delivery import capture_response_delivery, retained_response

    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(config, "transport_mode", "http")
    one = "First@0123456789abcdef"
    two = "Second@fedcba9876543210"
    editors = [
        SimpleNamespace(id=name, hash=name.split("@")[1], port=port)
        for name, port in ((one, 6401), (two, 6402))
    ]
    middleware = UnityInstanceMiddleware()
    discoveries = []

    async def discover(ctx):
        discoveries.append(tuple(editors))
        return editors

    monkeypatch.setattr(middleware, "_discover_instances", discover)
    server = FastMCP("project-retained-output")
    server.add_middleware(ResponseLimitMiddleware())
    server.add_middleware(middleware)
    server.tool(name="read_response")(wrap_tool(read_response, "read_response", None))
    original = {"details": "x" * 300_000}
    executions = []

    @server.tool
    async def execute_code(ctx: Context) -> dict:
        assert await ctx.get_state("unity_instance") == one
        return {"success": True, "data": {"result": "y" * 40000}}

    @server.tool
    async def retain(ctx: Context) -> dict:
        executions.append(await ctx.get_state("unity_instance"))
        return retained_response(original, await capture_response_delivery(ctx))

    @server.tool
    async def select(ctx: Context) -> str:
        selected = await ctx.get_state("unity_instance")
        await middleware.set_active_instance(ctx, selected)
        return selected

    @server.tool
    async def selected(ctx: Context) -> str:
        return await middleware.get_active_instance(ctx) or "none"

    async with Client(server, mode=mode, cache=False) as client:
        if mode == "legacy":
            await client.call_tool("select", {"unity_instance": two})
        for invalid in ("missing", "Q" * 70000):
            error = await client.call_tool(
                "execute_code", {"unity_instance": invalid}, raise_on_error=False
            )
            assert error.is_error
            assert len(error.content[0].text.encode()) < 65536
        paged = await client.call_tool("execute_code", {"unity_instance": one})
        follow = paged.structured_content["next_call"]
        assert follow["arguments"]["unity_instance"] == one.split("@")[1]
        recovered = await client.call_tool(follow["tool"], follow["arguments"])
        assert recovered.structured_content["success"]
        assert recovered.structured_content["data"]["encoding"] == "utf-8"
        result = await client.call_tool("retain", {"unity_instance": one})
        handle = result.structured_content
        response = {"response_id": handle["response_id"]}
        assert executions == [one]
        # Prefixes use the live catalog. Integer ports remain exclusive to stdio.
        assert (
            await assemble_response(client.call_tool, handle, unity_instance="0123456789a")
            == original
        )
        with pytest.raises(ToolError, match="Port-based targeting is not supported"):
            await client.call_tool("read_response", {**response, "unity_instance": 6401})
        with monkeypatch.context() as stdio:
            stdio.setattr(config, "transport_mode", "stdio")
            assert (
                await assemble_response(client.call_tool, handle, unity_instance=6401) == original
            )
        editors.pop(0)
        before = len(discoveries)
        assert await assemble_response(client.call_tool, handle, unity_instance=one) == original
        for selector in (two, "Incorrect@0123456789abcdef"):
            for release in (False, True):
                refused = await client.call_tool(
                    "read_response",
                    {**response, "unity_instance": selector, "release": release},
                    raise_on_error=False,
                )
                assert refused.structured_content["error"] == "response_not_found"
        if mode == "legacy":
            async with Client(server, mode=mode, cache=False) as foreign:
                refused = await foreign.call_tool(
                    "read_response", {**response, "unity_instance": one}, raise_on_error=False
                )
                assert refused.structured_content["error"] == "response_not_found"
        assert len(discoveries) == before
        assert (await client.call_tool("selected", {})).data == (
            two if mode == "legacy" else "none"
        )
        absent = await client.call_tool("read_response", response, raise_on_error=False)
        assert absent.structured_content["error"] == "response_not_found"
        with pytest.raises(ToolError, match="No running Unity instance.*Available: Second@"):
            await client.call_tool("read_response", {**response, "unity_instance": "0123456789a"})
        assert len(discoveries) > before
        editors.clear()
        released = await client.call_tool(
            "read_response", {**response, "unity_instance": "0123456789abcdef", "release": True}
        )
        assert released.structured_content["data"]["state"] == "released"
        assert executions == [one]


@pytest.mark.asyncio
async def test_remote_read_rechecks_original_floor_without_requiring_unrelated_read_grant(
    monkeypatch,
):
    from core.config import config
    from services.credential_lease import (
        CredentialLease,
        CredentialLeaseError,
        bind_credential_lease,
    )
    from services.operation_permissions import (
        OperationGrants,
        Permission,
        authorize_remote_operation,
    )
    from transport.response_delivery import response_lookup_selector

    monkeypatch.setattr(config, "http_remote_hosted", True)
    server = FastMCP("remote-artifact-floor")
    checked = []

    class LeaseService:
        revoked = False

        async def check_lease(self, lease):
            checked.append(lease.user_id)
            if self.revoked:
                raise CredentialLeaseError()

    class RequestContext:
        fastmcp = server
        request_context = SimpleNamespace(protocol_version="2026-07-28")
        session_id = "per-request-session"

        async def get_state(self, name):
            return {
                "unity_instance": "Fixture@0123456789abcdef",
                "mcpforunity.tool_permission_identity": SimpleNamespace(user_id="alice"),
            }.get(name)

    service = LeaseService()
    grants = OperationGrants(frozenset({Permission.EDIT}), scoped=True)
    lease = CredentialLease(service, object(), "alice", grants)
    owner = ResponseAuthority(
        ResponseScope("remote:alice", "0123456789abcdef", ""), frozenset({"edit"})
    )
    handle = response_store(server).put(b"original mutation result", owner)
    with bind_credential_lease(lease):
        await authorize_remote_operation("read_response", {})
        assert (await read_response(RequestContext(), handle["response_id"]))["success"] is True
    weaker = CredentialLease(
        service, object(), "alice", OperationGrants(frozenset({Permission.READ}), scoped=True)
    )
    with bind_credential_lease(weaker):
        refused = await read_response(RequestContext(), handle["response_id"])
    assert refused == {"success": False, "error": "response_not_found"}
    assert checked == ["alice", "alice", "alice"]

    class Disconnected(RequestContext):
        async def get_state(self, name):
            return None

    ctx = Disconnected()
    foreign = CredentialLease(service, object(), "other", grants)
    token = response_lookup_selector.set("0123456789abcdef")
    try:
        for denied_lease in (weaker, foreign):
            with bind_credential_lease(denied_lease):
                for release in (False, True):
                    assert (
                        await read_response(ctx, handle["response_id"], release=release) == refused
                    )
        with bind_credential_lease(lease):
            assert (await read_response(ctx, handle["response_id"]))["success"] is True
            service.revoked = True
            for release in (False, True):
                with pytest.raises(CredentialLeaseError):
                    await read_response(ctx, handle["response_id"], release=release)
    finally:
        response_lookup_selector.reset(token)
    assert response_store(server).retained_bytes > 0

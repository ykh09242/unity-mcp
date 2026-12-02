"""uGUI request validation and routing, without a running Unity Editor."""

from tests.timing import watchdog_timeout

from dataclasses import dataclass
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest
from fastmcp import Client, FastMCP
from fastmcp.exceptions import ToolError
from pydantic import JsonValue
from starlette.websockets import WebSocket

from core.config import config
from core.server_build import RUNNING_SERVER
from models import MCPResponse
from services.registry import get_group_tool_names, get_registered_tools
from services.tools.manage_ugui import manage_ugui
from services.tools.refresh_unity import send_mutation
from transport.unity_transport import send_with_unity_instance
from .test_ugui_raycast_diagnostics import (
    sample as raycast_sample,
    refusal as raycast_refusal,
    opted_in_failure as raycast_failure,
)


@dataclass(frozen=True, slots=True)
class Boundary:
    read: AsyncMock
    mutate: AsyncMock
    preflight: AsyncMock
    instance: AsyncMock


@pytest.fixture
def boundary(monkeypatch: pytest.MonkeyPatch) -> Boundary:
    fixture = Boundary(
        read=AsyncMock(return_value={"success": True}),
        mutate=AsyncMock(return_value={"success": True}),
        preflight=AsyncMock(return_value=None),
        instance=AsyncMock(return_value="UGUI@fixture"),
    )
    for name, replacement in (
        ("send_with_unity_instance", fixture.read),
        ("send_mutation", fixture.mutate),
        ("preflight", fixture.preflight),
        ("get_unity_instance_from_context", fixture.instance),
    ):
        monkeypatch.setattr(f"services.tools.manage_ugui.{name}", replacement)
    return fixture


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "action,options,mutation",
    [
        ("ping", {}, False),
        ("get_hierarchy", {"target": "Canvas"}, False),
        ("diagnose", {"target": "Canvas"}, False),
        ("create", {"parent": 123, "element_type": "panel", "name": "Menu"}, True),
        ("set_rect", {"target": -321, "properties": {"sizeDelta": [100, 200]}}, True),
        (
            "set_layout",
            {"target": "Canvas/Menu", "properties": {"type": "vertical", "spacing": 4}},
            True,
        ),
        (
            "set_text",
            {"target": "Label", "properties": {"text": "Hello", "fontSize": 24}},
            True,
        ),
        ("set_canvas", {"target": "Canvas", "properties": {"sortingOrder": 2}}, True),
    ],
)
async def test_routes_actions_when_valid(
    boundary: Boundary,
    action: str,
    options: dict[str, JsonValue],
    mutation: bool,
) -> None:
    # Given: separate transport seams expose accidental mutation of a read action.
    sender = boundary.mutate if mutation else boundary.read
    # When
    result = await manage_ugui(SimpleNamespace(), action=action, **options)
    # Then
    assert result["success"] is True
    args = sender.await_args.args
    assert args[1:3] == ("UGUI@fixture", "manage_ugui")
    assert args[3] == {
        "action": action,
        "include_inactive": False,
        "max_nodes": 200,
        **options,
    }
    assert (boundary.read.await_count, boundary.mutate.await_count) == (
        (0, 1) if mutation else (1, 0)
    )
    if action == "ping":
        boundary.preflight.assert_not_awaited()
    else:
        boundary.preflight.assert_awaited_once_with(
            SimpleNamespace(),
            requires_no_tests=mutation,
            wait_for_no_compile=True,
        )


@pytest.mark.asyncio
async def test_normalizes_json_when_client_supplies_strings(boundary: Boundary) -> None:
    # Given
    properties = '{"anchorMin":[0,0],"anchorMax":[1,1]}'
    resolutions = '[{"width":64,"height":8192},{"width":8192,"height":64}]'
    # When
    await manage_ugui(
        SimpleNamespace(),
        action=" DIAGNOSE ",
        target="Canvas",
        properties=properties,
        resolutions=resolutions,
        max_nodes=1000,
        include_inactive=True,
    )
    # Then
    assert boundary.read.await_args.args[3] == {
        "action": "diagnose",
        "target": "Canvas",
        "properties": {"anchorMin": [0, 0], "anchorMax": [1, 1]},
        "resolutions": [{"width": 64, "height": 8192}, {"width": 8192, "height": 64}],
        "max_nodes": 1000,
        "include_inactive": True,
    }


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "options",
    [
        {"action": "delete"},
        {"action": ""},
        {"action": "create"},
        {"action": "create", "element_type": "slider"},
        {"action": "create", "element_type": "panel"},
        *[
            {"action": action, "properties": {}}
            for action in ("set_rect", "set_layout", "set_text", "set_canvas")
        ],
        {"action": "set_rect", "target": "Canvas"},
        {"action": "diagnose", "target": None},
        {"target": None},
        {"action": "set_rect", "target": "Canvas", "properties": {}},
        {"target": True},
        {"target": " "},
        {"parent": False},
        {"parent": ""},
        {"name": " "},
        {"name": "Menu/Title"},
        {"include_inactive": "false"},
        *[{"max_nodes": value} for value in (0, 1001, True, 2.5, "200")],
        *[{"properties": value} for value in ('{"bad":', "[]", "null", "[object Object]", "", 42)],
        *[
            {"resolutions": value}
            for value in (
                "not-json",
                "{}",
                [],
                [{"width": 100, "height": 100}] * 9,
                [{"width": 63, "height": 100}],
                [{"width": 100, "height": 8193}],
                [{"width": True, "height": 100}],
                [{"width": 100.5, "height": 100}],
                [{"width": "100", "height": 100}],
                [{"width": 100}],
                [{"width": 100, "height": 100, "scale": 2}],
                42,
            )
        ],
    ],
)
async def test_rejects_payload_when_invalid_before_editor_access(
    boundary: Boundary,
    options: dict[str, JsonValue],
) -> None:
    # Given
    request = {"action": "get_hierarchy", "target": "Canvas", **options}
    # When
    result = await manage_ugui(SimpleNamespace(), **request)
    # Then
    assert result["success"] is False
    assert result["message"]
    for seam in (boundary.read, boundary.mutate, boundary.preflight, boundary.instance):
        seam.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "response",
    [
        {
            "success": False,
            "message": "uGUI package unavailable",
            "data": {"requiredPackage": "com.unity.ugui"},
        },
        {
            "success": False,
            "message": "TMP unavailable",
            "data": {"requiredType": "TMPro.TextMeshProUGUI"},
        },
        {"success": True, "data": {"capabilities": {"ugui": False, "tmp": False}}},
    ],
)
async def test_preserves_dependency_report_when_editor_returns_it(
    boundary: Boundary,
    response: dict[str, JsonValue],
) -> None:
    # Given
    boundary.read.return_value = response
    # When
    result = await manage_ugui(SimpleNamespace(), action="ping")
    # Then
    assert result == response


@pytest.mark.asyncio
async def test_returns_busy_when_preflight_blocks_mutation(boundary: Boundary) -> None:
    # Given
    blocked = MCPResponse(
        success=False,
        error="busy",
        hint="retry",
        data={"reason": "tests_running"},
    )
    boundary.preflight.return_value = blocked
    # When
    result = await manage_ugui(SimpleNamespace(), action="create", element_type="canvas")
    # Then
    assert result == blocked.model_dump()
    boundary.mutate.assert_not_awaited()
    boundary.instance.assert_not_awaited()


@pytest.mark.asyncio
async def test_wraps_response_when_transport_returns_non_object(boundary: Boundary) -> None:
    # Given
    boundary.read.return_value = "invalid transport response"
    # When
    result = await manage_ugui(SimpleNamespace(), action="ping")
    # Then
    assert result == {"success": False, "message": "invalid transport response"}


@pytest.mark.asyncio
async def test_exposes_schema_and_ui_group_when_registered(boundary: Boundary) -> None:
    # Given: production decorator metadata is used by the real MCP SDK.
    metadata = next(item for item in get_registered_tools() if item["name"] == "manage_ugui")
    server = FastMCP("ugui-schema")
    server.tool(
        name=metadata["name"],
        description=metadata["description"],
        **metadata["kwargs"],
    )(manage_ugui)
    # When
    async with Client(server) as client:
        tools = await client.list_tools()
        result = await client.call_tool(
            "manage_ugui",
            {
                "action": "diagnose",
                "target": "Canvas",
                "resolutions": '[{"width":64,"height":8192}]',
            },
        )
    # Then
    tool = next(item for item in tools if item.name == "manage_ugui")
    assert tool.annotations.read_only_hint is False
    assert metadata["kwargs"]["tags"] == {"group:ui"}
    assert "manage_ugui" in get_group_tool_names()["ui"]
    assert metadata["unity_target"] == "manage_ugui"
    assert tool.input_schema["properties"]["max_nodes"]["minimum"] == 1
    assert tool.input_schema["properties"]["max_nodes"]["maximum"] == 1000
    assert result.structured_content["success"] is True


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "options",
    [
        *[{"max_nodes": value} for value in (True, 1.5, "200", 0, 1001)],
        {"target": True},
        {"parent": False},
        {"include_inactive": "false"},
        {"resolutions": [{"width": True, "height": 100}]},
        {"resolutions": [{"width": 100.0, "height": 100}]},
        {"resolutions": [{"width": "100", "height": 100}]},
    ],
)
async def test_rejects_coercion_when_called_through_sdk(
    boundary: Boundary,
    options: dict[str, JsonValue],
) -> None:
    # Given
    server = FastMCP("ugui-validation")
    server.tool()(manage_ugui)
    # When / Then
    async with Client(server) as client:
        with pytest.raises(ToolError):
            await client.call_tool("manage_ugui", {"action": "get_hierarchy", **options})
    boundary.read.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("number", ["NaN", "Infinity", "-Infinity", "1e400"])
async def test_rejects_nonfinite_json_before_http_transport(
    boundary: Boundary,
    monkeypatch: pytest.MonkeyPatch,
    number: str,
) -> None:
    # Given: the HTTP encoder emits nonstandard JSON for non-finite numbers.
    websocket = WebSocket(
        {"type": "websocket"},
        receive=AsyncMock(return_value={"type": "websocket.connect"}),
        send=AsyncMock(),
    )
    await websocket.accept()

    async def encode_request(instance, command, params, **kwargs):
        await websocket.send_json({"params": params})
        return {"success": True}

    http_send = AsyncMock(side_effect=encode_request)
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(
        "services.tools.manage_ugui.send_with_unity_instance",
        send_with_unity_instance,
    )
    monkeypatch.setattr("services.tools.manage_ugui.send_mutation", send_mutation)
    monkeypatch.setattr("transport.plugin_hub.PluginHub.send_command_for_instance", http_send)
    server = FastMCP("ugui-finite-json")
    server.tool()(manage_ugui)
    # When: embedded JSON accepts nonstandard constants and numeric overflow.
    async with Client(server) as client:
        response = await client.call_tool(
            "manage_ugui",
            {
                "action": "set_rect",
                "target": "Canvas",
                "properties": '{"anchorMin":[' + number + ",0]}",
            },
        )
    result = response.structured_content
    # Then: return an input error before readiness or transport, without a retry hint.
    assert result["success"] is False
    assert result.get("hint") != "retry"
    assert "JSON" in result["message"]
    assert "finite" in result["message"]
    for seam in (http_send, boundary.preflight, boundary.instance):
        seam.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("number", [float("nan"), float("inf"), -float("inf")])
async def test_rejects_nested_nonfinite_dictionary_before_editor_access(
    boundary: Boundary,
    number: float,
) -> None:
    # Given: direct dictionary values use the same JSON-value validation.
    properties = {"anchoredPosition": {"x": number, "y": 0}}
    # When
    result = await manage_ugui(
        SimpleNamespace(),
        action="set_rect",
        target="Canvas",
        properties=properties,
    )
    # Then
    assert result["success"] is False
    assert "finite" in result["message"]
    for seam in (boundary.mutate, boundary.preflight, boundary.instance):
        seam.assert_not_awaited()


@pytest.mark.asyncio
async def test_preserves_finite_numbers_and_nonfinite_words_in_text(
    boundary: Boundary,
) -> None:
    # Given: the same words are valid text, and ordinary finite numbers stay numeric.
    properties = '{"text":"NaN Infinity -Infinity 1e400","fontSize":24.5}'
    server = FastMCP("ugui-finite-text")
    server.tool()(manage_ugui)
    # When
    async with Client(server) as client:
        response = await client.call_tool(
            "manage_ugui",
            {"action": "set_text", "target": "Label", "properties": properties},
        )
    # Then
    assert response.structured_content["success"] is True
    assert boundary.mutate.await_args.args[3]["properties"] == {
        "text": "NaN Infinity -Infinity 1e400",
        "fontSize": 24.5,
    }


@pytest.mark.asyncio
async def test_preserves_finite_extremes_in_json_properties(boundary: Boundary) -> None:
    # Given: representable finite values need no additional magnitude restrictions.
    properties = '{"anchoredPosition":[-3.4e38,3.4e38],"sizeDelta":[1e-38,0]}'
    server = FastMCP("ugui-finite-extremes")
    server.tool()(manage_ugui)
    # When
    async with Client(server) as client:
        response = await client.call_tool(
            "manage_ugui",
            {"action": "set_rect", "target": "Canvas", "properties": properties},
        )
    # Then
    assert response.structured_content["success"] is True
    assert boundary.mutate.await_args.args[3]["properties"] == {
        "anchoredPosition": [-3.4e38, 3.4e38],
        "sizeDelta": [1e-38, 0],
    }


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "options",
    [
        {"properties": '{"text":"\\ud800"}'},
        {"properties": '{"text":"\\udc00"}'},
        {"properties": '{"\\ud800":0}'},
        {"properties": '{"nested":[{"\\udc00":0}]}'},
        *[{"action": "get_hierarchy", "target": value} for value in ("\ud800", "\udc00")],
        *[
            {"action": "create", "element_type": "text", "parent": value}
            for value in ("\ud800", "\udc00")
        ],
        *[
            {"action": "create", "element_type": "canvas", "name": value}
            for value in ("\ud800", "\udc00")
        ],
    ],
)
async def test_rejects_unpaired_surrogates_before_http_encoding(
    boundary: Boundary,
    monkeypatch: pytest.MonkeyPatch,
    options: dict[str, JsonValue],
) -> None:
    # Given: WebSocket text must be encodable as UTF-8 at the ASGI transport sink.
    async def send_as_utf8(message):
        if "text" in message:
            message["text"].encode("utf-8")

    websocket = WebSocket(
        {"type": "websocket"},
        receive=AsyncMock(return_value={"type": "websocket.connect"}),
        send=send_as_utf8,
    )
    await websocket.accept()

    async def encode_request(instance, command, params, **kwargs):
        await websocket.send_json({"params": params})
        return {"success": True}

    http_send = AsyncMock(side_effect=encode_request)
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr("services.tools.manage_ugui.send_mutation", send_mutation)
    monkeypatch.setattr(
        "services.tools.manage_ugui.send_with_unity_instance",
        send_with_unity_instance,
    )
    monkeypatch.setattr("transport.plugin_hub.PluginHub.send_command_for_instance", http_send)
    server = FastMCP("ugui-unicode-json")
    server.tool()(manage_ugui)
    # When: the MCP envelope accepts strings that cannot reach the UTF-8 sink.
    async with Client(server) as client:
        response = await client.call_tool(
            "manage_ugui",
            {"action": "set_text", "target": "Label", **options},
        )
    result = response.structured_content
    # Then: malformed characters are an input error rather than a retryable send failure.
    assert result["success"] is False
    assert result.get("hint") != "retry"
    assert "Unicode" in result["message"]
    assert len(result["message"]) < 300
    for seam in (http_send, boundary.preflight, boundary.instance):
        seam.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "options,mutation",
    [
        ({"action": "get_hierarchy", "target": "Canvas/\ud55c\uae00😀"}, False),
        ({"action": "create", "element_type": "text", "parent": "Canvas/\ud55c\uae00😀"}, True),
        ({"action": "create", "element_type": "canvas", "name": "\ud55c\uae00😀"}, True),
    ],
)
async def test_preserves_unicode_in_gameobject_identifiers(
    boundary: Boundary,
    options: dict[str, JsonValue],
    mutation: bool,
) -> None:
    # Given: hierarchy identifiers can contain complete Unicode characters.
    server = FastMCP("ugui-unicode-identifiers")
    server.tool()(manage_ugui)
    # When
    async with Client(server) as client:
        response = await client.call_tool("manage_ugui", options)
    # Then: preserve identifiers exactly so existing GameObjects remain resolvable.
    assert response.structured_content["success"] is True
    sender = boundary.mutate if mutation else boundary.read
    assert sender.await_args.args[3] == {
        "include_inactive": False,
        "max_nodes": 200,
        **options,
    }


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "properties,expected",
    [
        ('{"text":"\\ud83d\\ude00"}', {"text": "😀"}),
        ('{"text":"\ud55c\uae00 Ελληνικά العربية"}', {"text": "\ud55c\uae00 Ελληνικά العربية"}),
        ('{"text":"\\ufffd"}', {"text": "�"}),
    ],
)
async def test_preserves_valid_unicode_in_json_properties(
    boundary: Boundary,
    properties: str,
    expected: dict[str, JsonValue],
) -> None:
    # Given: complete surrogate pairs and ordinary Unicode characters encode as UTF-8.
    server = FastMCP("ugui-valid-unicode")
    server.tool()(manage_ugui)
    # When
    async with Client(server) as client:
        response = await client.call_tool(
            "manage_ugui",
            {"action": "set_text", "target": "Label", "properties": properties},
        )
    # Then: preserve text instead of normalizing, escaping, or replacing characters.
    assert response.structured_content["success"] is True
    assert boundary.mutate.await_args.args[3]["properties"] == expected


@pytest.mark.asyncio
async def test_rejects_nested_unpaired_surrogate_in_dictionary(
    boundary: Boundary,
) -> None:
    # Given: direct dictionaries use the same validation as decoded object strings.
    properties = {"nested": [{"text": "\ud800"}]}
    # When
    result = await manage_ugui(
        SimpleNamespace(),
        action="set_text",
        target="Label",
        properties=properties,
    )
    # Then
    assert result["success"] is False
    assert "Unicode" in result["message"]
    for seam in (boundary.mutate, boundary.preflight, boundary.instance):
        seam.assert_not_awaited()


@pytest.mark.asyncio
async def test_accepts_full_resolution_budget_when_at_bounds(boundary: Boundary) -> None:
    # Given
    resolutions = [{"width": 64, "height": 8192}] * 8
    # When
    result = await manage_ugui(
        SimpleNamespace(),
        action="diagnose",
        target="Canvas",
        max_nodes=1,
        resolutions=resolutions,
    )
    # Then
    assert result["success"] is True
    assert boundary.read.await_args.args[3]["resolutions"] == resolutions


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "options",
    [{"action": "ping"}, {"action": "create", "element_type": "canvas"}],
)
async def test_preserves_retry_details_when_legacy_transport_returns_response_model(
    boundary: Boundary,
    monkeypatch: pytest.MonkeyPatch,
    options: dict[str, JsonValue],
) -> None:
    # Given: stdio transport really returns MCPResponse when the retry wrapper fails.
    response = MCPResponse(
        success=False,
        error="Unity connection unavailable",
        hint="retry",
        data={"reason": "reloading", "retry_after_ms": 500},
    )
    legacy_send = AsyncMock(return_value=response)
    monkeypatch.setattr(config, "transport_mode", "stdio")
    monkeypatch.setattr(
        "services.tools.manage_ugui.send_with_unity_instance",
        send_with_unity_instance,
    )
    monkeypatch.setattr("services.tools.manage_ugui.send_mutation", send_mutation)
    monkeypatch.setattr(
        "services.tools.manage_ugui.async_send_command_with_retry",
        legacy_send,
    )
    monkeypatch.setattr(
        "transport.legacy.unity_connection.async_send_command_with_retry",
        legacy_send,
    )
    server = FastMCP("ugui-legacy-response")
    server.tool()(manage_ugui)
    # When: exercise the real MCP serialization and both production routing helpers.
    async with Client(server) as client:
        result = await client.call_tool("manage_ugui", options)
    # Then: machine-readable error/hint/data survive the legacy failure path.
    assert result.structured_content == response.model_dump()
    assert legacy_send.await_count == (1 if options["action"] == "ping" else 2)


@pytest.mark.asyncio
async def test_recovers_legacy_status_file_rejection_before_sending_mutation(
    boundary: Boundary,
    monkeypatch: pytest.MonkeyPatch,
    tmp_path,
) -> None:
    import asyncio
    import json
    from unittest.mock import Mock

    from services.tools import refresh_unity as recovery
    from transport.legacy import unity_connection as legacy

    # Given: the real legacy preflight refuses before dispatch while Unity reloads.
    status = tmp_path / ".unity-mcp" / "unity-mcp-status-sixsafe.json"
    status.parent.mkdir()
    status.write_text('{"reloading":true,"reason":"reloading"}', encoding="utf-8")
    payloads = []

    class FakeSocket:
        def gettimeout(self):
            return 1.0

        def settimeout(self, value):
            pass

        def sendall(self, value):
            payloads.append(json.loads(value.decode("utf-8")))

        def close(self):
            pass

    connection = legacy.UnityConnection(port=9001, instance_id="Safe@sixsafe")
    pool = legacy.UnityConnectionPool()
    pool._connections[connection.instance_id] = connection
    monkeypatch.setattr(pool, "get_connection", Mock(return_value=connection))
    monkeypatch.setattr(legacy, "_unity_connection_pool", pool)

    def connect(*args, **kwargs):
        connection.sock = FakeSocket()
        return True

    dispatch_counts_at_readiness = []

    async def ready(ctx):
        dispatch_counts_at_readiness.append(len(payloads))
        status.write_text('{"reloading":false}', encoding="utf-8")
        return True, 0.0

    expected = {"success": True, "data": {"created": "SafeCanvas"}}
    receive = Mock(
        return_value=json.dumps(
            {
                "status": "success",
                "result": expected,
            }
        ).encode("utf-8")
    )
    monkeypatch.setattr(config, "transport_mode", "stdio")
    monkeypatch.setattr(config, "http_remote_hosted", False)
    boundary.instance.return_value = "Safe@sixsafe"
    monkeypatch.setattr("services.tools.manage_ugui.send_mutation", send_mutation)
    monkeypatch.setattr(legacy, "get_unity_connection_pool", lambda: pool)
    monkeypatch.setattr(legacy.PortDiscovery, "get_registry_dir", lambda: status.parent)
    monkeypatch.setattr(connection, "connect", connect)
    monkeypatch.setattr(connection, "receive_full_response", receive)
    monkeypatch.setattr(recovery, "wait_for_editor_ready", ready)
    server = FastMCP("ugui-legacy-status-recovery")
    server.tool()(manage_ugui)
    # When: real Client, routing, async/sync wrappers and status-file preflight run.
    async with Client(server) as client:
        result = await asyncio.wait_for(
            client.call_tool(
                "manage_ugui",
                {"action": "create", "element_type": "canvas"},
            ),
            timeout=watchdog_timeout(),
        )
    # Then: wait out the refusal, send exactly once and preserve the native result.
    assert result.structured_content == expected
    assert dispatch_counts_at_readiness == [0, 1]
    assert payloads == [
        {
            "type": "manage_ugui",
            "params": {
                "action": "create",
                "include_inactive": False,
                "max_nodes": 200,
                "element_type": "canvas",
            },
            "server_info": RUNNING_SERVER.command_metadata(),
        }
    ]
    receive.assert_called_once()


@pytest.mark.asyncio
async def test_rejects_nested_json_when_properties_exceed_decoder_depth(
    boundary: Boundary,
) -> None:
    # Given: JSON supplied inside a string bypasses the MCP envelope's depth bound.
    properties = '{"anchorMin":' + "[" * 2000 + "0" + "]" * 2000 + "}"
    server = FastMCP("ugui-json-depth")
    server.tool()(manage_ugui)
    # When
    async with Client(server) as client:
        response = await client.call_tool(
            "manage_ugui",
            {"action": "set_rect", "target": "Canvas", "properties": properties},
        )
    result = response.structured_content
    # Then: invalid structure produces a regular error without reaching Unity.
    assert result["success"] is False
    for seam in (boundary.mutate, boundary.preflight, boundary.instance):
        seam.assert_not_awaited()


@pytest.mark.asyncio
async def test_bounds_error_when_resolution_keys_are_invalid(boundary: Boundary) -> None:
    # Given: each key's value is only a small scalar, but validation repeats its name.
    unknown = "unexpected_" + "x" * 2000
    resolutions = [{"width": 64, "height": 64, **{f"{unknown}{n}": 64 + n for n in range(20)}}]
    server = FastMCP("ugui-json-validation-budget")
    server.tool()(manage_ugui)
    # When
    async with Client(server) as client:
        response = await client.call_tool(
            "manage_ugui",
            {"action": "diagnose", "target": "Canvas", "resolutions": resolutions},
        )
    result = response.structured_content
    # Then: reject without retaining/echoing an unbounded validation transcript.
    assert result["success"] is False
    assert len(result["message"]) < 1000
    boundary.read.assert_not_awaited()


@pytest.mark.asyncio
async def test_returns_instance_selection_failure_without_waiting_for_editor(
    boundary: Boundary,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    # Given: production selection refuses two sessions before any command can run.
    from services.tools.preflight import preflight
    import services.tools.preflight as preflight_module
    from transport.plugin_hub import InstanceSelectionRequiredError, PluginHub
    from transport.plugin_registry import PluginRegistry

    registry = PluginRegistry()
    await registry.register("A", "SceneA", "hashA", "test")
    await registry.register("B", "SceneB", "hashB", "test")
    listing = AsyncMock(wraps=registry.list_sessions)
    monkeypatch.setattr(registry, "list_sessions", listing)
    send = AsyncMock()
    ready = AsyncMock(return_value=(False, 0.0))
    pause = AsyncMock(side_effect=AssertionError("selection refusal must not poll readiness"))
    monkeypatch.setattr(preflight_module, "asyncio", SimpleNamespace(sleep=pause))
    boundary.instance.return_value = None
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(PluginHub, "_registry", registry)
    monkeypatch.setattr(PluginHub, "send_command", send)
    monkeypatch.setattr("services.tools.manage_ugui.preflight", preflight)
    monkeypatch.setattr("services.tools.preflight._in_pytest", lambda: False)
    monkeypatch.setattr("services.tools.manage_ugui.send_mutation", send_mutation)
    monkeypatch.setattr("services.tools.refresh_unity.wait_for_editor_ready", ready)
    server = FastMCP("ugui-instance-selection")
    server.tool()(manage_ugui)
    # When: execute the public mutation using both production routing helpers.
    async with Client(server) as client:
        response = await client.call_tool(
            "manage_ugui", {"action": "create", "element_type": "canvas"}
        )
    # Then: preserve the transport's actionable refusal without polling readiness.
    assert (
        response.structured_content
        == MCPResponse(
            success=False,
            error=(
                InstanceSelectionRequiredError._MULTIPLE_INSTANCES
                + " Available instances: ['SceneA@hashA', 'SceneB@hashB']."
            ),
            hint="select_instance",
            data={
                "reason": "instance_selection_required",
                "available_instances": ["SceneA@hashA", "SceneB@hashB"],
            },
        ).model_dump()
    )
    send.assert_not_awaited()
    ready.assert_not_awaited()
    pause.assert_not_awaited()
    listing.assert_awaited_once_with(user_id=None)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "options",
    [{"camera": "View"}, {"max_depth": 1}, {"max_evaluations": 100}, {"max_characters": 100}],
)
async def test_projection_only_options_cannot_change_legacy_actions(
    boundary: Boundary, options: dict
) -> None:
    result = await manage_ugui(
        SimpleNamespace(), action="get_hierarchy", target="Canvas", **options
    )
    assert result == {"success": False, "message": "invalid_projection_request"}
    boundary.preflight.assert_not_awaited()
    boundary.instance.assert_not_awaited()
    boundary.read.assert_not_awaited()
    boundary.mutate.assert_not_awaited()


@pytest.mark.asyncio
async def test_tmp_read_uses_closed_read_transport_and_refuses_old_peer(boundary):
    result = await manage_ugui(None, action="diagnose_text", target="Label")
    assert result == {"success": False, "message": "unsupported_text_response"}
    boundary.read.assert_awaited_once()
    boundary.mutate.assert_not_awaited()
    assert boundary.read.call_args.args[3]["action"] == "diagnose_text"


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "factory,allow", [(raycast_sample, False), (raycast_refusal, False), (raycast_failure, True)]
)
async def test_raycast_preserves_closed_receipts_and_only_null_adapter_fields(
    boundary, factory, allow
):
    # A current read can fail after opted-in user code; never convert that receipt to success.
    native = factory()
    boundary.read.return_value = MCPResponse(**native)
    result = await manage_ugui(
        SimpleNamespace(),
        action="diagnose_raycast",
        target=7,
        screen_position=[100.0, 80.0],
        allow_custom_filters=allow,
    )
    if native["data"]["status"] == "unknown":
        assert result.pop("next_observation")["retry_unchanged"] is False
    assert result == native
    assert boundary.read.await_args.args[3] == {
        "action": "diagnose_raycast",
        "target": 7,
        "screen_position": [100.0, 80.0],
        "allow_custom_filters": allow,
        "max_nodes": 200,
        "max_depth": 10,
        "max_evaluations": 20000,
        "max_characters": 65536,
    }
    boundary.preflight.assert_awaited_once_with(
        SimpleNamespace(), requires_no_tests=False, wait_for_no_compile=True
    )
    boundary.mutate.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("max_depth", [0, 24])
async def test_unknown_raycast_budget_only_recommends_changed_bounds_without_filter_opt_in(
    boundary, max_depth
):
    # Given a budget refusal from a request that permitted custom filters.
    native = raycast_sample()
    native["data"].update(
        status="unknown",
        reason="max_depth",
        hits=[],
        hits_total=None,
        first_hit_targets_handler=None,
    )
    native["data"]["policy"].update(
        allow_custom_filters=True, custom_filters_present=None, native_query_attempted=False
    )
    native["data"]["budget"]["max_depth"] = max_depth
    boundary.read.return_value = MCPResponse(**native)

    # When the MCP action decodes the refusal.
    result = await manage_ugui(
        SimpleNamespace(),
        action="diagnose_raycast",
        target="Button",
        screen_position=[100.0, 80.0],
        allow_custom_filters=True,
        max_depth=max_depth,
    )

    # Then the next observation never repeats an unchanged request or opts into filters.
    observation = result["next_observation"]
    assert observation["retry_unchanged"] is False
    if max_depth == 0:
        assert observation["tool"] == "manage_ugui"
        assert observation["arguments"]["action"] == "diagnose_raycast"
        assert observation["arguments"]["max_depth"] == 10
        assert observation["arguments"]["target"] == 7
        assert observation["arguments"]["allow_custom_filters"] is False
    else:
        assert observation["tool"] == "find_gameobjects"
        assert observation["basis"] == "graphic_raycaster_candidates"
    boundary.read.assert_awaited_once()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "options",
    [
        {"target": None},
        {"target": True},
        {"target": " "},
        {"target": "\ud800"},
        {"screen_position": None},
        {"screen_position": [1]},
        {"screen_position": [True, 2]},
        {"screen_position": [float("nan"), 2]},
        {"allow_custom_filters": "yes"},
        {"include_inactive": True},
        {"properties": {}},
        {"camera": "View"},
        {"max_evaluations": 0},
        {"max_nodes": True},
        {"max_depth": 25},
        {"max_characters": 262145},
    ],
)
async def test_raycast_invalid_request_stops_before_editor_access(boundary, options):
    request = {
        "action": "diagnose_raycast",
        "target": 7,
        "screen_position": [100.0, 80.0],
        **options,
    }
    assert await manage_ugui(SimpleNamespace(), **request) == {
        "success": False,
        "message": "invalid_raycast_request",
        "data": None,
    }
    for seam in (boundary.read, boundary.mutate, boundary.preflight, boundary.instance):
        seam.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("action", ["ping", "diagnose_projection", "diagnose_text"])
@pytest.mark.parametrize("options", [{"screen_position": [1, 2]}, {"allow_custom_filters": True}])
async def test_raycast_only_options_cannot_change_other_actions(boundary, action, options):
    assert await manage_ugui(SimpleNamespace(), action=action, target=7, **options) == {
        "success": False,
        "message": "invalid_raycast_request",
        "data": None,
    }
    for seam in (boundary.read, boundary.mutate, boundary.preflight, boundary.instance):
        seam.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "path,value",
    [
        (("error",), "PRIVATE_SENTINEL"),
        (("hint",), "PRIVATE_SENTINEL"),
        (("extra",), None),
        (("data", "policy", "allow_custom_filters"), True),
        (("data", "target_id"), 8),
        (("data", "screen_position"), [101.0, 80.0]),
        (("data", "budget", "max_nodes"), 201),
        (("data", "budget", "max_depth"), 11),
        (("data", "budget", "max_evaluations"), 20001),
        (("data", "budget", "max_characters"), 65537),
    ],
)
async def test_raycast_rejects_peer_extras_and_scope_echo_drift_without_private_text(
    boundary, path, value
):
    native = raycast_sample()
    cursor = native
    for key in path[:-1]:
        cursor = cursor[key]
    cursor[path[-1]] = value
    boundary.read.return_value = native
    result = await manage_ugui(
        SimpleNamespace(), action="diagnose_raycast", target=7, screen_position=[100.0, 80.0]
    )
    assert result == {"success": False, "message": "unsupported_raycast_response"}
    assert "PRIVATE_SENTINEL" not in str(result)
    boundary.read.assert_awaited_once()
    boundary.mutate.assert_not_awaited()


@pytest.mark.asyncio
async def test_raycast_preflight_refusal_does_not_send_a_read_or_mutation(boundary):
    blocked = MCPResponse(success=False, error="compile pending", hint="retry")
    boundary.preflight.return_value = blocked
    assert (
        await manage_ugui(
            SimpleNamespace(), action="diagnose_raycast", target=7, screen_position=[100.0, 80.0]
        )
        == blocked.model_dump()
    )
    boundary.instance.assert_not_awaited()
    boundary.read.assert_not_awaited()
    boundary.mutate.assert_not_awaited()

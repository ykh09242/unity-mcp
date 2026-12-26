"""Compare preparation and exact replay for published custom tool contracts."""

from copy import deepcopy
from types import SimpleNamespace
from unittest.mock import AsyncMock

from fastmcp import Client, FastMCP
from fastmcp.server.middleware import Middleware
import pytest

from core.config import config
from models.models import ToolDefinitionModel, UnityInstanceInfo
import services.custom_tool_service as custom
from services.tools import register_all_tools
from transport.legacy import unity_connection
from transport.unity_instance_middleware import UnityInstanceMiddleware


PROJECT = "Fixture@deadbeef"
PROJECT_PORT = 6400
MODES = ["legacy", "2026-07-28"]


def _app(monkeypatch, *, project_scoped):
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(config, "transport_mode", "stdio")
    monkeypatch.setattr(custom.CustomToolService, "_instance", None)
    monkeypatch.delenv("UNITY_MCP_TOOL_GROUPS", raising=False)
    monkeypatch.setenv("UNITY_MCP_TOOL_PROFILE", "core")
    router = UnityInstanceMiddleware()
    target = UnityInstanceInfo(
        id=PROJECT,
        name="Fixture",
        hash="deadbeef",
        path="Fixture/Assets",
        port=PROJECT_PORT,
        status="running",
    )
    pool = SimpleNamespace(discover_exact_instance=AsyncMock(return_value=[target]))
    monkeypatch.setattr(unity_connection, "get_unity_connection_pool", lambda: pool)
    monkeypatch.setattr(router, "get_active_instance", AsyncMock(return_value=PROJECT))
    monkeypatch.setattr(router, "_discover_instances", AsyncMock(return_value=[target]))
    app = FastMCP("custom-preparation", middleware=[router])
    register_all_tools(app, project_scoped_tools=project_scoped)
    service = custom.CustomToolService(app, project_scoped_tools=project_scoped)
    send = AsyncMock(return_value={"success": True, "data": {"effect": "executed"}})
    monkeypatch.setattr(custom, "send_with_unity_instance", send)
    monkeypatch.setattr(custom, "resolve_project_id_for_unity_instance", lambda _: "deadbeef")
    return app, service, send


RICH_PROBES = {
    "rich_max": {
        "maxProperties": 1,
        "properties": {
            "count": {"type": "integer"},
            "mode": {"type": "string", "default": "auto"},
        },
    },
    "rich_min": {
        "minProperties": 1,
        "properties": {"count": {"type": "integer", "default": 2}},
    },
    "rich_integer": {
        "required": ["count"],
        "properties": {"count": {"type": "integer"}},
    },
}


def _rich(name):
    return ToolDefinitionModel(
        name=name,
        schema_version=1,
        input_schema={"type": "object", "additionalProperties": False, **RICH_PROBES[name]},
    )


async def _prepare(client, name, draft, **options):
    result = await client.call_tool(
        "manage_tools",
        {"action": "prepare", "tool": name, "arguments": draft, **options},
    )
    return result.structured_content


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", MODES)
@pytest.mark.parametrize("owner", ["global", "project"])
async def test_named_rich_prepare_uses_the_validator_that_replay_uses(monkeypatch, mode, owner):
    app, service, send = _app(monkeypatch, project_scoped=False)
    probes = [
        *(_rich(name) for name in RICH_PROBES),
        ToolDefinitionModel(
            name="legacy_integer",
            parameters=[{"name": "count", "type": "integer", "required": True}],
        ),
    ]
    if owner == "global":
        service.register_global_tools(probes)
    else:
        service._register_project_tools("deadbeef", probes)

    cases = (
        ("rich_max", {"count": 1}, None, "maxProperties"),
        ("rich_max", {}, {"mode": "auto"}, None),
        ("rich_max", {"mode": "manual"}, {"mode": "manual"}, None),
        ("rich_max", {"count": 1, "mode": "manual"}, None, "maxProperties"),
        ("rich_min", {}, {"count": 2}, None),
        ("rich_integer", {"count": 1.0}, {"count": 1.0}, None),
        ("rich_integer", {"count": 1}, {"count": 1}, None),
        ("rich_integer", {"count": 1.5}, None, "type"),
        ("rich_integer", {"count": True}, None, "type"),
        ("legacy_integer", {"count": 1.0}, None, "type"),
        ("legacy_integer", {"count": 1}, {"count": 1}, None),
    )
    async with Client(app, mode=mode, cache=False) as client:
        listed = {tool.name: tool.input_schema for tool in await client.list_tools()}
        assert set(RICH_PROBES) <= listed.keys()
        assert listed["rich_max"]["properties"]["mode"]["default"] == "auto"
        mismatches = []
        for name, draft, native, category in cases:
            send.reset_mock()
            prepared = await _prepare(client, name, draft, unity_instance=PROJECT)
            send.assert_not_awaited()
            if prepared["ready"] != (native is not None):
                mismatches.append((name, draft, prepared))
            elif native is None:
                assert "prepared_call" not in prepared
                assert [error["category"] for error in prepared["validation_errors"]] == [category]

            if prepared["ready"]:
                call = prepared["prepared_call"]
                assert call == {"tool": name, "arguments": {**draft, "unity_instance": PROJECT}}
                result = await client.call_tool(
                    call["tool"], call["arguments"], raise_on_error=False
                )
            else:
                # A direct control shows whether a rejected draft is actually invalid.
                result = await client.call_tool(
                    name, {**draft, "unity_instance": PROJECT}, raise_on_error=False
                )

            assert result.is_error is (native is None)
            if native is None:
                send.assert_not_awaited()
            else:
                send.assert_awaited_once()
                assert send.await_args.args[1:4] == (PROJECT, name, native)
        assert not mismatches, mismatches


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", MODES)
async def test_prepare_uses_serving_rich_schema_after_list_projection(monkeypatch, mode):
    class ProjectedListing(Middleware):
        async def on_list_tools(self, context, call_next):
            projected = []
            for tool in await call_next(context):
                if tool.name == "rich_max":
                    schema = deepcopy(tool.parameters)
                    schema["properties"]["mode"].pop("default")
                    tool = tool.model_copy(update={"parameters": schema})
                projected.append(tool)
            return projected

    app, service, send = _app(monkeypatch, project_scoped=False)
    service.register_global_tools([_rich("rich_max")])
    app.add_middleware(ProjectedListing())
    async with Client(app, mode=mode, cache=False) as client:
        listed = next(tool for tool in await client.list_tools() if tool.name == "rich_max")
        assert "default" not in listed.input_schema["properties"]["mode"]
        result = await _prepare(client, "rich_max", {"count": 1})
        assert result["ready"] is False
        assert result["validation_errors"] == [{"path": "", "category": "maxProperties"}]
    send.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", MODES)
async def test_prepare_rejects_a_same_key_replacement_of_the_listed_rich_tool(monkeypatch, mode):
    app, service, send = _app(monkeypatch, project_scoped=False)
    service.register_global_tools([_rich("rich_max")])
    original = await app.get_tool("rich_max")
    replacement = _rich("rich_max").model_dump()
    del replacement["input_schema"]["properties"]["mode"]["default"]
    service.register_global_tools([ToolDefinitionModel.model_validate(replacement)])

    class StaleListing(Middleware):
        async def on_list_tools(self, context, call_next):
            return [
                original if tool.name == "rich_max" else tool for tool in await call_next(context)
            ]

    app.add_middleware(StaleListing())
    async with Client(app, mode=mode, cache=False) as client:
        listed = next(tool for tool in await client.list_tools() if tool.name == "rich_max")
        assert listed.input_schema["properties"]["mode"]["default"] == "auto"
        result = await _prepare(client, "rich_max", {"count": 1})
        assert result["ready"] is False
        assert "serving input contract" in result["error"]
        send.assert_not_awaited()
        accepted = await client.call_tool("rich_max", {"count": 1})
        assert not accepted.is_error
        send.assert_awaited_once()


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", MODES)
async def test_rich_prepare_validates_nested_routing_before_stripping_it(monkeypatch, mode):
    app, service, send = _app(monkeypatch, project_scoped=False)
    service.register_global_tools([_rich("rich_max")])

    async with Client(app, mode=mode, cache=False) as client:
        for invalid in (123, 6400.0, True):
            result = await _prepare(
                client, "rich_max", {"unity_instance": invalid}, unity_instance=PROJECT
            )
            assert result["ready"] is False
            assert "prepared_call" not in result
        send.assert_not_awaited()

        result = await _prepare(
            client, "rich_max", {"unity_instance": PROJECT_PORT}, unity_instance=PROJECT
        )
        assert result["prepared_call"] == {
            "tool": "rich_max",
            "arguments": {"unity_instance": PROJECT},
        }
        send.assert_not_awaited()
        call = result["prepared_call"]
        accepted = await client.call_tool(call["tool"], call["arguments"])
        assert not accepted.is_error
        send.assert_awaited_once()
        assert send.await_args.args[1:4] == (PROJECT, "rich_max", {"mode": "auto"})


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", MODES)
async def test_project_scoped_wrapper_prepares_its_published_outer_contract(monkeypatch, mode):
    app, service, send = _app(monkeypatch, project_scoped=True)
    service._register_project_tools("deadbeef", [_rich("rich_max")])
    wrapper = "execute_custom_tool"
    async with Client(app, mode=mode, cache=False) as client:
        listed = {tool.name for tool in await client.list_tools()}
        assert wrapper in listed and "rich_max" not in listed
        assert not (await _prepare(client, "rich_max", {}))["ready"]
        invalid = await _prepare(client, wrapper, {"tool_name": "rich_max", "parameters": 1})
        assert not invalid["ready"]

        for parameters in ({}, {"count": 1}):
            send.reset_mock()
            prepared = await _prepare(
                client,
                wrapper,
                {"tool_name": "rich_max", "parameters": parameters},
                unity_instance=PROJECT,
            )
            assert prepared["ready"] and prepared["scope"] == "input_schema"
            send.assert_not_awaited()
            call = prepared["prepared_call"]
            assert call["tool"] == wrapper
            result = await client.call_tool(wrapper, call["arguments"], raise_on_error=False)
            if parameters:
                assert result.structured_content["code"] == "invalid_custom_tool_parameters"
                send.assert_not_awaited()
            else:
                assert result.structured_content["success"] is True
                send.assert_awaited_once()
                assert send.await_args.args[1:4] == (PROJECT, "rich_max", {"mode": "auto"})

"""Compare preparation and exact replay for custom tool contracts and shared routing."""

from copy import deepcopy
from importlib import import_module
from types import SimpleNamespace
from unittest.mock import AsyncMock

from fastmcp import Client, FastMCP
from fastmcp.server.middleware import Middleware
import httpx
import pytest

from core.config import config
from models.models import ToolDefinitionModel, UnityInstanceInfo
import services.custom_tool_service as custom
from services.registry import operation_invocation
from services.tools import register_all_tools
from transport.legacy import unity_connection
from transport.unity_instance_middleware import UnityInstanceMiddleware


PROJECT = "Fixture@deadbeef"
PROJECT_PORT = 6400
OTHER_PROJECT = "Other@cafebabe"
MODES = ["legacy", "2026-07-28"]


class _FixtureRouter(UnityInstanceMiddleware):
    active_project = PROJECT

    async def on_call_tool(self, context, call_next):
        # Seed each request independently, including on sessionless clients.
        # Exercise the real selection reader and per-call override precedence.
        await self.set_active_instance(context.fastmcp_context, self.active_project)
        return await super().on_call_tool(context, call_next)


def _app(monkeypatch, *, project_scoped):
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(config, "transport_mode", "stdio")
    monkeypatch.setattr(custom.CustomToolService, "_instance", None)
    monkeypatch.delenv("UNITY_MCP_TOOL_GROUPS", raising=False)
    monkeypatch.setenv("UNITY_MCP_TOOL_PROFILE", "core")
    router = _FixtureRouter()
    target = UnityInstanceInfo(
        id=PROJECT,
        name="Fixture",
        hash="deadbeef",
        path="Fixture/Assets",
        port=PROJECT_PORT,
        status="running",
    )
    other = UnityInstanceInfo(
        id=OTHER_PROJECT,
        name="Other",
        hash="cafebabe",
        path="Other/Assets",
        port=6401,
        status="running",
    )
    pool = SimpleNamespace(discover_exact_instance=AsyncMock(return_value=[target, other]))
    monkeypatch.setattr(unity_connection, "get_unity_connection_pool", lambda: pool)
    monkeypatch.setattr(router, "_discover_instances", AsyncMock(return_value=[target, other]))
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
@pytest.mark.parametrize(
    "route,replace",
    [("global", False), ("manual", False), ("manual", True), ("wrapper", False), ("wrapper", True)],
)
async def test_refresh_preserves_default_json_type_through_replay(
    monkeypatch, mode, route, replace
):
    wrapper = route == "wrapper"
    app, service, send = _app(monkeypatch, project_scoped=wrapper)
    notify = AsyncMock()
    monkeypatch.setattr(custom.PluginHub, "_notify_mcp_tool_list_changed", notify)
    name = "rich_default"
    target = "execute_custom_tool" if wrapper else name
    draft = {"tool_name": name, "parameters": {}} if wrapper else {}
    source = ("global", "shared") if route == "global" else ("manual", "deadbeef")
    async with (
        Client(app, mode=mode, cache=False) as client,
        httpx.AsyncClient(
            transport=httpx.ASGITransport(app=app.http_app()), base_url="http://test"
        ) as registration,
    ):
        for revision, value in enumerate((2, 1, True, 1, False, 0, False, 0, 0.0), 1):
            schema = {"type": "object", "properties": {"value": {"default": value}}}
            for attempt in range(2):
                prior_sources = service._sources
                # Reversing the property order does not constitute a new definition.
                if attempt:
                    schema = dict(reversed(schema.items()))
                tool = ToolDefinitionModel(name=name, schema_version=1, input_schema=schema)
                if route == "global":
                    service.register_global_tools([tool])
                else:
                    response = await registration.post(
                        "/register-tools",
                        json={
                            "project_id": "deadbeef",
                            "tools": [tool.model_dump()],
                            "replace": replace,
                        },
                    )
                    assert response.status_code == 200
                    assert response.json()["replaced"] == (
                        [name] if revision > 1 or attempt else []
                    )
                    assert notify.await_count == revision
                assert service.catalog_revision(*source) == revision
                if attempt:
                    assert service._sources is prior_sources

            listed = {tool.name: tool.input_schema for tool in await client.list_tools()}
            if wrapper:
                assert target in listed and name not in listed
                [registered] = await service.list_registered_tools("deadbeef")
                current = registered.input_schema
            else:
                current = listed[name]
            default = current["properties"]["value"]["default"]
            assert type(default) is type(value) and default == value
            send.reset_mock()
            prepared = await _prepare(client, target, draft, unity_instance=PROJECT)
            assert prepared["ready"], prepared
            send.assert_not_awaited()
            call = prepared["prepared_call"]
            result = await client.call_tool(call["tool"], call["arguments"])
            assert not result.is_error
            send.assert_awaited_once()
            assert send.await_args.args[1:4] == (PROJECT, name, {"value": value})
            assert type(send.await_args.args[3]["value"]) is type(value)


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", MODES)
async def test_refresh_distinguishes_nested_input_and_output_enum_types(monkeypatch, mode):
    app, service, send = _app(monkeypatch, project_scoped=False)
    name = "rich_nested_enum"
    async with Client(app, mode=mode, cache=False) as client:
        for revision, (allowed, returned) in enumerate(
            ((1, 0), (True, 0), (True, False), (1, False), (1, 0)), 1
        ):
            nested = {"type": "object", "properties": {"value": {"enum": [allowed]}}}
            tool = ToolDefinitionModel(
                name=name,
                schema_version=1,
                input_schema={"type": "object", "properties": {"nested": nested}},
                output_data_schema={
                    "type": "object",
                    "properties": {"effect": {"enum": [returned]}},
                },
            )
            service.register_global_tools([tool])
            assert service.catalog_revision("global", "shared") == revision
            listed = next(item for item in await client.list_tools() if item.name == name)
            item = listed.input_schema["properties"]["nested"]["properties"]["value"]["enum"][0]
            assert type(item) is type(allowed)
            data = listed.output_schema["allOf"][0]["then"]["properties"]["data"]
            assert type(data["properties"]["effect"]["enum"][0]) is type(returned)
            send.reset_mock()
            invalid = {"nested": {"value": 1 if allowed is True else True}}
            assert not (await _prepare(client, name, invalid, unity_instance=PROJECT))["ready"]
            valid = {"nested": {"value": allowed}}
            call = (await _prepare(client, name, valid, unity_instance=PROJECT))["prepared_call"]
            send.assert_not_awaited()
            send.return_value = {"success": True, "data": {"effect": returned}}
            assert not (await client.call_tool(call["tool"], call["arguments"])).is_error
            send.assert_awaited_once()
            assert type(send.await_args.args[3]["nested"]["value"]) is type(allowed)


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
@pytest.mark.parametrize("owner", ["global", "project"])
@pytest.mark.parametrize("selector", ["action", "mode"])
async def test_rich_prepare_binds_the_described_operation(monkeypatch, mode, owner, selector):
    app, service, send = _app(monkeypatch, project_scoped=False)
    name = "rich_operation"
    tool = ToolDefinitionModel(
        name=name,
        schema_version=1,
        input_schema={
            "type": "object",
            "additionalProperties": False,
            "properties": {
                selector: {"type": "string", "enum": ["auto", "manual"], "default": "auto"},
            },
        },
    )
    if owner == "global":
        service.register_global_tools([tool])
    else:
        service._register_project_tools("deadbeef", [tool])

    async with Client(app, mode=mode, cache=False) as client:
        binding = {"tool": name, "operation": "auto", "unity_instance": PROJECT}
        described = await client.call_tool("manage_tools", {"action": "describe", **binding})
        descriptor = described.structured_content
        schema = descriptor["tool"]["input_schema"]
        assert schema["properties"][selector]["const"] == "auto"
        assert selector in schema["required"]
        assert descriptor["operation"]["invoke"]["arguments"][selector] == "auto"

        for draft in ({}, {selector: "auto"}, {selector: "auto", "unity_instance": None}):
            send.reset_mock()
            prepared = await _prepare(client, name, draft, operation="auto", unity_instance=PROJECT)
            call = prepared["prepared_call"]
            assert call == {
                "tool": name,
                "arguments": {selector: "auto", "unity_instance": PROJECT},
            }
            send.assert_not_awaited()
            assert not (await client.call_tool(call["tool"], call["arguments"])).is_error
            send.assert_awaited_once()
            assert send.await_args.args[1:4] == (PROJECT, name, {selector: "auto"})

        send.reset_mock()
        for draft in ({selector: "manual"}, {selector: "manual", "unity_instance": None}):
            conflict = await _prepare(client, name, draft, operation="auto", unity_instance=PROJECT)
            assert conflict["ready"] is False
            assert "prepared_call" not in conflict
            assert conflict["validation_errors"] == [{"path": f"/{selector}", "category": "const"}]
        send.assert_not_awaited()
        # The conflicting value is valid for the unselected tool contract.
        unselected = await _prepare(client, name, {selector: "manual"}, unity_instance=PROJECT)
        call = unselected["prepared_call"]
        assert not (await client.call_tool(call["tool"], call["arguments"])).is_error
        send.assert_awaited_once()
        assert send.await_args.args[1:4] == (PROJECT, name, {selector: "manual"})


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
        assert send.await_args.args[1:4] == (PROJECT, "rich_max", {"count": 1})


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", MODES)
async def test_rich_prepare_validates_nested_routing_before_stripping_it(monkeypatch, mode):
    app, service, send = _app(monkeypatch, project_scoped=False)
    service.register_global_tools([_rich("rich_max")])

    async with Client(app, mode=mode, cache=False) as client:
        for invalid in (123, 6400.0, True, OTHER_PROJECT, 6401):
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
@pytest.mark.parametrize("project_scoped", [False, True])
async def test_neutral_draft_selectors_replay_the_proved_project(monkeypatch, mode, project_scoped):
    app, service, send = _app(monkeypatch, project_scoped=project_scoped)
    service._register_project_tools("deadbeef", [_rich("rich_max")])
    router = next(item for item in app.middleware if isinstance(item, _FixtureRouter))
    name = "execute_custom_tool" if project_scoped else "rich_max"
    draft = {"tool_name": "rich_max", "parameters": {}} if project_scoped else {}
    async with Client(app, mode=mode, cache=False) as client:
        control = await _prepare(client, name, draft, unity_instance=PROJECT)
        assert control["prepared_call"] == {
            "tool": name,
            "arguments": {**draft, "unity_instance": PROJECT},
        }
        for neutral in (None, "", " \t"):
            raw = {**draft, "unity_instance": neutral}
            router.active_project = PROJECT
            send.reset_mock()
            result = await client.call_tool(name, raw)
            assert not result.is_error
            send.assert_awaited_once()
            assert send.await_args.args[1:4] == (PROJECT, "rich_max", {"mode": "auto"})

            send.reset_mock()
            prepared = await _prepare(client, name, raw, unity_instance=PROJECT)
            assert prepared["ready"] is True, prepared
            assert prepared["prepared_call"] == control["prepared_call"]
            send.assert_not_awaited()
            call = prepared["prepared_call"]
            router.active_project = OTHER_PROJECT
            assert not (await client.call_tool(call["tool"], call["arguments"])).is_error
            send.assert_awaited_once()
            assert send.await_args.args[1:4] == (PROJECT, "rich_max", {"mode": "auto"})

        send.reset_mock()
        for invalid in (PROJECT_PORT + 1, OTHER_PROJECT, 6400.0, True):
            refused = await _prepare(
                client, name, {**draft, "unity_instance": invalid}, unity_instance=PROJECT
            )
            assert refused["ready"] is False
            assert "prepared_call" not in refused
        send.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", MODES)
async def test_builtin_prepare_binds_the_selected_action_and_project(monkeypatch, mode):
    app, _, _ = _app(monkeypatch, project_scoped=False)
    scene = import_module("services.tools.manage_scene")
    built_in_send = AsyncMock(return_value={"success": True, "data": {}})
    monkeypatch.setattr(operation_invocation, "capture_target", AsyncMock(return_value=None))
    monkeypatch.setattr(scene, "send_with_unity_instance", built_in_send)
    monkeypatch.setattr(scene, "preflight", AsyncMock(return_value=None))
    async with Client(app, mode=mode, cache=False) as client:
        name = "scene_inspect"
        binding = {"operation": "get_active", "unity_instance": PROJECT}
        for draft in (
            {"action": "get_loaded_scenes", "unity_instance": ""},
            {"action": "get_active", "unity_instance": " " * (64 * 1024)},
        ):
            refused = await _prepare(client, name, draft, **binding)
            assert refused["ready"] is False and "prepared_call" not in refused
        prepared = await _prepare(client, name, {"unity_instance": ""}, **binding)
        call = prepared["prepared_call"]
        assert call == {
            "tool": name,
            "arguments": {"action": "get_active", "unity_instance": PROJECT},
        }
        built_in_send.assert_not_awaited()
        assert not (await client.call_tool(call["tool"], call["arguments"])).is_error
        built_in_send.assert_awaited_once()
        assert built_in_send.await_args.args[1:3] == (PROJECT, "scene_inspect")
        assert built_in_send.await_args.args[3]["action"] == "get_active"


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

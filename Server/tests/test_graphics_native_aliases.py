"""Graphics arguments must reach the same native reader through every adapter."""

import ast
import importlib
import json
from copy import deepcopy
from pathlib import Path
from unittest.mock import AsyncMock

import httpx
import pytest
from click.testing import CliRunner

from services.batch_member_checks import prepare_raw_command
from services.operation_permissions import (
    OperationPermissionError,
    Permission,
    authorize_operation,
    parse_permissions,
    required_permissions,
)
from services.registry.capability_catalog import CAPABILITIES


@pytest.fixture
def batch(monkeypatch):
    module = importlib.import_module("services.tools.batch_execute")
    monkeypatch.setattr(module, "authorize_remote_operation", AsyncMock())
    monkeypatch.setattr(module, "get_unity_instance_from_context", AsyncMock(return_value="owned"))
    monkeypatch.setattr(module, "_get_max_commands_from_editor_state", AsyncMock(return_value=100))
    # The current peer does not support graphics target previews. Capture the
    # wire arguments without manufacturing a signed preview or a successful write.
    send = AsyncMock(
        return_value={
            "success": False,
            "error": "Native operation is busy",
            "code": "operation_busy",
        }
    )
    monkeypatch.setattr(module, "send_with_unity_instance", send)
    return module


CASES = [
    ("manage_light_baking", "bake_start", "async_bake", "asyncBake", "async", False, True),
    ("manage_renderer_features", "feature_add", "feature_type", "featureType", "type", "A", "B"),
]
ROUTES = [
    ("batch_execute", {}),
    ("batch_validate", {"validate_only": True}),
    ("batch_validate", {"validate_only": True, "preview_scope": "targets"}),
    ("batch_apply_preview", {"preview": {"signature": "unchanged"}}),
]


def test_all_graphics_reader_renames_have_direct_and_batch_cases():
    adapter = Path(__file__).resolve().parents[1] / "src/services/tools/manage_graphics.py"
    tree = ast.parse(adapter.read_text(encoding="utf-8"))
    handler = next(
        node
        for node in tree.body
        if isinstance(node, ast.AsyncFunctionDef) and node.name == "manage_graphics"
    )
    arguments = {arg.arg for arg in handler.args.args}
    renames = {
        (value.id, key.value)
        for mapping in ast.walk(handler)
        if isinstance(mapping, ast.Dict)
        for key, value in zip(mapping.keys, mapping.values)
        if isinstance(key, ast.Constant)
        and isinstance(value, ast.Name)
        and key.value != value.id
        and value.id in arguments
    }
    assert renames == {(case[2], case[4]) for case in CASES}
    for feature, action, *_ in CASES:
        assert [
            tool.name
            for tool in CAPABILITIES
            if tool.source == "manage_graphics" and action in tool.native_actions
        ] == [feature]


def test_graphics_cli_and_raw_reach_the_same_native_fields(monkeypatch):
    from cli.main import cli
    from cli.utils import connection
    from tests.batch_fixtures import successful_batch

    requests = []

    def respond(request):
        requests.append(json.loads(request.content))
        if requests[-1]["type"] == "batch_execute":
            return httpx.Response(200, json=successful_batch(requests[-1]["params"]["commands"]))
        return httpx.Response(200, json={"success": True})

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )

    def invoke(*args):
        return CliRunner().invoke(cli, ["--no-project-context", "--format", "json", *args])

    for feature, action, snake, camel, native, value, other in CASES:
        args = (
            ["bake-start", "--sync"] if action == "bake_start" else ["feature-add", "--type", value]
        )
        typed = invoke("graphics", *args)
        assert typed.exit_code == 0, typed.output
        expected = {"action": action, native: value}
        assert requests[-1]["params"] == expected
        for fields in (
            {snake: value},
            {camel: value},
            {snake: value, camel: value},
            {camel: value, snake: value},
        ):
            params = {"action": action, **fields}
            raw = invoke("raw", feature, json.dumps(params))
            assert raw.exit_code == 0 and requests[-1]["params"] == expected
            inline = invoke("batch", "inline", json.dumps([{"tool": feature, "params": params}]))
            assert inline.exit_code == 0, inline.output
            assert requests[-1]["params"]["commands"] == [{"tool": feature, "params": expected}]
            before = len(requests)
            conflict = invoke("raw", feature, json.dumps({**params, native: other}))
            assert conflict.exit_code != 0 and len(requests) == before


@pytest.mark.asyncio
@pytest.mark.parametrize("feature,action,snake,camel,native,value,other", CASES)
async def test_graphics_native_parameters_survive_preparation_and_replay(
    batch, feature, action, snake, camel, native, value, other
):
    nested = {snake: other, native: value}
    expected = {"action": action, native: value, "properties": nested}
    for tool in ("manage_graphics", feature):
        for fields in (
            {snake: value},
            {camel: value},
            {native: value},
            {native: value, snake: value},
            {snake: value, camel: value},
            {camel: value, snake: value},
            {snake: value, camel: value, native: value},
            {native: value, camel: value, snake: value},
        ):
            params = {"action": action, **fields, "properties": nested}
            commands = [{"tool": tool, "params": params}]
            original = deepcopy(commands)
            assert prepare_raw_command(tool, params) == expected
            for route, options in ROUTES:
                raw = prepare_raw_command(route, {"commands": commands})
                assert raw["commands"] == [{"tool": tool, "params": expected}]
                assert prepare_raw_command(route, raw) == raw
                await batch.batch_execute(object(), commands, **options)
                _, _, sent_route, sent = batch.send_with_unity_instance.await_args.args
                assert sent_route == route
                assert sent["commands"] == raw["commands"]
                assert sent.get("preview") == options.get("preview")
                assert commands == original


@pytest.mark.asyncio
@pytest.mark.parametrize("feature,action,snake,camel,native,value,other", CASES)
async def test_graphics_conflicts_refuse_whole_envelope_before_effect(
    batch, feature, action, snake, camel, native, value, other
):
    for tool in ("manage_graphics", feature):
        for first, second in ((snake, camel), (snake, native), (camel, native)):
            for fields in ({first: value, second: other}, {second: other, first: value}):
                params = {"action": action, **fields}
                commands = [
                    {"tool": "manage_graphics", "params": {"action": "ping"}},
                    {"tool": tool, "params": params},
                ]
                with pytest.raises(ValueError, match="Conflicting"):
                    prepare_raw_command(tool, params)
                for route, options in ROUTES:
                    with pytest.raises(ValueError, match="Conflicting"):
                        prepare_raw_command(route, {"commands": commands})
                    with pytest.raises(ValueError, match="Conflicting"):
                        await batch.batch_execute(object(), commands, **options)
    batch.get_unity_instance_from_context.assert_not_awaited()
    batch.send_with_unity_instance.assert_not_awaited()


@pytest.mark.parametrize("route,options", ROUTES)
def test_scoped_batch_permissions_agree_before_and_after_graphics_preparation(route, options):
    read = parse_permissions({"unity_mcp_permissions": ["read"]}, strict=True)
    for feature, action, snake, camel, native, value, other in CASES:
        permission = Permission.RUN if action == "bake_start" else Permission.EDIT
        grants = parse_permissions({"unity_mcp_permissions": [permission.value]}, strict=True)
        for tool in ("manage_graphics", feature):
            for fields in (
                {snake: value, camel: value},
                {camel: value, snake: value},
                {native: value, snake: value, camel: value},
            ):
                body = {
                    **options,
                    "commands": [{"tool": tool, "params": {"action": action, **fields}}],
                }
                prepared = prepare_raw_command(route, body)
                for payload in (body, prepared, prepare_raw_command(route, prepared)):
                    for is_native in (False, True):
                        assert required_permissions(route, payload, native=is_native) == {
                            permission
                        }
                        authorize_operation(grants, route, payload, native=is_native)
                        with pytest.raises(OperationPermissionError):
                            authorize_operation(read, route, payload, native=is_native)
            for fields in (
                {snake: value, camel: other},
                {camel: other, snake: value},
                {native: other, snake: value, camel: value},
                {snake: value, camel: value, native: other},
            ):
                body = {
                    **options,
                    "commands": [{"tool": tool, "params": {"action": action, **fields}}],
                }
                for is_native in (False, True):
                    with pytest.raises(OperationPermissionError):
                        authorize_operation(grants, route, body, native=is_native)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "fields,error",
    [
        ({"renderer_index": 0, "rendererIndex": 0}, "conflicting names"),
        ({"featureTYPE": "A"}, "conflicting names"),
        ({"tYpe": "A"}, "conflicting names"),
        ({"unity_instance": "Other"}, "Per-command instance routing"),
        ({"unityInstance": "Other"}, "Per-command instance routing"),
    ],
)
async def test_graphics_does_not_bypass_other_batch_guards(batch, fields, error):
    params = {"action": "feature_add", "feature_type": "A", "featureType": "A", **fields}
    commands = [{"tool": "manage_renderer_features", "params": params}]
    with pytest.raises(ValueError, match=error):
        await batch.batch_execute(object(), commands)
    with pytest.raises(OperationPermissionError):
        required_permissions("batch_execute", {"commands": commands})
    batch.authorize_remote_operation.assert_not_awaited()
    batch.send_with_unity_instance.assert_not_awaited()


def test_only_graphics_reader_fields_are_renamed():
    params = {"action": "bake_start", "async_bake": False}
    assert prepare_raw_command("custom_baker", params) == params
    unrelated = {"action": "bake_status", "async_bake": False}
    assert prepare_raw_command("manage_graphics", unrelated) == unrelated
    assert prepare_raw_command("manage_light_baking", {"action": "bake_start"}) == {
        "action": "bake_start"
    }
    with pytest.raises(ValueError, match="Conflicting"):
        prepare_raw_command("manage_graphics", {**params, "async": 0})

"""Animation raw validates inner containers while retaining native wire contracts."""

import copy
import importlib
import json
from pathlib import Path
import re
import socket

import httpx
import pytest
from click.testing import CliRunner


@pytest.fixture
def dispatch(monkeypatch):
    """Use registered Click with synchronous JSON encoding and all I/O denied."""

    def denied(*_args, **_kwargs):
        raise AssertionError("Network or token access prohibited")

    for name in ("connect", "connect_ex", "bind", "listen"):
        monkeypatch.setattr(socket.socket, name, denied)
    for name in ("socketpair", "create_connection", "create_server", "getaddrinfo"):
        monkeypatch.setattr(socket, name, denied)
    monkeypatch.setattr(httpx.Client, "request", denied)
    monkeypatch.setattr(httpx.AsyncClient, "request", denied)
    monkeypatch.setenv("UNITY_MCP_DISABLE_TELEMETRY", "true")
    connection = importlib.import_module("cli.utils.connection")
    monkeypatch.setattr(connection, "read_local_auth_token", denied)
    calls = []
    raw = {
        "success": False,
        "error": "owned native rejection",
        "data": {"false": False, "zero": 0, "null": None, "partial": [0]},
    }

    def capture(tool, params, _config):
        httpx.Request(
            "POST", "http://127.0.0.1/api/command", json={"type": tool, "params": params}
        ).read()
        calls.append((tool, copy.deepcopy(params)))
        raise connection.UnityCommandError(copy.deepcopy(raw))

    monkeypatch.setattr(importlib.import_module("cli.commands.animation"), "run_command", capture)
    return importlib.import_module("cli.main").cli, calls, raw


@pytest.mark.parametrize(
    "properties", [[], False, True, 0, 1, "owned", "[]", "null", "false", '{"broken":']
)
@pytest.mark.parametrize("flattened", [False, True])
def test_malformed_inner_properties_reject_before_dispatch(dispatch, properties, flattened):
    cli, calls, _raw = dispatch
    payload = {"properties": properties}
    if flattened:
        payload["stateName"] = "Walk"
    result = CliRunner().invoke(
        cli,
        [
            "--format",
            "json",
            "animation",
            "raw",
            "animator_play",
            "Owned",
            "--params",
            json.dumps(payload),
        ],
    )
    assert result.exit_code != 0 and "properties" in result.output
    assert calls == []


@pytest.mark.parametrize(
    "properties",
    [
        None,
        {},
        '{ "speed":0,"enabled":false,"reference":null }',
        {"speed": 0, "enabled": False, "reference": None},
    ],
)
@pytest.mark.parametrize("flattened", [False, True])
def test_valid_representation_merge_and_native_response_preserved(dispatch, properties, flattened):
    cli, calls, raw = dispatch
    payload = {"properties": properties}
    if flattened:
        payload.update({"speed": 3, "stateName": "Walk"})
    result = CliRunner().invoke(
        cli,
        [
            "--format",
            "json",
            "animation",
            "raw",
            "animator_play",
            "Owned",
            "--params",
            json.dumps(payload),
        ],
    )
    assert result.exit_code == 1 and json.loads(result.stdout) == raw
    wire = {"action": "animator_play", "target": "Owned"}
    if flattened:
        nested = json.loads(properties) if isinstance(properties, str) else properties
        wire["properties"] = {"speed": 3, "stateName": "Walk", **(nested or {})}
    elif properties is not None:
        wire["properties"] = properties
    assert calls == [("manage_animation", wire)]


@pytest.mark.parametrize(
    "payload",
    [
        '{"expected_revision":"new","properties":{"expectedRevision":"old"}}',
        '{"properties":{"expected_revision":"new","expected_revision":"old"}}',
        '{"properties":{"motion":{"file_id":1,"fileId":2}}}',
        '{"clipPath":"Assets/A.anim","Properties":{"clip_path":"Assets/B.anim"}}',
        '{"expectedRevision":"new","pRoPeRties":{"expected_revision":"old"}}',
        '{"Properties":{},"properties":{}}',
        '{"CLIP_PATH":"Assets/A.anim","Properties":{"clipPath":"Assets/B.anim"}}',
        '{"properties":{"state_name":"Idle","stateName":"Walk"}}',
    ],
)
def test_raw_conflicting_edit_guards_never_reach_transport(dispatch, payload):
    cli, calls, _ = dispatch
    result = CliRunner().invoke(
        cli, ["--no-project-context", "animation", "raw", "clip_delete_curve", "--params", payload]
    )
    assert result.exit_code != 0 and not calls


def test_raw_case_variant_properties_preserves_agreeing_asset_and_authoring_options(dispatch):
    cli, calls, raw = dispatch
    path = "Assets/A.anim"
    props = {"clip_path": path, "loop": False}
    payload = {"clipPath": path, "Properties": props}
    result = CliRunner().invoke(
        cli,
        ["--format", "json", "animation", "raw", "clip_create", "--params", json.dumps(payload)],
    )
    assert result.exit_code == 1 and json.loads(result.stdout) == raw
    assert calls == [
        ("manage_animation", {"action": "clip_create", "clipPath": path, "properties": props})
    ]


def test_native_animation_aliases_match_the_public_parameter_boundary():
    from services.animator_actions import _NATIVE_PARAMETER_ALIASES, animation_property_key

    path = (
        Path(__file__).resolve().parents[2]
        / "MCPForUnity/Editor/Tools/Animation/ManageAnimation.cs"
    )
    source = path.read_text(encoding="utf-8-sig")
    table = source.split("Dictionary<string, string> ParamAliases =", 1)[1].split("};", 1)[0]
    pairs = dict(re.findall(r'\{\s*"(\w+)",\s*"(\w+)"\s*\}', table))
    assert pairs.keys() == _NATIVE_PARAMETER_ALIASES
    for alias, canonical in pairs.items():
        assert animation_property_key(alias.upper()) == animation_property_key(alias) == canonical
    assert animation_property_key("STATE_NAME", allow_aliases=False) != "stateName"


def test_raw_nested_alias_overrides_the_flat_native_spelling(dispatch):
    cli, calls, raw = dispatch
    payload = {"STATE_NAME": "Flat", "Properties": {"stateName": "Nested"}}
    result = CliRunner().invoke(
        cli,
        ["--format", "json", "animation", "raw", "animator_play", "--params", json.dumps(payload)],
    )
    assert result.exit_code == 1 and json.loads(result.stdout) == raw
    assert calls == [
        ("manage_animation", {"action": "animator_play", "properties": {"stateName": "Nested"}})
    ]


def test_flat_alias_conflict_is_rejected_by_direct_and_batch_animation_adapters():
    from services.animator_actions import guarded_animator_batch_member, guarded_animator_parameters

    params = {"action": "clip_create", "clipPath": "Assets/A.anim", "CLIP_PATH": "Assets/B.anim"}
    with pytest.raises(ValueError, match="Conflicting aliases"):
        guarded_animator_parameters(params)
    with pytest.raises(ValueError, match="Conflicting aliases"):
        guarded_animator_batch_member({"tool": "manage_animation", "params": params})


@pytest.mark.parametrize("surface", ["raw", "batch"])
def test_native_cli_duplicate_json_guard_is_refused_before_dispatch(dispatch, surface):
    cli, calls, _ = dispatch
    body = '{"action":"clip_delete_curve","properties":{"expected_revision":"stale","expected_revision":"fresh"}}'
    args = (
        ["raw", "manage_animation", body]
        if surface == "raw"
        else ["batch", "inline", '[{"tool":"manage_animation","params":' + body + "}]"]
    )
    result = CliRunner().invoke(cli, ["--no-project-context", *args])
    assert result.exit_code != 0 and not calls
    assert "duplicate" in result.output.lower() or "invalid json" in result.output.lower()


def test_batch_duplicate_policy_applies_to_animation_members_only():
    from cli.utils.parsers import native_json_params, parse_batch_commands

    members = '[{"tool":"manage_animation","params":{"action":"ping"}},{"tool":"other","params":{"label":1,"label":2}}]'
    expected = [
        {"tool": "manage_animation", "params": {"action": "ping"}},
        {"tool": "other", "params": {"label": 2}},
    ]
    assert parse_batch_commands(members) == expected
    assert (
        native_json_params("batch_execute", '{"commands":' + members + "}")["commands"] == expected
    )


@pytest.mark.parametrize(
    "arguments,payload",
    [
        (["controller_remove_layer"], {"layer_index": 1, "properties": {"layerIndex": 2}}),
        (["controller_get_info"], {"action": "controller_remove_layer"}),
        (["controller_assign", "ActorA"], {"target": "ActorB"}),
    ],
)
def test_disagreeing_operation_selectors_never_dispatch(dispatch, arguments, payload):
    cli, calls, _ = dispatch
    result = CliRunner().invoke(
        cli, ["animation", "raw", *arguments, "--params", json.dumps(payload)]
    )
    assert result.exit_code != 0 and calls == []


@pytest.mark.parametrize("other", ['[{"tool":"manage_asset"}]', '[{"tool":"manage_animation"}]'])
@pytest.mark.parametrize("reverse", [False, True])
def test_animation_in_either_duplicate_command_list_is_refused(other, reverse):
    from cli.utils.parsers import CLIInputError, native_json_params

    first, second = ('[{"tool":"manage_animation"}]', other)
    if reverse:
        first, second = second, first
    with pytest.raises(CLIInputError):
        native_json_params("batch_execute", '{"commands":' + first + ',"commands":' + second + "}")

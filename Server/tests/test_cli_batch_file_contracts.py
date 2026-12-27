"""Batch file inputs preserve Unicode and report local file errors cleanly."""

import builtins
import json
from pathlib import Path
import socket
import sys

import httpx
import pytest
from click.testing import CliRunner

from tests.batch_fixtures import successful_batch


@pytest.fixture
def batch_transport(monkeypatch, tmp_path):
    # Own application paths before importing the real CLI and connection code.
    for key in (
        "HOME",
        "USERPROFILE",
        "APPDATA",
        "XDG_DATA_HOME",
        "UNITY_MCP_LOG_DIR",
        "UNITY_MCP_STATUS_DIR",
    ):
        monkeypatch.setenv(key, str(tmp_path))
    monkeypatch.setenv("UNITY_MCP_DISABLE_TELEMETRY", "true")
    for key in (
        "UNITY_MCP_INSTANCE",
        "UNITY_MCP_FORMAT",
        "UNITY_MCP_HTTP_PORT",
        "UNITY_MCP_TIMEOUT",
    ):
        monkeypatch.delenv(key, raising=False)
    monkeypatch.setattr(Path, "home", lambda: tmp_path)

    def deny_network(*args, **kwargs):
        raise AssertionError("Batch tests must not access the network")

    monkeypatch.setattr(socket, "create_connection", deny_network)
    from cli.main import cli
    from cli.utils import connection

    requests, clients = [], []
    client_type = httpx.AsyncClient
    response = {"success": True, "data": {"results": []}}

    def respond(request):
        requests.append(json.loads(request.content))
        return httpx.Response(200, json=response)

    def client(**options):
        instance = client_type(transport=httpx.MockTransport(respond), **options)
        clients.append(instance)
        return instance

    monkeypatch.setattr(connection.httpx, "AsyncClient", client)
    monkeypatch.setattr(connection, "_auth_headers", lambda config: {})
    yield cli, requests, response
    assert all(instance.is_closed for instance in clients)


@pytest.mark.parametrize("key", ["unity_instance", "unityInstance"])
@pytest.mark.parametrize(
    "route", ["run", "inline", "batch_execute", "batch_validate", "batch_apply_preview"]
)
@pytest.mark.parametrize("envelope", [True, False])
def test_instance_is_selected_only_on_the_outer_batch(
    batch_transport, tmp_path, route, key, envelope
):
    cli, requests, _ = batch_transport
    command = {
        "tool": "manage_gameobject",
        "params": {"action": "modify", "target": "Marker", "position": [5, 0, 0]},
    }
    commands = [command, {**command, "params": {**command["params"], key: "B@test"}}]
    if envelope:
        commands[1] = {**command, key: "B@test"}
    if route == "inline":
        args = ["batch", route, json.dumps(commands)]
    elif route == "run":
        path = tmp_path / "commands.json"
        path.write_text(json.dumps(commands), encoding="utf-8")
        args = ["batch", route, str(path)]
    else:
        args = ["raw", route, json.dumps({"commands": commands})]
    result = CliRunner().invoke(cli, ["--instance", "A@test", *args])
    assert not requests
    assert result.exit_code and "unity_instance" in result.output


def test_duplicate_script_edits_are_rejected_across_sources(batch_transport, tmp_path):
    cli, requests, _ = batch_transport
    raw = '[{"startLine":1,"startCol":3,"endLine":1,"endCol":4,"newText":"X","newText":""}]'
    file = tmp_path / "edit.json"
    file.write_text(raw)
    for source in (raw, "@" + str(file), "-"):
        result = CliRunner().invoke(
            cli,
            ["script", "edit", "Assets/Foo.cs", "--edits", source, "--expected-sha", "a" * 64],
            input=raw,
        )
        assert result.exit_code != 0
    assert not requests


@pytest.mark.parametrize(
    "tool,params",
    [
        ("manage_audio", {"searchMethod": "by_id", "search_method": "by_name"}),
        ("manage_vfx", {"componentIndex": 0, "properties": {"component_index": 99}}),
        ("manage_vfx", {"component_index": 0, "properties": '{"componentIndex":99}'}),
    ],
)
def test_batch_rejects_conflicting_selectors_before_send(batch_transport, tool, params):
    cli, requests, _ = batch_transport
    commands = json.dumps([{"tool": tool, "params": params}])
    result = CliRunner().invoke(cli, ["batch", "inline", commands])
    assert result.exit_code != 0 and not requests


def test_vfx_refuses_duplicate_selector_containers_before_dispatch(batch_transport):
    cli, requests, _ = batch_transport
    params = '{"properties":{"componentIndex":99},"properties":{},"duration":4}'
    commands = '[{"tool":"manage_vfx","params":' + params + "}]"
    for args in (
        ["vfx", "raw", "particle_set_main", "Fire", "--params", params],
        ["raw", "manage_vfx", params],
        ["batch", "inline", commands],
    ):
        assert CliRunner().invoke(cli, args).exit_code != 0
        assert not requests


@pytest.mark.parametrize("name", ["properties", "Properties", "PROPERTIES"])
def test_vfx_raw_preserves_nested_component_index(batch_transport, name):
    cli, requests, _ = batch_transport
    args = ["vfx", "raw", "particle_set_main", "Fire", "--params"]
    result = CliRunner().invoke(
        cli, [*args, json.dumps({name: {"componentIndex": 99}, "duration": 4})]
    )
    assert result.exit_code == 0, result.output
    assert requests[-1]["params"]["properties"] == {"componentIndex": 99, "duration": 4}
    for extra in [
        {"Properties": {}, "properties": {"componentIndex": 99}},
        {name: {"componentIndex": 99}, "component_index": 0},
    ]:
        result = CliRunner().invoke(cli, [*args, json.dumps(extra)])
        assert result.exit_code != 0 and len(requests) == 1


@pytest.mark.parametrize("batch", [None, "batch_execute", "batch_validate", "batch_apply_preview"])
def test_raw_cli_does_not_dispatch_ignored_mutation_inputs(batch_transport, batch):
    cli, requests, _ = batch_transport

    def invoke(tool, params):
        body = {"commands": [{"tool": tool, "params": params}]} if batch else params
        return CliRunner().invoke(cli, ["raw", batch or tool, json.dumps(body)])

    for tool in ("manage_ui", "manage_gameobject"):
        for value in (True, False):
            result = invoke(tool, {"action": "delete", "preview": value})
            assert result.exit_code != 0 and "preview" in result.output
    assert not requests
    invoke("manage_script", {"action": "delete", "name": "Foo", "path": "Assets/Nest.cs"})
    assert len(requests) == 1
    sent = requests[0]["params"]
    assert (sent["commands"][0]["params"] if batch else sent)["path"] == "Assets/Nest.cs/"


@pytest.mark.parametrize("surface", ["run", "inline", "raw_batch", "raw_animator"])
@pytest.mark.parametrize("flag", [True, "true"])
def test_explicit_runtime_setter_at_real_cli_transport(batch_transport, tmp_path, surface, flag):
    cli, requests, response = batch_transport
    params = {
        "action": "animator_set_enabled",
        "runtimeOnly": flag,
        "properties": {"runtimeOnly": False},
    }
    custom = {"tool": "Custom", "params": {"Field_": None, "Field": False}}
    commands = [custom, {"tool": "manage_animation", "params": params}]
    if surface != "raw_animator":
        response.update(successful_batch(commands))
    args = []
    if surface == "run":
        path = tmp_path / "batch.json"
        path.write_text(json.dumps(commands), encoding="utf-8")
        args = ["batch", "run", str(path)]
    elif surface == "inline":
        (tmp_path / "Assets").mkdir()
        (tmp_path / "ProjectSettings").mkdir()
        (tmp_path / "ProjectSettings/ProjectVersion.txt").write_text("m_EditorVersion: 6000.0")
        args = [
            "--instance",
            "Fixture@aaaaaaaaaaaaaaaa",
            "--expect-project",
            str(tmp_path),
            "batch",
            "inline",
            json.dumps(commands),
        ]
    elif surface == "raw_batch":
        args = ["raw", "batch_execute", json.dumps({"commands": commands})]
    else:
        args = ["raw", "manage_animation", json.dumps(params)]

    result = CliRunner().invoke(cli, args)
    if flag is not True:
        assert result.exit_code != 0 and requests == []
        return
    assert result.exit_code == 0, result.output
    assert len(requests) == 1
    payload = requests[0]["params"]
    if surface != "raw_animator":
        assert payload["commands"][0] == custom
        payload = payload["commands"][1]["params"]
    if surface == "inline":
        assert requests[0]["expected_project"] == {"root": str(tmp_path.resolve())}
    assert payload == {**params, "action": "animator_set_enabled_runtime"}


@pytest.mark.parametrize("name", ["Caf\u00e9", "\uc601\uc6c5", "\U0001f680"])
@pytest.mark.parametrize("legacy_encoding", [False, True])
def test_utf8_file_preserves_unicode_at_real_http_boundary(
    batch_transport, tmp_path, monkeypatch, name, legacy_encoding
):
    cli, requests, response = batch_transport
    commands = [{"tool": "manage_gameobject", "params": {"action": "create", "name": name}}]
    response.update(successful_batch(commands))
    path = tmp_path / "commands.json"
    path.write_text(json.dumps(commands, ensure_ascii=False), encoding="utf-8")
    if legacy_encoding:
        # Real TextIOWrapper decoding; only the ambient encoding is controlled.
        def locale_open(file, mode="r", **kwargs):
            kwargs.setdefault("encoding", "cp1252")
            return builtins.open(file, mode, **kwargs)

        monkeypatch.setattr(sys.modules["cli.commands.batch"], "open", locale_open, raising=False)
    result = CliRunner().invoke(
        cli,
        [
            "--instance",
            "Owned@aaaa1111",
            "--format",
            "json",
            "batch",
            "run",
            str(path),
            "--parallel",
            "--fail-fast",
        ],
    )
    assert result.exit_code == 0, result.output
    assert json.loads(result.stdout) == response
    assert requests == [
        {
            "type": "batch_execute",
            "unity_instance": "Owned@aaaa1111",
            "params": {"commands": commands, "parallel": True, "failFast": True},
        }
    ]


@pytest.mark.parametrize("format", ["text", "json", "table"])
def test_invalid_utf8_has_diagnostic_and_does_not_send(batch_transport, tmp_path, format):
    cli, requests, _ = batch_transport
    path = tmp_path / "commands.json"
    path.write_bytes(b'["\xff"]')
    result = CliRunner().invoke(cli, ["--format", format, "batch", "run", str(path)])
    assert result.exit_code == 1
    assert isinstance(result.exception, SystemExit)
    if format == "json":
        payload = json.loads(result.stdout)
        assert payload["code"] == "invalid_json_input"
        assert "UTF-8" in payload["error"]
        assert result.stderr == ""
    else:
        assert "UTF-8" in result.stderr
        assert result.stdout == ""
    assert requests == []


@pytest.mark.parametrize("entry", ["run", "inline"])
@pytest.mark.parametrize("case", ["bom_at_limit", "over_limit", "non_finite"])
def test_batch_file_admission_is_consistent(batch_transport, tmp_path, entry, case):
    from cli.utils.parsers import MAX_JSON_INPUT_BYTES

    cli, requests, response = batch_transport
    commands = [{"tool": "manage_scene", "params": {"action": "get_active"}}]
    response.update(successful_batch(commands))
    payload = b"\xef\xbb\xbf" + json.dumps(commands).encode()
    if case == "non_finite":
        payload = b'[{"tool":"owned","params":{"value":1e999}}]'
    else:
        payload = payload.ljust(MAX_JSON_INPUT_BYTES + (case == "over_limit"), b" ")
    path = tmp_path / "commands.json"
    path.write_bytes(payload)
    argument = str(path) if entry == "run" else "@" + str(path)
    result = CliRunner().invoke(cli, ["--format", "json", "batch", entry, argument])
    if case == "bom_at_limit":
        assert result.exit_code == 0, result.output
        assert requests == [{"type": "batch_execute", "params": {"commands": commands}}]
    else:
        assert result.exit_code == 1
        payload = json.loads(result.stdout)
        assert payload["code"] == "invalid_json_input"
        assert ("4 MiB" if case == "over_limit" else "Invalid JSON") in payload["error"]
        assert result.stderr == ""
        assert requests == []


@pytest.mark.parametrize("destination", ["directory", "missing_parent"])
def test_template_write_failure_has_local_diagnostic(batch_transport, tmp_path, destination):
    cli, requests, _ = batch_transport
    path = tmp_path if destination == "directory" else tmp_path / "missing" / "commands.json"
    result = CliRunner().invoke(cli, ["batch", "template", "--output", str(path)])
    assert result.exit_code == 1
    assert isinstance(result.exception, SystemExit)
    assert "Error writing template file" in result.stderr
    assert "Template written" not in result.output
    assert requests == []


def test_stdout_template_and_owned_file_roundtrip(batch_transport, tmp_path):
    cli, requests, response = batch_transport
    stdout = CliRunner().invoke(cli, ["batch", "template"])
    assert stdout.exit_code == 0, stdout.output
    commands = json.loads(stdout.stdout)
    response.update(successful_batch(commands))
    assert commands[1]["params"]["primitiveType"] == "Cube"
    assert commands[2]["params"]["componentType"] == "Rigidbody"
    path = tmp_path / "template.json"
    written = CliRunner().invoke(cli, ["batch", "template", "--output", str(path)])
    assert written.exit_code == 0, written.output
    assert json.loads(path.read_text(encoding="utf-8")) == commands
    executed = CliRunner().invoke(cli, ["--format", "json", "batch", "run", str(path)])
    assert executed.exit_code == 0, executed.output
    assert json.loads(executed.stdout) == response
    assert requests == [{"type": "batch_execute", "params": {"commands": commands}}]


def test_preview_and_guarded_apply_roundtrip(batch_transport, tmp_path):
    from tests.test_batch_target_preview import receipt

    cli, requests, response = batch_transport
    commands = [{"tool": "manage_gameobject", "params": {"action": "modify", "target": 42}}]
    path = tmp_path / "commands.json"
    saved = tmp_path / "preview.json"
    path.write_text(json.dumps(commands), encoding="utf-8")
    response.update(receipt(commands))
    args = ["--format", "json", "--instance", "Demo@aaaaaaaaaaaaaaaa", "batch"]
    result = CliRunner().invoke(cli, [*args, "preview", str(path)])
    assert result.exit_code == 0, result.output
    saved.write_text(result.stdout, encoding="utf-8")
    assert requests[-1]["type"] == "batch_validate"
    assert requests[-1]["params"] == {"commands": commands, "previewScope": "targets"}

    guard = response["data"]["preview"]
    response.clear()
    response.update(successful_batch(commands))
    applied = CliRunner().invoke(cli, [*args, "apply", str(path), "--preview", str(saved)])
    assert applied.exit_code == 0, applied.output
    assert requests[-1]["type"] == "batch_apply_preview"
    assert requests[-1]["params"] == {"commands": commands, "preview": guard}
    assert [row["unity_instance"] for row in requests] == ["Demo@aaaaaaaaaaaaaaaa"] * 2

    response.clear()
    response.update({"success": False, "error": "stale_preview"})
    commands[0]["params"]["target"] = 51
    path.write_text(json.dumps(commands), encoding="utf-8")
    stale = CliRunner().invoke(cli, [*args, "apply", str(path), "--preview", str(saved)])
    assert stale.exit_code == 1
    assert json.loads(stale.stdout)["error"] == "stale_preview"
    assert requests[-1]["params"] == {"commands": commands, "preview": guard}
    assert [row["type"] for row in requests] == [
        "batch_validate",
        "batch_apply_preview",
        "batch_apply_preview",
    ]


@pytest.mark.parametrize("case", ["incomplete", "wrong_scope", "wrong_member", "missing_guard"])
def test_apply_refuses_unusable_preview_before_dispatch(batch_transport, tmp_path, case):
    from tests.test_batch_target_preview import receipt

    cli, requests, _ = batch_transport
    commands = [{"tool": "manage_asset", "params": {"action": "rename"}}]
    path, saved = tmp_path / "commands.json", tmp_path / "preview.json"
    value = receipt(commands, complete=case != "incomplete")
    if case == "wrong_scope":
        value["data"]["validation"]["scope"] = "action_names"
    if case == "wrong_member":
        value["data"]["validation"]["items"][0]["tool"] = "manage_scene"
    if case == "missing_guard":
        value["data"].pop("preview")
    path.write_text(json.dumps(commands), encoding="utf-8")
    saved.write_text(json.dumps(value), encoding="utf-8")
    result = CliRunner().invoke(
        cli, ["--format", "json", "batch", "apply", str(path), "--preview", str(saved)]
    )
    assert result.exit_code == 1
    assert json.loads(result.stdout)["code"] == "invalid_batch_preview"
    assert requests == []


def test_preview_rejects_peer_without_a_target_receipt(batch_transport, tmp_path):
    cli, requests, _ = batch_transport
    path = tmp_path / "commands.json"
    path.write_text('[{"tool":"manage_scene","params":{"action":"get_active"}}]', encoding="utf-8")
    result = CliRunner().invoke(cli, ["--format", "json", "batch", "preview", str(path)])
    assert result.exit_code == 1
    assert json.loads(result.stdout)["code"] == "invalid_batch_preview"
    assert [row["type"] for row in requests] == ["batch_validate"]

"""Script dependencies must survive both Unity response adapters."""

import hashlib
import importlib
import json
from pathlib import Path
import re
import struct
from unittest.mock import AsyncMock

import pytest

from core.config import config
from tests.integration.test_stdio_async_admission import ResponseSocket
from tests.test_script_preparation import prepared
from transport import unity_transport
from transport.legacy import unity_connection as uc

tools = importlib.import_module("services.tools.script_apply_edits")
scripts = importlib.import_module("services.tools.manage_script")
refresh = importlib.import_module("services.tools.refresh_unity")
OWNER = "Owned@" + "a" * 16


@pytest.fixture(params=["stdio", "http"])
def peer(monkeypatch, request):
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(unity_transport, "_is_http_transport", lambda: request.param == "http")
    for module in (tools, scripts):
        monkeypatch.setattr(
            module, "get_unity_instance_from_context", AsyncMock(return_value=OWNER)
        )
    monkeypatch.setattr(refresh, "wait_for_editor_ready", AsyncMock(return_value=(True, 0)))

    def connect(respond):
        async def hub(instance, command, params, **kwargs):
            assert instance == OWNER and command == "manage_script"
            return respond(params)

        class Socket(ResponseSocket):
            def sendall(self, payload):
                if self.header_pending:
                    assert len(payload) == 8
                    self.header_pending = False
                    return
                self.header_pending = True
                command = json.loads(payload)
                assert command["type"] == "manage_script"
                value = json.dumps(respond(command["params"])).encode()
                self.buffer = struct.pack(">Q", len(value)) + value

        connection = uc.UnityConnection(
            port=6400, instance_id=OWNER, sock=Socket(), use_framing=True
        )
        pool = uc.UnityConnectionPool()
        pool._connections[OWNER] = connection
        monkeypatch.setattr(uc, "_unity_connection_pool", pool)
        monkeypatch.setattr(uc, "get_unity_connection", lambda _: connection)
        monkeypatch.setattr(uc, "read_status_file", lambda *_: None)
        monkeypatch.setattr(unity_transport.PluginHub, "send_command_for_instance", hub)

    return connect


PHASES = ["validate_edit", "read", "preview_text_edits", "apply_text_edits", "preview_edit", "edit"]
FILE_ACTIONS = [
    *PHASES,
    "get_sha",
    "preview_script_buffer",
    "apply_prepared_script",
    "create",
    "delete",
    "update",
    "validate",
]
SET_ACTIONS = ["prepare_change_set", "apply_change_set", "get_change_set", "recover_change_set"]


def test_receipt_matrix_covers_native_actions():
    source = (Path(__file__).parents[2] / "MCPForUnity/Editor/Tools/ManageScript.cs").read_text(
        encoding="utf-8"
    )
    router = source.split("string action = actionResult.Value.ToLowerInvariant();", 1)[1].split(
        "default:", 1
    )[0]
    assert set(re.findall(r'case "([a-z_]+)":', router)) == set(FILE_ACTIONS)
    assert set(re.findall(r'action == "([a-z_]+_change_set)"', router)) == set(SET_ACTIONS)


@pytest.mark.asyncio
@pytest.mark.parametrize("action", [*FILE_ACTIONS, *SET_ACTIONS])
async def test_script_action_spelling_and_layers(peer, action):
    params = {"action": action.title()}
    if action in FILE_ACTIONS:
        params.update(name="Foo", path="Assets")

    def respond(received):
        assert received == params
        handler = {"success": True, "data": {"action": action}}
        reply = {"status": "success", "result": handler}
        if layer == "outer":
            reply["dispatch"] = "unknown"
        elif layer == "handler":
            handler["_mcp_status"] = "pending"
        elif layer == "data":
            handler["data"]["started"] = False
        elif layer == "action":
            handler["data"]["action"] = "other"
        return reply

    peer(respond)
    for layer in ("clean", "outer", "handler", "data", "action"):
        result = await unity_transport.send_with_unity_instance(
            uc.async_send_command_with_retry, OWNER, "manage_script", params
        )
        assert result["success"] is (layer == "clean"), (layer, result)


@pytest.mark.asyncio
@pytest.mark.parametrize("path", ["Assets/Foo.cs", "Assets/Foo.cs/Foo.cs", "Assets/Other.cs"])
async def test_dual_file_candidates_must_agree_across_frames(peer, path):
    peer(
        lambda params: {
            "status": "success",
            "data": {"path": path},
            "result": {"success": True, "data": {"path": "Assets/Foo.cs", "contents": ""}},
        }
    )
    result = await scripts.manage_script(None, "read", "Foo", "Assets/Foo.cs")
    assert result["success"] is (path == "Assets/Foo.cs")


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "signal", [{"status": "pending"}, {"lineWindowApplied": True}, {"truncated": True}]
)
@pytest.mark.parametrize("public", ["text", "structured"])
async def test_coordinate_conversion_requires_complete_read(peer, signal, public):
    calls = []

    def respond(params):
        calls.append(params["action"])
        return {
            "status": "success",
            "result": {"success": True, "data": {"contents": "class Foo {}", **signal}},
        }

    peer(respond)
    if public == "text":
        result = await scripts.apply_text_edits(
            None, "Assets/Foo.cs", [{"range": [0, 0], "text": "// x"}]
        )
    else:
        result = await tools.script_apply_edits(
            None, "Foo", "Assets", [{"op": "append", "text": "// x"}]
        )
    assert calls == ["read"], result
    assert result["success"] is False


@pytest.mark.asyncio
@pytest.mark.parametrize("case", ["pending", "conflict", "clean"])
async def test_ambiguous_create_needs_confirmed_missing_file(peer, case):
    calls = []

    def respond(params):
        calls.append(params["action"])
        if params["action"] == "get_sha":
            return {
                "status": "success",
                "_mcp_status": "pending" if case == "pending" else "complete",
                "data": {"path": "Assets/Foo.cs/Foo.cs" if case == "conflict" else "Assets/Foo.cs"},
                "result": {"success": False, "error": "Script not found at 'Assets/Foo.cs'."},
            }
        assert params["path"] == "Assets"
        return {"status": "success", "result": {"success": True, "data": {"path": "Assets/Foo.cs"}}}

    peer(respond)
    result = await scripts.manage_script(
        None, "create", "Foo", "Assets/Foo.cs", "class Foo {}", verification="off"
    )
    assert calls == (["get_sha", "create"] if case == "clean" else ["get_sha"]), result
    assert result["success"] is (case == "clean")


@pytest.mark.asyncio
@pytest.mark.parametrize("phase", [None, *PHASES, "get_sha"])
@pytest.mark.parametrize("signal", [{"_mcp_status": "pending"}, {"dispatch": "not_dispatched"}])
async def test_mixed_edit_stops_at_unconfirmed_phase(peer, phase, signal):
    calls = []
    text = "class Foo {}\n"

    def respond(params):
        nonlocal text
        action = params["action"]
        calls.append(action)
        digest = hashlib.sha256(text.encode()).hexdigest()
        handler = {"success": True}
        if action == "read":
            handler["data"] = {"contents": text}  # Legacy path omission.
        elif action.startswith("preview_"):
            handler = prepared(text, text + "// next\n")
            if phase == "get_sha":
                handler = {"success": False, "error": "unsupported"}
        elif action == "apply_text_edits":
            assert params["precondition_sha256"] == digest
            text = tools._preview_text_spans(text, params["edits"])
            handler["data"] = {"editsApplied": 1, "source_saved": True}
            if phase != "get_sha":
                handler["data"]["sha256"] = hashlib.sha256(text.encode()).hexdigest()
        elif action == "get_sha":
            handler["data"] = {"sha256": digest}
            text += "// unrelated\n"
        elif action == "edit":
            assert phase == "get_sha" or params["precondition_sha256"] == digest
            text += "// structural\n"
            handler["data"] = {"editsApplied": 1, "source_saved": True}
        return {"status": "success", "result": handler, **(signal if action == phase else {})}

    peer(respond)
    result = await tools.script_apply_edits(
        AsyncMock(),
        "Foo",
        "Assets",
        [
            {"op": "append", "text": "// first\n"},
            {"op": "insert_method", "replacement": "void M() {}"},
        ],
        {"verification": "off"},
    )
    expected = PHASES[:4] + ["get_sha"] if phase == "get_sha" else PHASES
    assert calls == (expected[: expected.index(phase) + 1] if phase else expected), result
    assert result["success"] is (phase is None), result
    if phase in ("get_sha", "preview_edit", "edit"):
        assert result["data"]["committed_phases"] == ["text"]
        assert result["data"]["retry_safe"] is False
        assert "// first" in text
    if phase == "get_sha":
        assert text.endswith("// unrelated\n")
    if phase == "apply_text_edits":
        assert "committed_phases" not in result["data"]

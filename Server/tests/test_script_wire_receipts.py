"""Script dependencies must survive both Unity response adapters."""

import hashlib
import importlib
import json
from pathlib import Path
import re
import struct
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from core.config import config
from services.verification.runner import VerificationRunner
from services.verification.service import VerificationService
from tests.integration.test_stdio_async_admission import ResponseSocket
from tests.test_script_preparation import prepared
from transport import unity_transport
from transport.legacy import unity_connection as uc

tools = importlib.import_module("services.tools.script_apply_edits")
scripts = importlib.import_module("services.tools.manage_script")
refresh = importlib.import_module("services.tools.refresh_unity")
changes = importlib.import_module("services.tools.script_change_set")
OWNER = "Owned@" + "a" * 16


@pytest.fixture(params=["stdio", "http"])
def peer(monkeypatch, request):
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(unity_transport, "_is_http_transport", lambda: request.param == "http")
    for module in (tools, scripts, changes):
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
            candidate = (
                tools._preview_text_spans(text, params["edits"])
                if action == "preview_text_edits"
                else text + "// structural\n"
            )
            handler = prepared(text, candidate)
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


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "case",
    [
        "saved",
        "legacy",
        "legacy_zero",
        "no_op",
        "failed_refresh",
        "prepared",
        "false_save",
        "unapplied",
        "wrong_count",
        "preview",
        "outer_preview",
        "outer_no_op",
        "outer_data_refusal",
        "conflicting_uri",
        "conflicting_absolute_path",
        "false_no_op",
        "wrong_saved_sha",
        "wrong_saved_bytes",
        "wrong_wrapper_bytes",
    ],
)
async def test_mixed_edit_requires_a_text_effect_before_structural_dispatch(peer, case):
    calls = []
    text = "class Foo {}\n"
    proceed = case in {"saved", "legacy", "no_op"}

    def respond(params):
        nonlocal text
        action = params["action"]
        calls.append(action)
        handler = {"success": True}
        reply = {"status": "success", "result": handler}
        if action == "read":
            handler["data"] = {"contents": text}
        elif action.startswith("preview_"):
            candidate = (
                tools._preview_text_spans(text, params["edits"])
                if action == "preview_text_edits"
                else text + "// structural\n"
            )
            reply["result"] = prepared(text, candidate)
        elif action == "apply_text_edits":
            candidate = tools._preview_text_spans(text, params["edits"])
            data = handler["data"] = {
                "path": "Assets/Foo.cs",
                "source_saved": True,
                "editsApplied": 1,
                "sha256": hashlib.sha256(candidate.encode()).hexdigest(),
            }
            if case == "prepared":
                reply["result"] = prepared(text, candidate)
            elif case == "false_save":
                data["source_saved"] = False
            elif case == "unapplied":
                data["applied"] = False
            elif case == "wrong_count":
                data["editsApplied"] = 2
            elif case == "legacy_zero":
                handler["data"] = {"editsApplied": 0, "scheduledRefresh": False}
            elif case == "preview":
                data["preview"] = True
            elif case == "outer_preview":
                reply["preview"] = True
            elif case == "outer_no_op":
                reply["no_op"] = True
            elif case == "outer_data_refusal":
                reply["data"] = {"success": False}
            elif case == "conflicting_uri":
                handler["uri"] = "mcpforunity://path/Assets/Other.cs"
            elif case == "conflicting_absolute_path":
                data.update(project_root="C:/Unity", absolute_path="C:/Unity/Assets/Other.cs")
            elif case == "false_no_op":
                handler["data"] = {
                    "path": "Assets/Foo.cs",
                    "uri": "mcpforunity://path/Assets/Foo.cs",
                    "no_op": True,
                    "editsApplied": 0,
                    "scheduledRefresh": False,
                    "sha256": hashlib.sha256(text.encode()).hexdigest(),
                }
            elif case == "wrong_saved_sha":
                data.update(sha256=hashlib.sha256(text.encode()).hexdigest())
            elif case == "wrong_saved_bytes":
                data.update(bytes_sha256=hashlib.sha256(text.encode()).hexdigest())
            elif case == "wrong_wrapper_bytes":
                reply["data"] = {"bytes_sha256": hashlib.sha256(text.encode()).hexdigest()}
            elif case == "no_op":
                assert candidate == text
                data.update(source_saved=False, applied=False, editsApplied=0, no_op=True)
            else:
                text = candidate
                if case == "legacy":
                    data.pop("source_saved")
                    data.pop("path")
                if case == "failed_refresh":
                    handler.update(success=False, error="Refresh failed")
                    data.update(refresh_status="failed", refresh_attempted=True)
        elif action == "edit":
            assert params["precondition_sha256"] == hashlib.sha256(text.encode()).hexdigest()
            text += "// structural\n"
            handler["data"] = {"editsApplied": 1, "source_saved": True}
        return reply

    peer(respond)
    result = await tools.script_apply_edits(
        AsyncMock(),
        "Foo",
        "Assets",
        [
            {"op": "append", "text": "" if case == "no_op" else "// first\n"},
            {"op": "insert_method", "replacement": "void M() {}"},
        ],
        {"verification": "off"},
    )
    assert calls == (PHASES if proceed else PHASES[:4]), result
    assert result["success"] is proceed
    committed = result["data"].get("committed_phases", [])
    assert ("text" in committed) is ("// first" in text)
    assert ("structured" in committed) is ("// structural" in text) is proceed
    if case == "failed_refresh":
        assert result["data"]["recovery_action"] == "refresh_then_resume_remaining"


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["public_text", "text", "structured", "mixed"])
@pytest.mark.parametrize("matches", [False, True])
async def test_each_uninterrupted_edit_agrees_with_its_native_candidate(peer, route, matches):
    original = "class Foo {}\n"
    text_candidate = original + "// first\n"
    calls = []

    def digest(value):
        return hashlib.sha256(value.encode()).hexdigest()

    def respond(params):
        action = params["action"]
        calls.append(action)
        if action == "validate_edit":
            return {"success": True}
        if action == "read":
            return {"success": True, "data": {"contents": original}}
        text_action = action in {"preview_text_edits", "apply_text_edits"}
        current = text_candidate if route == "mixed" and not text_action else original
        candidate = text_candidate if text_action else current + "// structural\n"
        if action.startswith("preview_"):
            return prepared(current, candidate)
        assert action in {"apply_text_edits", "edit"}
        saved = candidate if matches or route == "mixed" and text_action else current
        return {
            "success": True,
            "data": {"source_saved": True, "editsApplied": 1, "sha256": digest(saved)},
        }

    peer(lambda params: {"status": "success", "result": respond(params)})
    if route == "public_text":
        result = await scripts.apply_text_edits(
            AsyncMock(),
            "Assets/Foo.cs",
            [{"startLine": 2, "startCol": 1, "endLine": 2, "endCol": 1, "newText": "// first\n"}],
            precondition_sha256=digest(original),
            options={"verification": "off"},
        )
    else:
        edits = []
        if route != "structured":
            edits.append({"op": "append", "text": "// first\n"})
        if route != "text":
            edits.append({"op": "insert_method", "replacement": "void M() {}"})
        result = await tools.script_apply_edits(
            AsyncMock(), "Foo", "Assets", edits, {"verification": "off"}
        )
    assert calls.count("apply_text_edits") == int(route != "structured")
    assert calls.count("edit") == int(route in {"structured", "mixed"})
    assert result["success"] is matches, result
    if not matches:
        assert result["code"] == "edit_unconfirmed"
        assert result["data"]["retry_safe"] is False
        if route == "mixed":
            assert result["data"]["committed_phases"] == ["text"]


@pytest.mark.asyncio
@pytest.mark.parametrize("matches", [False, True])
@pytest.mark.parametrize("explicit_save", [False, True])
async def test_prepared_text_digest_is_required_on_the_dependent_read(peer, matches, explicit_save):
    text = "class Foo {}\n"
    calls = []

    def respond(params):
        nonlocal text
        action = params["action"]
        calls.append(action)
        if action == "read":
            return {"success": True, "data": {"contents": text}}
        if action == "preview_text_edits":
            return prepared(text, tools._preview_text_spans(text, params["edits"]))
        if action == "apply_text_edits":
            data = {"path": "Assets/Foo.cs", "editsApplied": 1}
            if matches or explicit_save:
                text = tools._preview_text_spans(text, params["edits"])
            if explicit_save:
                data["source_saved"] = True
            return {"success": True, "data": data}
        if action == "get_sha":
            if not matches and explicit_save:
                text += "// unrelated\n"
            digest = hashlib.sha256(text.encode()).hexdigest()
            return {"success": True, "data": {"sha256": digest, "bytes_sha256": digest}}
        if action == "preview_edit":
            return prepared(text, text + "// structural\n")
        return {"success": True}

    peer(lambda params: {"status": "success", "result": respond(params)})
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
    assert calls == PHASES[:4] + ["get_sha"] + (PHASES[4:] if matches else [])
    assert result["success"] is matches
    if not matches:
        assert result["data"].get("committed_phases", []) == (["text"] if explicit_save else [])
        assert result["data"].get("source_saved", False) is explicit_save
        assert result["data"]["retry_safe"] is False


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "marker",
    [
        {"uri": "mcpforunity://path-v2/Assets/Dir%20One/Foo.cs"},
        {"uri": "mcpforunity://path-v2/Assets/Dir%20One/Other.cs"},
        {"uri": "mcpforunity://path-v2/Assets/Dir%20One%2fFoo.cs"},
        {"uri": "mcpforunity://path-v2/Assets/%ff/Foo.cs"},
        {"success": False},
        {"status": "error"},
        {"preview": True},
    ],
)
async def test_verification_requires_confirmed_get_sha_even_on_matching_bytes(peer, marker):
    path = "Assets/Dir One/Foo.cs"
    digest = "a" * 64
    body = {"path": path, "bytes_sha256": digest, **marker}
    peer(lambda params: {"status": "success", "result": {"success": True, "data": body}})

    async def native(command, params, deadline):
        assert params == {"action": "get_sha", "name": "Foo", "path": "Assets/Dir One"}
        return await unity_transport.send_with_unity_instance(
            uc.async_send_command_with_retry, OWNER, command, params
        )

    observed = {}
    owner = SimpleNamespace(
        expected_sources={path: {"bytes_sha256": digest}},
        check=AsyncMock(),
        until=lambda _: 5,
        io=SimpleNamespace(native=native),
        stage=lambda name, state, rows: observed.update({name: (state, rows)}),
    )
    await VerificationRunner.observe_saved_sources(owner, "saved_source_final")
    state, rows = observed["saved_source_final"]
    ok = marker.get("uri") == "mcpforunity://path-v2/Assets/Dir%20One/Foo.cs"
    assert state == ("passed" if ok else "incomplete")
    assert rows["files"][0]["matches_saved_source"] is ok


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "action,phase,state",
    [
        ("prepare", "prepared", "prepared"),
        ("status", "applied", "confirmed"),
        ("apply", "applied", "confirmed"),
        ("recover", "compensated", "restored"),
        ("recover", "applied", "confirmed"),
    ],
)
async def test_direct_change_set_receipts_keep_native_identity(
    peer, monkeypatch, action, phase, state
):
    # ScriptChangeSet.Reply reports current manifest state, including on a read-only recovery.
    path, identity = "Assets/Foo.cs", "a" * 32
    original = hashlib.sha256(b"class Foo {}").hexdigest()
    candidate = hashlib.sha256(b"class Foo { int field; }").hexdigest()
    row = {
        "path": path,
        "state": state,
        "recorded_state": state,
        "original_bytes_sha256": original,
        "candidate_bytes_sha256": candidate,
        "observed_bytes_sha256": candidate if state == "confirmed" else original,
        "replace_returned": state != "prepared",
        "reason": "original_bytes_restored" if state == "restored" else "",
    }
    data = {
        "change_set_id": identity,
        "phase": phase,
        "files": [row],
        "interrupted": False,
        "recovery_manifest": f"Library/MCPForUnity/ScriptChangeSets/{identity}/manifest.json",
        "filesystem_transaction": False,
        "callback_rollback": False,
        "refresh_status": "not_requested",
        "project_compilation": False,
        "limitations": ["Per-file validation does not establish cross-file semantic correctness."],
    }
    calls = []

    def respond(params):
        calls.append(params["action"])
        return {"status": "success", "result": {"success": True, "code": None, "data": data}}

    peer(respond)
    start = AsyncMock(return_value={"success": True, "data": {"state": "running"}})
    monkeypatch.setattr(VerificationService, "start_edit", start)
    args = {"change_set_id": identity}
    if action == "prepare":
        args = {
            "files": [
                changes.ScriptChangeFile(
                    path=path, expected_bytes_sha256=original, contents="class Foo { int field; }"
                )
            ]
        }
    ctx = SimpleNamespace(fastmcp=SimpleNamespace())
    result = await changes.script_change_set(
        ctx, action, **args, verification="auto" if action == "apply" else "off"
    )
    assert calls == [("get" if action == "status" else action) + "_change_set"]
    assert result["success"] is True
    assert result["data"]["files"] == [row]
    assert start.await_count == int(action == "apply")
    if action == "apply":
        assert start.await_args.kwargs["expected_sources"] == {path: {"bytes_sha256": candidate}}

"""Exercise script editing through the real SDK independently of legacy test stubs."""

import os
from pathlib import Path
import subprocess
import sys
import textwrap

import pytest


def test_modern_sdk_script_edit_preserves_locator_and_replacement():
    # Given: a fresh SDK process with only the Unity wire boundary substituted.
    code = textwrap.dedent("""
        import asyncio
        import importlib
        from fastmcp import Client, FastMCP
        from core.logging_decorator import log_execution
        from core.telemetry_decorator import telemetry_tool
        tools = importlib.import_module("services.tools.script_apply_edits")
        sent = []
        async def instance(ctx):
            return None
        async def read(*args, **kwargs):
            contents = {"Unicode": "😀x", "Fuzzy": "XY YX"}.get(args[3]["name"], "name=abc")
            return {"success": True, "data": {"contents": contents}}
        async def write(ctx, target, command, params, **kwargs):
            sent.append((command, params))
            return {"success": True}
        tools.get_unity_instance_from_context = instance
        tools.send_with_unity_instance = read
        tools.send_mutation = write
        server = FastMCP("script-contract")
        wrapped = log_execution("script_apply_edits", "Tool")(tools.script_apply_edits)
        wrapped = telemetry_tool("script_apply_edits")(wrapped)
        server.tool(name="script_apply_edits")(wrapped)
        async def main():
            async with Client(server, mode="2026-07-28") as client:
                result = await client.call_tool("script_apply_edits", {
                    "name": "Foo.cs", "path": "Assets/Scripts",
                    "edits": [{"op": "regex_replace", "pattern": r"name=(\\w+)", "replacement": "$1=value"}],
                })
                assert result.structured_content["success"] is True
                command, params = sent[0]
                assert command == "manage_script"
                assert (params["name"], params["path"]) == ("Foo", "Assets/Scripts")
                assert params["edits"][0]["newText"] == "abc=value"
                assert len(params["precondition_sha256"]) == 64
                unicode_result = await client.call_tool("script_apply_edits", {
                    "name": "Unicode", "path": "Assets/Scripts",
                    "edits": [{"range": {"start": {"line": 0, "character": 2}, "end": {"line": 0, "character": 3}}, "newText": "Z"}],
                })
                assert unicode_result.structured_content["success"] is True
                span = sent[-1][1]["edits"][0]
                assert (span["startCol"], span["endCol"], span["newText"]) == (2, 3, "Z")
                # Request both edits so the single-anchor preference does not select only the last.
                fuzzy = await client.call_tool("script_apply_edits", {
                    "name": "Fuzzy", "path": "Assets/Scripts",
                    "edits": [{"op": "regex_replace", "pattern": r"\\m(?:Y){i<=1}\\M", "count": 2, "replacement": "Z"}],
                })
                assert fuzzy.structured_content["success"] is True
                spans = sent[-1][1]["edits"]
                assert sorted((s["startCol"], s["endCol"], s["newText"]) for s in spans) == [(1, 3, "Z"), (4, 6, "Z")], spans
                print("real modern SDK script edit passed")
        asyncio.run(main())
    """)
    # When: the client validates and invokes the production decorated Python tool.
    result = subprocess.run(
        [sys.executable, "-c", code],
        capture_output=True,
        text=True,
        timeout=20,
        env={**os.environ, "UNITY_MCP_DISABLE_TELEMETRY": "true"},
    )
    # Then: its requested file/replacement and precondition survive the actual SDK stack.
    assert result.returncode == 0, result.stdout + result.stderr
    assert "real modern SDK script edit passed" in result.stdout


@pytest.mark.parametrize("mode", ["legacy", "2026-07-28"])
@pytest.mark.parametrize("old_peer", [False, True])
def test_ordered_sdk_public_options_digests_and_projection(mode, old_peer):
    """Real SDK negotiation/wrappers; the native boundary remains controlled."""
    code = f"MODE = {mode!r}\nOLD_PEER = {old_peer!r}\n" + textwrap.dedent(r"""
        import asyncio
        from unittest.mock import AsyncMock
        from fastmcp import Client, FastMCP
        from core.logging_decorator import log_execution
        from core.telemetry_decorator import telemetry_tool
        from tests.test_script_preparation import OrderedWire, ordered_edits, tools
        native = OrderedWire()
        native.bom = True
        if OLD_PEER:
            native.fail_action = "preview_script_buffer"
        tools.get_unity_instance_from_context = native.select
        tools.send_with_unity_instance = native.send
        tools.send_mutation = native.legacy
        server = FastMCP("ordered-script-contract")
        wrapped = log_execution("script_apply_edits", "Tool")(tools.script_apply_edits)
        server.tool(name="script_apply_edits")(telemetry_tool("script_apply_edits")(wrapped))
        async def main():
            async with Client(server, mode=MODE) as client:
                arguments = {"name": "Foo.cs", "path": "Assets", "edits": ordered_edits(),
                             "options": {"mixed_order": "request", "preview": True}}
                result = await client.call_tool("script_apply_edits", arguments)
                response = result.structured_content
                if OLD_PEER:
                    assert response["success"] is False, response
                    assert "Unknown action:" in response.get("error", ""), response
                    assert [p["action"] for p, _ in native.calls] == ["preview_script_buffer"]
                    assert not native.commits and not native.legacy_writes
                else:
                    assert response["success"] is True, response
                    data = response["data"]
                    assert data["ordering"] == "request" and data["bom"] is True
                    assert data["candidate_bytes_sha256"] != data["candidate_sha256"]
                    assert data["new_contents"].endswith("void Added() { int value = 1; }\n}\n")
                    arguments["options"] = {"mixed_order": "request",
                        "precondition_bytes_sha256": data["original_bytes_sha256"],
                        "candidate_bytes_sha256": data["candidate_bytes_sha256"]}
                    applied = await client.call_tool("script_apply_edits", arguments)
                    assert applied.structured_content["data"]["applied"] is True
                    assert applied.structured_content["data"]["bytes_sha256"] == data["candidate_bytes_sha256"]
                    assert len(native.commits) == 1 and not native.legacy_writes
                print("ordered SDK contract passed", MODE, OLD_PEER)
        asyncio.run(main())
    """)
    result = subprocess.run(
        [sys.executable, "-B", "-c", code],
        cwd=Path(__file__).resolve().parents[1],
        check=False,
        capture_output=True,
        text=True,
        timeout=25,
        env={**os.environ, "UNITY_MCP_DISABLE_TELEMETRY": "true"},
    )
    assert result.returncode == 0, result.stdout + result.stderr
    assert "ordered SDK contract passed" in result.stdout


def test_modern_sdk_script_literal_formatting_and_preview():
    code = textwrap.dedent(r"""
        import asyncio
        import importlib
        import hashlib
        from fastmcp import Client, FastMCP
        from core.logging_decorator import log_execution
        from core.telemetry_decorator import telemetry_tool
        tools = importlib.import_module("services.tools.script_apply_edits")
        scripts = importlib.import_module("services.tools.manage_script")
        sent = []
        preview_actions = []
        async def instance(ctx):
            return None
        async def read(*args, **kwargs):
            original = "middle\r\n"
            params = args[3]
            if params.get("options", {}).get("preview"):
                assert params["action"] in ("preview_edit", "preview_text_edits")
                preview_actions.append(params["action"])
                candidate = original + params["edits"][0]["replacement"] if params["action"] == "preview_edit" else tools._preview_text_spans(original, params["edits"])
                sha = lambda value: hashlib.sha256(value.encode("utf-8")).hexdigest()
                return {"success": True, "data": {
                    "preview": True, "complete": True, "truncated": False,
                    "original_contents": original, "new_contents": candidate,
                    "original_sha256": sha(original), "sha256": sha(original),
                    "candidate_sha256": sha(candidate), "candidate_bytes_sha256": sha(candidate),
                    "project_root": "C:/Unity", "absolute_path": "C:/Unity/Assets/Foo.cs", "path": "Assets/Foo.cs",
                    "encoding": "utf-8", "bom": False, "editsApplied": 0, "editsPrepared": 0 if original == candidate else 1, "scheduledRefresh": False, "no_op": original == candidate,
                }}
            return {"success": True, "data": {"contents": original, "sha256": "previous"}}
        async def write(ctx, target, command, params, **kwargs):
            sent.append(params)
            return {"success": True}
        tools.get_unity_instance_from_context = instance
        tools.send_with_unity_instance = read
        tools.send_mutation = write
        scripts.get_unity_instance_from_context = instance
        scripts.send_with_unity_instance = read
        scripts.send_mutation = write
        server = FastMCP("formatting-contract")
        wrapped = log_execution("script_apply_edits", "Tool")(tools.script_apply_edits)
        server.tool(name="script_apply_edits")(telemetry_tool("script_apply_edits")(wrapped))
        server.tool(name="apply_text_edits")(scripts.apply_text_edits)
        async def main():
            async with Client(server, mode="2026-07-28") as client:
                payload = '\tconst string value = @"first\nsecond";\n'
                arguments = {"name": "Foo", "path": "Assets", "edits": [{"op": "append", "text": payload}]}
                result = await client.call_tool("script_apply_edits", arguments)
                assert result.structured_content["success"] is True
                assert sent[-1]["edits"][0]["newText"] == payload
                assert len(sent[-1]["precondition_sha256"]) == 64
                preview = await client.call_tool("script_apply_edits", {**arguments, "options": {"preview": True}})
                assert preview.structured_content["success"] is True
                assert len(sent) == 1
                assert ' middle\r\n' in preview.structured_content["data"]["diff"]
                assert preview.structured_content["data"]["new_contents"] == "middle\r\n" + payload
                assert preview.structured_content["data"]["native_apply"]["status"] == "verification_required"
                snippet = 'void Added()\n{\n\tconst string s = @"a\nb";\n}'
                structural_preview = await client.call_tool("script_apply_edits", {
                    "name": "Foo", "path": "Assets", "edits": [{"op": "insert_method", "position": "before", "beforeMethodName": "Existing", "replacement": snippet}], "options": {"preview": True},
                })
                assert structural_preview.structured_content["success"] is True
                assert structural_preview.structured_content["data"]["new_contents"] == "middle\r\n" + snippet
                assert structural_preview.structured_content["data"]["editsApplied"] == 0
                public_text_preview = await client.call_tool("apply_text_edits", {
                    "uri": "Assets/Foo.cs", "edits": [{"startLine": 1, "startCol": 1, "endLine": 1, "endCol": 1, "newText": "// native\n"}], "options": {"preview": True},
                })
                assert public_text_preview.structured_content["success"] is True
                assert len(sent) == 1
                assert preview_actions == ["preview_text_edits", "preview_text_edits", "preview_edit", "preview_text_edits"]
                structured = await client.call_tool("script_apply_edits", {
                    "name": "Foo", "path": "Assets", "edits": [{"op": "insert_method", "position": "before", "beforeMethodName": "Existing", "replacement": snippet}],
                })
                assert structured.structured_content["success"] is True
                assert sent[-1]["action"] == "edit"
                assert sent[-1]["edits"][0]["replacement"] == snippet
                assert sent[-1]["edits"][0]["beforeMethodName"] == "Existing"
                print("real SDK formatting contract passed")
        asyncio.run(main())
    """)
    result = subprocess.run(
        [sys.executable, "-c", code],
        capture_output=True,
        text=True,
        timeout=20,
        env={**os.environ, "UNITY_MCP_DISABLE_TELEMETRY": "true"},
    )
    assert result.returncode == 0, result.stdout + result.stderr
    assert "real SDK formatting contract passed" in result.stdout

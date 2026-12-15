"""A changed file alone is not proof that a disconnected mutation succeeded."""

import base64
import importlib
import hashlib
from unittest.mock import AsyncMock

import pytest

refresh = importlib.import_module("services.tools.refresh_unity")
scripts = importlib.import_module("services.tools.manage_script")
structured = importlib.import_module("services.tools.script_apply_edits")


@pytest.mark.asyncio
@pytest.mark.parametrize("structured_first", [False, True])
@pytest.mark.parametrize(
    "failure", ["structured", "text_refresh", "structured_refresh", "transport", "signature"]
)
async def test_mixed_failure_retains_committed_bytes(
    monkeypatch, tmp_path, structured_first, failure
):
    # Given a real source file behind the native transport boundary.
    source = tmp_path / "Foo.cs"
    source.write_bytes(b"class Foo {}\n")
    calls = []

    async def native(_sender, _instance, _command, params):
        calls.append(params["action"])
        match params["action"]:
            case "preview_edit" if failure == "signature":
                from tests.test_script_preparation import prepared

                return prepared(source.read_text(), "\ufeff" + source.read_text())
            case "validate_edit":
                return {"success": True}
            case "read":
                return {"success": True, "data": {"contents": source.read_text()}}
            case "get_sha":
                return {
                    "success": True,
                    "data": {"sha256": hashlib.sha256(source.read_bytes()).hexdigest()},
                }
        raise AssertionError(params)

    async def mutate(_ctx, _instance, _command, params, **_kwargs):
        action = params["action"]
        calls.append(action)
        if action == "edit" and failure == "transport":
            raise ConnectionError("lost structured result")
        if action == "edit" and failure == "structured":
            return {
                "success": False,
                "error": "Method Missing not found",
                "data": {"source_saved": False},
            }
        if action == "apply_text_edits":
            source.write_bytes(source.read_bytes() + params["edits"][0]["newText"].encode())
        else:
            source.write_bytes(source.read_bytes().replace(b"class Foo", b"class Changed"))
        refresh_failed = failure == (
            "text_refresh" if action == "apply_text_edits" else "structured_refresh"
        )
        return {
            "success": not refresh_failed,
            "error": "injected refresh failure" if refresh_failed else None,
            "data": {
                "source_saved": True,
                "sha256": hashlib.sha256(source.read_bytes()).hexdigest(),
                "refresh_status": "failed" if refresh_failed else "requested",
            },
        }

    monkeypatch.setattr(
        structured, "get_unity_instance_from_context", AsyncMock(return_value="Game@01234567")
    )
    monkeypatch.setattr(structured, "send_with_unity_instance", native)
    monkeypatch.setattr(structured, "send_mutation", mutate)
    edits = [
        {"op": "append", "text": "// appended\n"},
        {"op": "replace_method", "methodName": "Missing", "replacement": "void Missing() {}"},
    ]
    if structured_first:
        edits.reverse()

    # When a later phase fails, even if the original request lists the structured edit first.
    response = await structured.script_apply_edits(AsyncMock(), "Foo", "Assets", edits)

    # Then the public receipt describes the committed prefix without inviting a replay.
    expected = (
        b"class Changed {}\n// appended\n"
        if failure == "structured_refresh"
        else b"class Foo {}\n// appended\n"
    )
    assert source.read_bytes() == expected
    assert response["success"] is False
    data = response["data"]
    assert data["source_saved"] is True
    assert data["outcome"] == "partial"
    assert data["path"] == "Assets/Foo.cs"
    assert data["committed_sha256"] == hashlib.sha256(expected).hexdigest()
    assert data["failed_phase"] == ("text" if failure == "text_refresh" else "structured")
    assert data["retry_safe"] is False
    assert data["recovery_action"] == (
        "refresh_then_resume_remaining"
        if failure == "text_refresh"
        else "refresh_only"
        if failure == "structured_refresh"
        else "inspect_then_resume_remaining"
    )
    assert data["phase_results"][0]["response"]["data"]["source_saved"] is True
    assert calls.count("apply_text_edits") == 1
    assert calls.count("edit") == (0 if failure in ("text_refresh", "signature") else 1)
    if failure == "signature":
        assert response["code"] == "ambiguous_script_signature"
        assert data["sha256"] == data["committed_sha256"]
    if failure == "transport":
        assert "sha256" not in data


@pytest.mark.asyncio
async def test_mixed_noop_before_failure_does_not_claim_publication(monkeypatch, tmp_path):
    # Given an unchanged on-disk source and the native editor's explicit no-op receipt.
    source = tmp_path / "Foo.cs"
    original = b"class Foo {}\n"
    source.write_bytes(original)
    digest = hashlib.sha256(original).hexdigest()
    monkeypatch.setattr(structured, "get_unity_instance_from_context", AsyncMock(return_value=None))
    monkeypatch.setattr(
        structured,
        "send_with_unity_instance",
        AsyncMock(
            side_effect=[
                {"success": True},
                {"success": True, "data": {"contents": original.decode()}},
            ]
        ),
    )
    monkeypatch.setattr(
        structured,
        "send_mutation",
        AsyncMock(
            side_effect=[
                {"success": True, "data": {"no_op": True, "editsApplied": 0, "sha256": digest}},
                {"success": False, "error": "Method Missing not found"},
            ]
        ),
    )
    # When a text identity edit is followed by a structural rejection.
    response = await structured.script_apply_edits(
        AsyncMock(),
        "Foo",
        "Assets",
        [
            {"op": "regex_replace", "pattern": "Foo", "replacement": "Foo"},
            {"op": "delete_method", "methodName": "Missing"},
        ],
    )
    # Then success without publication must not become a committed-prefix claim.
    assert source.read_bytes() == original
    assert response["success"] is False
    assert response["data"].get("source_saved") is not True
    assert not response["data"].get("committed_phases")
    assert response["data"]["phase_results"][0]["response"]["data"]["no_op"] is True


@pytest.mark.asyncio
@pytest.mark.parametrize("observed", ["b" * 64, "a" * 64, None])
async def test_changed_sha_without_expected_result_is_not_verified(monkeypatch, observed):
    send = AsyncMock(return_value={"success": True, "data": {"sha256": observed}})
    monkeypatch.setattr(refresh.unity_transport, "send_with_unity_instance", send)
    assert not await refresh.verify_edit_by_sha("Game@01234567", "Foo", "Assets", "a" * 64)


@pytest.mark.asyncio
@pytest.mark.parametrize("observed,verified", [("b" * 64, True), ("c" * 64, False), (None, False)])
async def test_verification_requires_the_exact_expected_result(monkeypatch, observed, verified):
    send = AsyncMock(
        return_value={"success": True, "data": {"sha256": observed, "path": "Assets/Foo.cs"}}
    )
    monkeypatch.setattr(refresh.unity_transport, "send_with_unity_instance", send)
    assert (
        await refresh.verify_edit_by_sha(
            "Game@01234567", "Foo", "Assets", "a" * 64, expected_sha="b" * 64
        )
        is verified
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("kind", ["text", "structured"])
async def test_disconnected_public_edit_reports_unconfirmed_without_replay(monkeypatch, kind):
    async def disconnected(ctx, instance, command, params, *, verify_after_disconnect):
        return await verify_after_disconnect()

    for module in (scripts, structured):
        monkeypatch.setattr(
            module, "get_unity_instance_from_context", AsyncMock(return_value="Game@01234567")
        )
        monkeypatch.setattr(module, "send_mutation", disconnected)
        monkeypatch.setattr(
            module,
            "send_with_unity_instance",
            AsyncMock(return_value={"success": True, "data": {"sha256": "a" * 64}}),
        )
    monkeypatch.setattr(
        refresh.unity_transport,
        "send_with_unity_instance",
        AsyncMock(return_value={"success": True, "data": {"sha256": "b" * 64}}),
    )
    if kind == "text":
        result = await scripts.apply_text_edits(
            AsyncMock(),
            "Assets/Foo.cs",
            [{"startLine": 1, "startCol": 1, "endLine": 1, "endCol": 1, "newText": "// requested"}],
            precondition_sha256="a" * 64,
        )
    else:
        result = await structured.script_apply_edits(
            AsyncMock(),
            "Foo",
            "Assets",
            [{"op": "insert_method", "replacement": "void Added() {}"}],
        )
    assert result["success"] is False
    assert result["data"]["execution_status"] == "unknown"
    assert result["data"]["retry_safe"] is False


@pytest.mark.asyncio
@pytest.mark.parametrize("entrypoint", ["create_script", "manage_script"])
@pytest.mark.parametrize(
    "requested,readback,created",
    [
        ("class Foo {}", {"contents": "class Foo {}"}, True),
        ("class Foo {}", {"contents": "class Existing {}"}, False),
        ("class Foo {}", {"contents": "class Foo {}", "path": "Assets/Other/Foo.cs"}, False),
        ("class Foo {}", {"contents": "class Foo {}", "path": None}, False),
        ("// 😀 café\r\nclass Foo {}\r\n", {"contents": "// 😀 café\r\nclass Foo {}\r\n"}, True),
        ("class Foo {}\r\n", {"contents": "class Foo {}\n"}, False),
        ("\ufeffclass Foo {}", {"contents": "class Foo {}"}, False),
        ("", {"contents": ""}, False),
        ("", {"contents": "class Foo {}\n"}, False),
        ("class Foo {}", {}, False),
        ("class Foo {}", {"contents": None}, False),
        (
            "class Foo {}",
            {
                "contentsEncoded": True,
                "encodedContents": base64.b64encode(b"class Foo {}").decode("ascii"),
            },
            True,
        ),
        ("class Foo {}", {"contentsEncoded": True, "encodedContents": "%%%"}, False),
        ("class Foo {}", {"contentsEncoded": True, "encodedContents": "/w=="}, False),
    ],
)
async def test_disconnected_creation_requires_expected_contents(
    monkeypatch, entrypoint, requested, readback, created
):
    # Given a lost create response and readback from the actual recovery boundary.
    disconnect = {"success": False, "error": "connection closed"}
    sender = AsyncMock(
        side_effect=[
            disconnect,
            {"success": True, "data": {"path": "Assets/Scripts/Foo.cs", **readback}},
        ]
    )
    monkeypatch.setattr(scripts, "get_unity_instance_from_context", AsyncMock(return_value=None))
    monkeypatch.setattr(scripts, "send_with_unity_instance", sender)
    monkeypatch.setattr(refresh.unity_transport, "send_with_unity_instance", sender)
    monkeypatch.setattr(refresh, "wait_for_editor_ready", AsyncMock(return_value=(True, 0)))

    # When either creation entrypoint attempts to verify its requested final result.
    if entrypoint == "create_script":
        response = await scripts.create_script(AsyncMock(), "Assets/Scripts/Foo.cs", requested)
    else:
        response = await scripts.manage_script(
            AsyncMock(), "create", "Foo", "Assets/Scripts", requested
        )

    # Then only exact content evidence confirms creation; uncertainty never replays it.
    assert response["success"] is created
    if not created:
        assert response == disconnect
    assert [call.args[3]["action"] for call in sender.await_args_list] == ["create", "read"]


@pytest.mark.asyncio
async def test_disconnected_default_template_creation_remains_unconfirmed(monkeypatch):
    disconnect = {"success": False, "error": "connection closed"}
    sender = AsyncMock(
        side_effect=[disconnect, {"success": True, "data": {"contents": "class Foo {}\n"}}]
    )
    monkeypatch.setattr(scripts, "get_unity_instance_from_context", AsyncMock(return_value=None))
    monkeypatch.setattr(scripts, "send_with_unity_instance", sender)
    monkeypatch.setattr(refresh.unity_transport, "send_with_unity_instance", sender)
    monkeypatch.setattr(refresh, "wait_for_editor_ready", AsyncMock(return_value=(True, 0)))

    response = await scripts.manage_script(AsyncMock(), "create", "Foo", "Assets/Scripts")

    assert response == disconnect
    assert [call.args[3]["action"] for call in sender.await_args_list] == ["create", "read"]


@pytest.mark.asyncio
async def test_manage_script_can_read_a_window_after_native_full_read_limit(monkeypatch):
    from fastmcp import Client, FastMCP

    async def native(_sender, _instance, _command, params, **_kwargs):
        if params.get("start_line") != 2 or params.get("line_count") != 1:
            return {"success": False, "code": "script_read_limit"}
        return {"success": True, "data": {"contents": "second line\n", "lineWindowApplied": True}}

    monkeypatch.setattr(scripts, "get_unity_instance_from_context", AsyncMock(return_value=None))
    monkeypatch.setattr(scripts, "send_with_unity_instance", native)
    server = FastMCP("script-read-window-test")
    server.tool(scripts.manage_script)

    async with Client(server) as client:
        result = await client.call_tool(
            "manage_script",
            {"action": "read", "name": "Foo", "path": "Assets", "start_line": 2, "line_count": 1},
        )

    assert result.structured_content == {
        "success": True,
        "message": "Operation successful.",
        "data": {"contents": "second line\n", "lineWindowApplied": True},
    }


@pytest.mark.asyncio
@pytest.mark.parametrize("target", ["Assets/Foo.cs", "Assets/Foo.cs/Foo.cs"])
async def test_recovery_binds_the_native_proposal_to_one_file(monkeypatch, target):
    from tests.test_script_preparation import prepared

    proposed = prepared("class Foo {}", "class Foo { int x; }")
    proposed["data"].update(path=target, absolute_path="C:/UnityProject/" + target)
    params = {"action": "edit", "name": "Foo", "path": "Assets/Foo.cs"}
    original, expected = await refresh.prepare_edit_recovery(
        None, params, AsyncMock(return_value=proposed)
    )
    assert original and expected
    assert params["path"] == ("Assets" if target == "Assets/Foo.cs" else "Assets/Foo.cs/")
    for path in ("Assets/Foo.cs", "Assets/Foo.cs/Foo.cs", None):
        monkeypatch.setattr(
            refresh.unity_transport,
            "send_with_unity_instance",
            AsyncMock(return_value={"success": True, "data": {"sha256": expected, "path": path}}),
        )
        assert await refresh.verify_edit_by_sha(
            None, "Foo", params["path"], original, expected_sha=expected
        ) is (path == target)


@pytest.mark.asyncio
@pytest.mark.parametrize("lost_reply", [True, False])
async def test_public_recovery_keeps_the_selected_child_in_final_verification(
    monkeypatch, lost_reply
):
    from tests.test_script_preparation import prepared

    child = "Assets/Foo.cs/Foo.cs"
    original, candidate = "class Foo {}", "class Foo { int x; }"
    receipt = prepared(original, candidate)
    receipt["data"].update(path=child, absolute_path="C:/UnityProject/" + child)
    monkeypatch.setattr(
        structured, "get_unity_instance_from_context", AsyncMock(return_value="editor")
    )
    monkeypatch.setattr(structured, "send_with_unity_instance", AsyncMock(return_value=receipt))

    async def lost(ctx, instance, command, params, verify_after_disconnect):
        assert params["path"] == "Assets/Foo.cs/"
        return await verify_after_disconnect() if lost_reply else {"success": True}

    monkeypatch.setattr(structured, "send_mutation", lost)
    monkeypatch.setattr(
        refresh.unity_transport,
        "send_with_unity_instance",
        AsyncMock(
            return_value={
                "success": True,
                "data": {"path": child, "sha256": hashlib.sha256(candidate.encode()).hexdigest()},
            }
        ),
    )
    complete = AsyncMock(side_effect=lambda ctx, instance, response, paths, **kw: response)
    monkeypatch.setattr(structured, "complete_edit", complete)
    result = await structured.script_apply_edits(
        None,
        "Foo",
        "Assets/Foo.cs",
        [{"op": "replace_class", "className": "Foo", "replacement": candidate}],
    )
    assert result["success"], result
    if lost_reply:
        assert result["data"]["path"] == child
    assert complete.await_args.args[3] == [child]


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("directory", "child"),
    [
        ("Assets/Foo.cs", "Assets/Foo.cs/Foo.cs"),
        ("assets/Foo.cs", "Assets/Foo.cs/Foo.cs"),
        ("assets/Foo.cs/", "Assets/Foo.cs/Foo.cs"),
        ("assets/Foo.CS", "Assets/Foo.CS/Foo.cs"),
        ("assets/Foo.CS", "Assets/Foo.cs"),
        ("assets/Folder", "Assets/Folder/Foo.cs"),
        ("C:/Project/assets/Sub/Foo.CS", "Assets/Sub/Foo.cs"),
        ("//server/share/project/assets/Sub/Foo.CS/", "Assets/Sub/Foo.CS/Foo.cs"),
    ],
)
async def test_text_first_initial_read_binds_later_stages(monkeypatch, directory, child):
    from tests.test_script_preparation import prepared

    original = "class Foo {}\n"
    from utils.script_paths import split_script_path

    bound_directory = split_script_path(child)[1]
    requests = []

    async def native(sender, instance, command, params, **kwargs):
        requests.append((params["action"], params["path"]))
        if params["action"] == "read":
            return {"success": True, "data": {"path": child, "contents": original}}
        if params["action"] == "get_sha":
            return {
                "success": True,
                "data": {"path": child, "sha256": hashlib.sha256(original.encode()).hexdigest()},
            }
        if params["action"] == "preview_text_edits":
            response = prepared(original, original + "// edit\n")
            response["data"].update(path=child, absolute_path="C:/UnityProject/" + child)
            return response
        return {"success": True}

    async def mutate(ctx, instance, command, params, **kwargs):
        requests.append((params["action"], params["path"]))
        return {"success": True, "data": {"path": child, "editsApplied": 1}}

    monkeypatch.setattr(structured, "get_unity_instance_from_context", AsyncMock(return_value=None))
    monkeypatch.setattr(structured, "send_with_unity_instance", native)
    monkeypatch.setattr(structured, "send_mutation", mutate)
    result = await structured.script_apply_edits(
        None,
        "Foo",
        directory,
        [{"op": "append", "text": "// edit\n"}],
        {"verification": "off"},
    )
    assert result["success"], result
    assert ("read", directory) in requests
    assert ("apply_text_edits", bound_directory) in requests
    assert all(
        path == bound_directory
        for action, path in requests
        if action in {"get_sha", "preview_text_edits", "apply_text_edits"}
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("lost_reply", [True, False])
@pytest.mark.parametrize(
    ("directory", "child"),
    [
        ("Assets/Foo.cs", "Assets/Foo.cs/Foo.cs"),
        ("assets/Foo.CS", "Assets/Foo.CS/Foo.cs"),
        ("assets/Foo.CS", "Assets/Foo.cs"),
    ],
)
async def test_public_delete_keeps_bound_child_with_or_without_native_receipt_path(
    monkeypatch, lost_reply, directory, child
):
    import importlib

    from utils.script_paths import split_script_path

    module = importlib.import_module("services.tools.manage_script")
    bound_directory = split_script_path(child)[1]

    async def peer(sender, instance, command, params, **kwargs):
        if params["action"] == "get_sha":
            return {"success": True, "data": {"path": child}}
        assert params["path"] == bound_directory
        return {"success": False, "error": f"Script not found at '{child}'."}

    async def lost(ctx, instance, command, params, verify_after_disconnect):
        assert params["path"] == bound_directory
        return await verify_after_disconnect() if lost_reply else {"success": True}

    monkeypatch.setattr(module, "get_unity_instance_from_context", AsyncMock(return_value=None))
    monkeypatch.setattr(module, "send_with_unity_instance", peer)
    monkeypatch.setattr(module, "send_mutation", lost)
    complete = AsyncMock(side_effect=lambda ctx, instance, response, paths, **kw: response)
    monkeypatch.setattr(module, "complete_edit", complete)
    result = await module.manage_script(None, "delete", "Foo", directory)
    assert result["success"]
    if lost_reply:
        assert result["data"]["path"] == child
    assert complete.await_args.args[3] == [child]


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "preview", [{"success": False, "code": "too_large"}, {"success": True, "data": {}}]
)
@pytest.mark.parametrize(
    ("directory", "can_write"),
    [("Assets/Foo.cs", False), ("Assets", True), ("Assets/Foo.cs/", True)],
)
async def test_unavailable_preparation_requires_an_unambiguous_structured_target(
    monkeypatch, directory, can_write, preview
):
    monkeypatch.setattr(
        structured, "get_unity_instance_from_context", AsyncMock(return_value="editor")
    )
    monkeypatch.setattr(structured, "send_with_unity_instance", AsyncMock(return_value=preview))
    writer = AsyncMock(return_value={"success": True, "data": {}})
    monkeypatch.setattr(structured, "send_mutation", writer)
    result = await structured.script_apply_edits(
        None,
        "Foo",
        directory,
        [{"op": "replace_class", "className": "Foo", "replacement": "class Foo { int x; }"}],
        {"verification": "off"},
    )
    assert result["success"] is can_write
    if can_write:
        assert writer.await_args.args[3]["path"] == directory
    else:
        assert result["code"] == "unconfirmed_script_path"
        writer.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("action", ["create", "delete"])
@pytest.mark.parametrize("generic", [True, False])
async def test_script_pre_dispatch_disconnect_cannot_verify_preexisting_state(
    monkeypatch, action, generic
):
    refusal = {
        "success": False,
        "error": "Plugin disconnected before dispatch",
        "data": {"reason": "command_not_dispatched", "execution": "not_started"},
    }
    sender = AsyncMock(return_value=refusal)
    ready = AsyncMock(return_value=(True, 0))
    monkeypatch.setattr(scripts, "get_unity_instance_from_context", AsyncMock(return_value=None))
    monkeypatch.setattr(scripts, "send_with_unity_instance", sender)
    monkeypatch.setattr(refresh.unity_transport, "send_with_unity_instance", sender)
    monkeypatch.setattr(refresh, "wait_for_editor_ready", ready)
    contents = "class Foo {}" if action == "create" else None
    if generic:
        result = await scripts.manage_script(AsyncMock(), action, "Foo", "Assets", contents)
    elif action == "create":
        result = await scripts.create_script(AsyncMock(), "Assets/Foo.cs", contents)
    else:
        result = await scripts.delete_script(AsyncMock(), "Assets/Foo.cs")
    assert not result["success"]
    assert result["data"]["reason"] == "command_not_dispatched"
    sender.assert_awaited_once()
    assert sender.await_args.args[3]["action"] == action
    ready.assert_not_awaited()

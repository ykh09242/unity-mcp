"""Script edit locator and replacement behavior at the Unity transport boundary."""

import asyncio
import base64
import importlib
import re
from copy import deepcopy
from pathlib import Path
from threading import BoundedSemaphore, Event, get_ident
from unittest.mock import AsyncMock

import pytest


@pytest.mark.parametrize("op", ["anchor_insert", "insert_method"])
@pytest.mark.parametrize("position", ["sideways", "", None, 2])
def test_invalid_insert_position_is_not_an_append(op, position):
    from services.script_edit_normalization import normalize_script_edits

    result = normalize_script_edits(
        [{"op": op, "position": position, "replacement": "x"}], "Sample"
    )
    assert isinstance(result, dict) and result["success"] is False
    valid = normalize_script_edits(
        [{"op": op, "position": " AFTER ", "afterMethodName": "Run", "replacement": "x"}], "Sample"
    )
    assert valid[0]["position"] == "after"


script_edits = importlib.import_module("services.tools.script_apply_edits")


@pytest.mark.asyncio
async def test_advertised_payload_limit_matches_editor_contract():
    # Given: the actual Editor text-edit endpoint's byte budget.
    source = (
        Path(__file__).resolve().parents[2] / "MCPForUnity/Editor/Tools/ManageScript.cs"
    ).read_text(encoding="utf-8-sig")
    declared = re.search(r"const int MaxEditPayloadBytes\s*=\s*(\d+)\s*\*\s*(\d+)\s*;", source)
    assert declared is not None
    editor_limit = int(declared.group(1)) * int(declared.group(2))
    scripts = importlib.import_module("services.tools.manage_script")
    # When: a client asks what edit payload it can submit.
    response = await scripts.manage_script_capabilities(AsyncMock())
    # Then: the advertised limit is accepted by that Editor endpoint.
    assert response["data"]["max_edit_payload_bytes"] == editor_limit


@pytest.mark.parametrize(
    "name,path,expected",
    [
        ("Foo.cs", "Assets/Scripts", ("Foo", "Assets/Scripts")),
        ("Foo.CS", "Assets/Scripts", ("Foo", "Assets/Scripts")),
        ("Assets/Scripts/Foo.cs", "Assets/Other", ("Foo", "Assets/Scripts")),
        ("", "Assets/Scripts/Foo.cs", ("Foo", "Assets/Scripts")),
        (
            "file:///C:/Project/Assets/Scripts/Foo%20Bar.cs",
            "",
            ("Foo Bar", "C:/Project/Assets/Scripts"),
        ),
        ("Foo.cs", r"Assets\Scripts", ("Foo", "Assets/Scripts")),
    ],
)
def test_locator_preserves_explicit_script_directory(name, path, expected):
    # Given: a script supplied using a supported name/path form.
    # When: the structured editor normalizes its Unity locator.
    result = script_edits._normalize_script_locator(name, path)
    # Then: it targets the same requested file rather than an Assets-root namesake.
    assert result == expected


@pytest.fixture
def script_transport(monkeypatch):
    monkeypatch.setattr(
        script_edits, "get_unity_instance_from_context", AsyncMock(return_value=None)
    )
    reader = AsyncMock(return_value={"success": True, "data": {"contents": "name=abc"}})
    writer = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(script_edits, "send_with_unity_instance", reader)
    monkeypatch.setattr(script_edits, "send_mutation", writer)
    return reader, writer


@pytest.mark.asyncio
async def test_method_edits_receive_request_namespace_and_keep_explicit_override(script_transport):
    _, writer = script_transport
    edits = [
        {"delete_method": {"methodName": "Tick"}},
        {"op": "delete_method", "methodName": "Tick", "namespace": "Acme.Editor"},
    ]
    result = await script_edits.script_apply_edits(
        AsyncMock(), "Foo", "Assets/Scripts", edits, namespace="Acme"
    )
    assert result["success"]
    assert [edit["namespace"] for edit in writer.call_args.args[3]["edits"]] == [
        "Acme",
        "Acme.Editor",
    ]
    assert "namespace" not in edits[0]["delete_method"]


@pytest.mark.asyncio
async def test_regex_replacement_preserves_declared_replacement(script_transport):
    # Given: the standard replacement field with a capture-group reference.
    _, writer = script_transport
    # When: the tool converts it into a Unity text edit.
    response = await script_edits.script_apply_edits(
        AsyncMock(),
        "Foo",
        "Assets/Scripts",
        [{"op": "regex_replace", "pattern": r"name=(\w+)", "replacement": "$1=value"}],
    )
    # Then: the replacement text survives conversion instead of deleting the match.
    assert response["success"] is True
    assert writer.call_args.args[3]["edits"][0]["newText"] == "abc=value"


@pytest.mark.asyncio
@pytest.mark.parametrize("encoding", ["inline", "base64", "base64_with_empty_text", "empty"])
async def test_unordered_anchor_insert_keeps_anchor_and_inserts_payload(script_transport, encoding):
    reader, writer = script_transport
    source = "class Foo { int Old; }"
    insertion = " int Added;"
    encoded = base64.b64encode(insertion.encode()).decode("ascii")
    payloads = {
        "inline": {"text": insertion},
        "base64": {"replacementBase64": encoded},
        "base64_with_empty_text": {"text": "", "replacementBase64": encoded},
        "empty": {"replacementBase64": ""},
    }
    reader.return_value = {"success": True, "data": {"contents": source}}
    response = await script_edits.script_apply_edits(
        AsyncMock(),
        "Foo",
        "Assets/Scripts",
        [{"op": "anchor_insert", "anchor": "int Old;", "position": "after", **payloads[encoding]}],
        {"verification": "off"},
    )

    if encoding == "empty":
        assert response["success"] is False and response["code"] == "missing_field"
        reader.assert_not_awaited()
        writer.assert_not_awaited()
    else:
        assert response["success"] is True
        (edit,) = writer.await_args.args[3]["edits"]
        assert edit["op"] == "anchor_insert"
        payload = edit.get("text", edit.get("replacement"))
        match = re.search(edit["anchor"], source)
        assert match is not None and edit["position"] == "after"
        assert source[: match.end()] + payload + source[match.end() :] == (
            "class Foo { int Old; int Added; }"
        )


@pytest.mark.asyncio
@pytest.mark.parametrize("miss_index", [0, 1])
async def test_unordered_regex_miss_refuses_whole_text_batch(script_transport, miss_index):
    _, writer = script_transport
    edits = [{"op": "append", "text": "// sibling"}]
    edits.insert(miss_index, {"op": "regex_replace", "pattern": "absent", "replacement": "unused"})

    response = await script_edits.script_apply_edits(
        AsyncMock(), "Foo", "Assets/Scripts", edits, {"verification": "off"}
    )

    assert response["success"] is False and response["code"] == "no_spans"
    assert response["data"]["edit_index"] == miss_index
    writer.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "count,expected",
    [
        (None, "name=a name=b [c]"),
        (1, "name=a name=b [c]"),
        (2, "[a] [b] name=c"),
        (0, "[a] [b] [c]"),
    ],
)
async def test_unordered_regex_count_selects_and_expands_each_match(
    script_transport, count, expected
):
    reader, writer = script_transport
    contents = "name=a name=b name=c"
    reader.return_value = {"success": True, "data": {"contents": contents}}
    edit = {"op": "regex_replace", "pattern": r"name=(\w+)", "replacement": "[$1]"}
    if count is not None:
        edit["count"] = count

    response = await script_edits.script_apply_edits(
        AsyncMock(), "Foo", "Assets/Scripts", [edit], {"verification": "off"}
    )

    assert response["success"] is True
    spans = writer.await_args.args[3]["edits"]
    assert script_edits._preview_text_spans(contents, spans) == expected


@pytest.mark.asyncio
@pytest.mark.parametrize("entrypoint", ["apply_text_edits", "script_apply_edits"])
@pytest.mark.parametrize(
    "contents,line,start,end,expected",
    [
        ("😀x", 0, 2, 3, (1, 2, 1, 3)),
        ("a\r\n🦊y", 1, 2, 3, (2, 2, 2, 3)),
        ("abx", 0, 2, 3, (1, 3, 1, 4)),
        ("😀x", 0, 99, 100, (1, 3, 1, 3)),
    ],
)
async def test_lsp_range_uses_utf16_input_and_codepoint_wire_coordinates(
    monkeypatch,
    entrypoint,
    contents,
    line,
    start,
    end,
    expected,
):
    # Given: an LSP-style range uses UTF-16 offsets, with no encoding negotiation.
    module = (
        importlib.import_module("services.tools.manage_script")
        if entrypoint == "apply_text_edits"
        else script_edits
    )
    reader = AsyncMock(return_value={"success": True, "data": {"contents": contents}})
    writer = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(module, "get_unity_instance_from_context", AsyncMock(return_value=None))
    monkeypatch.setattr(module, "send_with_unity_instance", reader)
    monkeypatch.setattr(module, "send_mutation", writer)
    edits = [
        {
            "range": {
                "start": {"line": line, "character": start},
                "end": {"line": line, "character": end},
            },
            "newText": "Z",
        }
    ]
    # When: either documented Python editing entrypoint normalizes that range.
    if entrypoint == "apply_text_edits":
        response = await module.apply_text_edits(AsyncMock(), "Assets/Scripts/Foo.cs", edits)
    else:
        response = await module.script_apply_edits(AsyncMock(), "Foo", "Assets/Scripts", edits)
    # Then: Unity receives 1-based codepoint coordinates for precisely the requested span.
    assert response["success"] is True
    span = writer.call_args.args[3]["edits"][0]
    assert (
        tuple(span[field] for field in ("startLine", "startCol", "endLine", "endCol")) == expected
    )
    assert span["newText"] == "Z"


@pytest.mark.asyncio
@pytest.mark.parametrize("entrypoint", ["apply_text_edits", "script_apply_edits"])
@pytest.mark.parametrize("line,character", [(0, 1), (1, 0), (0, -1)])
async def test_invalid_lsp_positions_do_not_write(monkeypatch, entrypoint, line, character):
    # Given: a range splits a surrogate pair or lies outside the document.
    module = (
        importlib.import_module("services.tools.manage_script")
        if entrypoint == "apply_text_edits"
        else script_edits
    )
    monkeypatch.setattr(module, "get_unity_instance_from_context", AsyncMock(return_value=None))
    monkeypatch.setattr(
        module,
        "send_with_unity_instance",
        AsyncMock(return_value={"success": True, "data": {"contents": "😀x"}}),
    )
    writer = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(module, "send_mutation", writer)
    position = {"line": line, "character": character}
    edits = [{"range": {"start": position, "end": position}, "newText": "Z"}]
    # When: either edit entrypoint normalizes the request.
    if entrypoint == "apply_text_edits":
        response = await module.apply_text_edits(AsyncMock(), "Assets/Scripts/Foo.cs", edits)
    else:
        response = await module.script_apply_edits(AsyncMock(), "Foo", "Assets/Scripts", edits)
    # Then: the invalid span is rejected before any mutation.
    assert response["success"] is False
    assert response["code"] == "invalid_range"
    writer.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("entrypoint", ["apply_text_edits", "script_apply_edits", "ordered"])
@pytest.mark.parametrize(
    "endpoint,field",
    [
        ("start", None),
        ("end", None),
        ("start", "line"),
        ("start", "character"),
        ("end", "line"),
        ("end", "character"),
    ],
)
async def test_incomplete_lsp_range_is_rejected_before_document_access(
    monkeypatch, entrypoint, endpoint, field
):
    module = (
        importlib.import_module("services.tools.manage_script")
        if entrypoint == "apply_text_edits"
        else script_edits
    )
    monkeypatch.setattr(module, "get_unity_instance_from_context", AsyncMock(return_value=None))
    reader, writer = AsyncMock(), AsyncMock()
    monkeypatch.setattr(module, "send_with_unity_instance", reader)
    monkeypatch.setattr(module, "send_mutation", writer)
    rng = {"start": {"line": 0, "character": 0}, "end": {"line": 0, "character": 0}}
    if field is None:
        del rng[endpoint]
    else:
        del rng[endpoint][field]
    edits = [{"range": rng, "newText": "Z"}]
    if entrypoint == "apply_text_edits":
        result = await module.apply_text_edits(AsyncMock(), "Assets/Scripts/Foo.cs", edits)
    else:
        if entrypoint == "ordered":
            edits.insert(0, {"op": "anchor_insert", "anchor": "Foo", "text": "prefix"})
        result = await module.script_apply_edits(
            AsyncMock(),
            "Foo",
            "Assets/Scripts",
            edits,
            options={"mixed_order": "request"} if entrypoint == "ordered" else None,
        )
    assert result["success"] is False
    reader.assert_not_awaited()
    writer.assert_not_awaited()


@pytest.mark.asyncio
async def test_text_regex_timeout_does_not_block_event_loop(script_transport, monkeypatch):
    # Given: actual bounded work with its own admission and an observed worker lifetime.
    reader, writer = script_transport
    reader.return_value = {"success": True, "data": {"contents": "a" * 30_000 + "!"}}
    loop = asyncio.get_running_loop()
    started = asyncio.Event()
    active, release = Event(), Event()
    worker_threads, ticks = [], []
    actual_run = script_edits._run_regex_work
    monkeypatch.setattr(script_edits, "_REGEX_WORKERS", BoundedSemaphore(1))

    async def observed_run(budget, work):
        def observed_work():
            worker_threads.append(get_ident())
            active.set()
            loop.call_soon_threadsafe(started.set)
            try:
                assert release.wait(script_edits.bounded_regex.TOTAL_TIMEOUT_SECONDS)
                return work()  # Keep the real pattern, timeout, and conversion on this worker.
            finally:
                active.clear()

        return await actual_run(budget, observed_work)

    monkeypatch.setattr(script_edits, "_run_regex_work", observed_run)

    async def heartbeat():
        await started.wait()
        try:
            assert active.is_set()
            assert worker_threads[0] != get_ident()
            ticks.append(True)
        finally:
            release.set()

    pulse = asyncio.create_task(heartbeat())
    # When: unrelated loop work must progress before the admitted worker is released.
    try:
        response = await script_edits.script_apply_edits(
            AsyncMock(),
            "Foo",
            "Assets/Scripts",
            [{"op": "regex_replace", "pattern": r"(a+)+$", "replacement": "x"}],
        )
    finally:
        release.set()
        await asyncio.wait_for(pulse, script_edits.bounded_regex.TOTAL_TIMEOUT_SECONDS)
    # Then: a genuinely concurrent worker runs the bounded regex and never writes.
    assert ticks == [True]
    assert response["success"] is False
    assert response["code"] == "bad_regex"
    assert "timed out" in response["message"]
    writer.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("span", [[-1, -1], [-1, 1], [2, 2], [5, 5]])
async def test_invalid_index_ranges_do_not_write(monkeypatch, span):
    module = importlib.import_module("services.tools.manage_script")
    monkeypatch.setattr(module, "get_unity_instance_from_context", AsyncMock(return_value=None))
    monkeypatch.setattr(
        module,
        "send_with_unity_instance",
        AsyncMock(
            return_value={
                "success": True,
                "data": {"contents": "a\r\nb"},
            }
        ),
    )
    writer = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(module, "send_mutation", writer)

    response = await module.apply_text_edits(
        AsyncMock(),
        "Assets/Scripts/Foo.cs",
        [{"range": span, "newText": "Z"}],
    )

    assert response["success"] is False
    assert response["code"] == "invalid_range"
    writer.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "contents,span,expected",
    [
        ("a\r\nb", [1, 1], (1, 2, 1, 2)),
        ("a\r\nb", [3, 4], (2, 1, 2, 2)),
        ("\U0001f600x", [1, 2], (1, 2, 1, 3)),
        ("", [0, 0], (1, 1, 1, 1)),
    ],
)
async def test_valid_index_ranges_preserve_codepoint_boundaries(
    monkeypatch, contents, span, expected
):
    module = importlib.import_module("services.tools.manage_script")
    monkeypatch.setattr(module, "get_unity_instance_from_context", AsyncMock(return_value=None))
    monkeypatch.setattr(
        module,
        "send_with_unity_instance",
        AsyncMock(
            return_value={
                "success": True,
                "data": {"contents": contents},
            }
        ),
    )
    writer = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(module, "send_mutation", writer)

    response = await module.apply_text_edits(
        AsyncMock(),
        "Assets/Scripts/Foo.cs",
        [{"range": span, "newText": "Z"}],
    )

    assert response["success"] is True
    edit = writer.call_args.args[3]["edits"][0]
    assert (
        tuple(edit[field] for field in ("startLine", "startCol", "endLine", "endCol")) == expected
    )


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "prefix",
    [
        [],
        [{"op": "append", "text": "Z"}],
        [
            {"op": "insert_method", "replacement": "void M() {}"},
        ],
    ],
)
async def test_unknown_script_operation_rejects_entire_batch(script_transport, prefix):
    reader, writer = script_transport
    response = await script_edits.script_apply_edits(
        AsyncMock(),
        "Foo",
        "Assets/Scripts",
        [*prefix, {"op": "apend", "text": "X"}],
    )

    assert isinstance(response, dict)
    assert response["success"] is False
    assert response["code"] == "unsupported_op"
    reader.assert_not_awaited()
    writer.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "structured",
    [
        {"op": "anchor_replace", "anchor": "[", "text": "x"},
        {"operation": "AnChOr_RePlAcE", "pattern": "[", "newText": "x"},
        {"anchor_replace": {"anchorText": "[", "text": "x"}},
        {"op": "anchor_replace", "mode": "bad_mode", "anchor": "[", "text": "x"},
        {"op": "delete_method", "methodName": 123},
        {"op": "replace_class", "replacement": "not a class"},
        {"op": "replace_class", "replacementBase64": "bm90IGEgY2xhc3M="},
        {"op": "replace_method", "methodName": "M", "replacement": "void M() {"},
        {"op": "insert_method", "replacement": "void M() {"},
    ],
)
async def test_mixed_structured_preflight_rejection_prevents_first_write(monkeypatch, structured):
    calls = []

    async def read_or_validate(_sender, _instance, _command, params):
        calls.append(params)
        if params["action"] == "validate_edit":
            return {"success": False, "code": "invalid_edit", "error": "Invalid structured edit"}
        return {"success": True, "data": {"contents": "class Foo {}"}}

    monkeypatch.setattr(
        script_edits, "get_unity_instance_from_context", AsyncMock(return_value=None)
    )
    monkeypatch.setattr(script_edits, "send_with_unity_instance", read_or_validate)
    writer = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(script_edits, "send_mutation", writer)

    response = await script_edits.script_apply_edits(
        AsyncMock(), "Foo", "Assets", [{"op": "append", "text": "// first write"}, structured]
    )

    assert response["success"] is False
    writer.assert_not_awaited()
    if "mode" in structured or structured.get("methodName") == 123:
        assert response["code"] == "invalid_range"
        assert not calls
        return
    assert [call["action"] for call in calls] == ["validate_edit"]
    assert "mode" not in calls[0]["edits"][0]


@pytest.mark.asyncio
async def test_mixed_preflight_keeps_dotnet_patterns_and_text_created_anchors(monkeypatch):
    calls = []

    async def read_or_validate(_sender, _instance, _command, params):
        calls.append(params)
        return {"success": True, "data": {"contents": "class Foo {}"}}

    monkeypatch.setattr(
        script_edits, "get_unity_instance_from_context", AsyncMock(return_value=None)
    )
    monkeypatch.setattr(script_edits, "send_with_unity_instance", read_or_validate)
    writer = AsyncMock(return_value={"success": True, "data": {"sha256": "a" * 64}})
    monkeypatch.setattr(script_edits, "send_mutation", writer)
    anchor = r"(?<added>created)\k<added>"

    response = await script_edits.script_apply_edits(
        AsyncMock(),
        "Foo",
        "Assets",
        [
            {"op": "append", "text": "// createdcreated"},
            {"type": "ANCHOR_REPLACE", "anchor": anchor, "text": "// done"},
        ],
    )

    assert response["success"] is True
    assert [call["action"] for call in calls] == [
        "validate_edit",
        "read",
        "preview_text_edits",
        "preview_edit",
    ]
    assert calls[0]["edits"][0]["anchor"] == anchor
    assert [call.args[3]["action"] for call in writer.await_args_list] == [
        "apply_text_edits",
        "edit",
    ]


@pytest.mark.asyncio
@pytest.mark.parametrize("mixed", [False, True])
@pytest.mark.parametrize(
    "detail_fields,has_metadata",
    [
        ({"data": "Unterminated character class."}, False),
        ({"data": None}, False),
        ({"data": ["Unterminated character class."]}, False),
        ({"data": {"detail": "Unterminated character class."}}, True),
        ({}, True),
    ],
)
async def test_native_script_rejection_preserves_data_shape(
    monkeypatch, mixed, detail_fields, has_metadata
):
    # Native ErrorResponse permits non-object data, including regex diagnostics.
    failure = {
        "success": False,
        "code": "invalid_edit",
        "error": "Invalid regular expression.",
        **deepcopy(detail_fields),
    }
    original = deepcopy(failure)
    reads = []

    async def read_or_validate(_sender, _instance, _command, parameters):
        reads.append(parameters["action"])
        if parameters["action"] == "validate_edit":
            return failure
        assert parameters["action"] == "preview_edit"
        return failure

    monkeypatch.setattr(
        script_edits, "get_unity_instance_from_context", AsyncMock(return_value="Project@abc")
    )
    monkeypatch.setattr(script_edits, "send_with_unity_instance", read_or_validate)
    writer = AsyncMock(return_value=failure)
    monkeypatch.setattr(script_edits, "send_mutation", writer)
    edits = [{"op": "anchor_delete", "anchor": "["}]
    if mixed:
        edits.insert(0, {"op": "append", "text": "// pending text"})

    response = await script_edits.script_apply_edits(AsyncMock(), "Foo", "Assets", edits)

    assert response["success"] is False
    assert response["code"] == "invalid_edit"
    assert response["error"] == "Invalid regular expression."
    if has_metadata:
        assert response["data"]["normalizedEdits"] == edits
        assert response["data"]["routing"] == ("mixed/text-first" if mixed else "structured")
        if "data" in original:
            assert response["data"]["detail"] == "Unterminated character class."
    else:
        assert response == original
    if mixed:
        assert reads == ["validate_edit"]
        writer.assert_not_awaited()
    else:
        assert reads == ["preview_edit"]
        writer.assert_awaited_once()
        assert writer.call_args.args[3]["action"] == "edit"


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "selector",
    [
        {"className": False},
        {"class_name": 0},
        {"class": []},
        {"className": None},
        {"className": ""},
        {"class_name": "  "},
        {"className": "Foo", "class": "Bar"},
    ],
)
@pytest.mark.parametrize("wrapped", [True, False])
async def test_explicit_class_is_validated_before_defaults(script_transport, selector, wrapped):
    edit = {"delete_class": selector} if wrapped else {"op": "delete_class", **selector}
    response = await script_edits.script_apply_edits(AsyncMock(), "Foo", "Assets", [edit])
    assert not response["success"]
    for send in script_transport:
        send.assert_not_called()


@pytest.mark.parametrize("path", ["Assets/Nest ", "Assets/Nest\u00a0", "Assets/Nest /Child"])
def test_locator_does_not_trim_directory_to_neighbor(path):
    with pytest.raises(ValueError):
        script_edits._normalize_script_locator("Foo", path)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "outer",
    [
        {"className": "Bar"},
        {"class_name": False},
        {"delete_method": {"methodName": "M"}},
        {"delete_class": {"delete_class": {"className": "Bar"}}},
    ],
)
async def test_wrapped_edit_cannot_discard_an_outer_selector(script_transport, outer):
    response = await script_edits.script_apply_edits(
        AsyncMock(), "Foo", "Assets", [{"delete_class": {}, **outer}]
    )
    assert not response["success"]
    for send in script_transport:
        send.assert_not_called()


def test_script_apply_mode_alias_survives_default_insertion():
    import pytest
    from services.tools.manage_script import _normalize_script_options

    for field in ("apply_mode", "applyMode"):
        assert _normalize_script_options({field: "sequential"}) == {"applyMode": "sequential"}
    with pytest.raises(ValueError, match="Conflicting"):
        _normalize_script_options({"applyMode": "atomic", "apply_mode": "sequential"})


def test_lsp_utf16_index_is_buffer_local_and_rejects_both_interior_units():
    import pytest
    from services.tools.manage_script import _lsp_position_to_line_col

    lines = ["a😀b🌟z", "α", "a" * 10000]
    cache = {}
    for units, column in [(7, 6), (6, 5), (4, 4), (3, 3), (1, 2), (0, 1), (999, 6)]:
        assert _lsp_position_to_line_col(lines, {"line": 0, "character": units}, cache) == (
            1,
            column,
        )
    for units in (2, 5):
        with pytest.raises(ValueError, match="surrogate"):
            _lsp_position_to_line_col(lines, {"line": 0, "character": units}, cache)
    assert _lsp_position_to_line_col(lines, {"line": 2, "character": 9000}, cache) == (3, 9001)
    assert list(cache[0]) == [2, 5] and 2 not in cache


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "rng", [[7, 8], {"start": {"line": 1, "character": 3}, "end": {"line": 1, "character": 4}}]
)
async def test_position_conversion_must_use_precondition_buffer(monkeypatch, rng):
    import hashlib

    module = importlib.import_module("services.tools.manage_script")
    original = "//a\n//bcd\nclass X {}"
    sha = hashlib.sha256(original.encode()).hexdigest()
    read = AsyncMock(
        return_value={"success": True, "data": {"contents": "//aa\n//bcd\nclass X {}"}}
    )
    write = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(module, "get_unity_instance_from_context", AsyncMock(return_value=None))
    monkeypatch.setattr(module, "send_with_unity_instance", read)
    monkeypatch.setattr(module, "send_mutation", write)

    async def run():
        return await module.apply_text_edits(
            AsyncMock(), "Assets/Foo.cs", [{"range": rng, "newText": "Z"}], precondition_sha256=sha
        )

    assert (await run())["code"] == "stale_file"
    write.assert_not_awaited()
    read.return_value["data"]["contents"] = original
    assert (await run())["success"]
    assert write.await_args.args[3]["edits"][0]["startCol"] == 4


@pytest.mark.asyncio
@pytest.mark.parametrize("operation", ["regex_replace", "regex_delete"])
@pytest.mark.parametrize("options", [{}, {"pattern": False}, {"pattern": 0}, {"pattern": None}])
async def test_invalid_pattern_cannot_become_empty(script_transport, operation, options):
    read, write = script_transport
    result = await script_edits.script_apply_edits(
        AsyncMock(), "Foo", "Assets", [{"op": operation, "replacement": "Z", **options}]
    )
    assert not result["success"]
    write.assert_not_awaited()
    read.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("mixed", [True, False])
async def test_reverse_matches_keep_consumed_end_and_empty_order(mixed):
    edit = {"op": "regex_replace", "pattern": "(?r)(?=q)|q", "count": 0, "replacement": "Z"}
    spans = await script_edits._text_edit_spans("//q", [edit], mixed=mixed)
    assert script_edits._preview_text_spans("//q", spans) == "//ZZ"
    edit.update(pattern="", count=1)
    assert await script_edits._text_edit_spans("//q", [edit], mixed=mixed)


@pytest.mark.asyncio
async def test_quantifier_is_not_a_brace_anchor():
    for pattern in (".{1}$", ".{1,1}$", ".$", r"\P{Nd}$", r"\D$", "(?#}).$"):
        match = script_edits._find_best_anchor_match(pattern, "class Foo {}\n// A", re.MULTILINE)
        assert match.start() == 16
    text = "// AA\n// AA\n"
    edit = {"op": "regex_replace", "pattern": "A{2}$", "replacement": "Z"}
    assert (
        script_edits._preview_text_spans(text, await script_edits._text_edit_spans(text, [edit]))
        == "// AA\n// Z\n"
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("prefix", ["(?r)", ""])
async def test_zero_width_pair_keeps_distinct_group_order(prefix):
    pattern = prefix + "(?=(q))|(q)"
    edit = {"op": "regex_replace", "pattern": pattern, "count": 0, "replacement": "<$1:$2>"}
    spans = await script_edits._text_edit_spans("//q", [edit])
    expected = script_edits.bounded_regex.regex.sub(pattern, r"<\1:\2>", "//q")
    assert script_edits._preview_text_spans("//q", spans) == expected


@pytest.mark.asyncio
@pytest.mark.parametrize("op", ["regex_replace", "regex_delete"])
async def test_range_cannot_reinterpret_a_regex(script_transport, op):
    read, write = script_transport
    pos = {"line": 0, "character": 0}
    result = await script_edits.script_apply_edits(
        AsyncMock(), "Foo", "Assets", [{"op": op, "text": "Z", "range": {"start": pos, "end": pos}}]
    )
    assert not result["success"]
    read.assert_not_awaited()
    write.assert_not_awaited()

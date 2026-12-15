"""Script locators preserve the requested file until the selected Editor checks it."""

import importlib
from unittest.mock import AsyncMock

import pytest

scripts = importlib.import_module("services.tools.manage_script")
search = importlib.import_module("services.tools.find_in_file")
structured = importlib.import_module("services.tools.script_apply_edits")


@pytest.mark.parametrize("segment", ["Data%20A", "Data%23A", "Data%25A", "Data%2520A"])
def test_mutations_require_unambiguous_escaping(segment):
    legacy = f"mcpforunity://path/Assets/{segment}/Foo.cs"
    with pytest.raises(ValueError, match="ambiguous"):
        scripts._split_uri(legacy, mutation=True)
    with pytest.raises(ValueError, match="ambiguous"):
        structured._normalize_script_locator(legacy, "")
    encoded = segment.replace("%", "%25")
    assert scripts._split_uri(f"mcpforunity://path-v2/Assets/{encoded}/Foo.cs", mutation=True) == (
        "Foo",
        "Assets/" + segment,
    )


@pytest.mark.parametrize("filename", ["Foo.json", "Foo%2easset"])
def test_structured_locator_rejects_non_script_suffix(filename):
    with pytest.raises(ValueError, match="suffix"):
        structured._normalize_script_locator(filename, "Assets/Scripts")


@pytest.mark.asyncio
@pytest.mark.parametrize("action", ["create", "read", "delete"])
async def test_legacy_directory_is_marked_before_dispatch(monkeypatch, action):
    sender = AsyncMock(return_value={"success": True, "data": {"path": "Assets/Foo.cs"}})
    monkeypatch.setattr(scripts, "send_mutation", sender)
    monkeypatch.setattr(scripts, "send_with_unity_instance", sender)
    monkeypatch.setattr(
        scripts, "get_unity_instance_from_context", AsyncMock(return_value="selected")
    )
    result = await scripts.manage_script(
        None,
        action,
        "Foo",
        "Assets/Nest.cs",
        contents="class Foo {}" if action == "create" else None,
    )
    assert sender.await_args.args[3]["path"] == "Assets/Nest.cs/"
    assert result["success"] is False and result["code"] == "unconfirmed_script_path"


@pytest.mark.parametrize("module", [scripts, search])
@pytest.mark.parametrize(
    "uri,directory",
    [
        ("file:///C:/Assets/Game/Assets/Scripts/Foo.cs", "C:/Assets/Game/Assets/Scripts"),
        ("file:///work/Assets/Game/Assets/Scripts/Foo.cs", "/work/Assets/Game/Assets/Scripts"),
        ("file://server/share/Assets/Game/Assets/Foo.cs", "//server/share/Assets/Game/Assets"),
        ("C:/OtherProject/Assets/Foo.cs", "C:/OtherProject/Assets"),
        ("Assets/Nested/Assets/Foo.cs", "Assets/Nested/Assets"),
        ("mcpforunity://path/Assets/Scripts%252fNested/Foo.cs", "Assets/Scripts%2fNested"),
        ("Assets/Scripts%2fNested/Foo.cs", "Assets/Scripts%2fNested"),
        ("file:///project/Assets/Scripts%252fNested/Foo.cs", "/project/Assets/Scripts%2fNested"),
    ],
)
def test_script_uri_retains_absolute_project_identity(module, uri, directory):
    # Given a path containing several possible Assets segments or encoded characters.
    # When the shared wire locator is parsed.
    name, actual_directory = module._split_uri(uri)
    # Then only the selected Editor may reduce an absolute path to its own root.
    assert (name, actual_directory) == ("Foo", directory)


@pytest.mark.asyncio
@pytest.mark.parametrize("suffix", [".json", ".asset", "%2ejson"])
@pytest.mark.parametrize(
    "entrypoint", ["delete_script", "validate_script", "get_sha", "apply_text_edits"]
)
async def test_non_script_suffix_is_rejected_before_dispatch(monkeypatch, suffix, entrypoint):
    # Given a non-C# sibling of an existing C# script and an isolated transport boundary.
    sender = AsyncMock(return_value={"success": True, "data": {}})
    monkeypatch.setattr(scripts, "send_mutation", sender)
    monkeypatch.setattr(scripts, "send_with_unity_instance", sender)
    monkeypatch.setattr(scripts, "get_unity_instance_from_context", AsyncMock(return_value=None))
    parameters = {"ctx": None, "uri": "Assets/Scripts/Foo" + suffix}
    if entrypoint == "apply_text_edits":
        parameters["edits"] = [
            {"startLine": 1, "startCol": 1, "endLine": 1, "endCol": 1, "newText": ""}
        ]
    # When the public wrapper receives that exact filename.
    response = await getattr(scripts, entrypoint)(**parameters)
    # Then it refuses instead of dropping the suffix and addressing Foo.cs.
    assert response["success"] is False
    assert sender.await_count == 0


@pytest.mark.asyncio
async def test_delete_preserves_absolute_directory_for_editor_containment(monkeypatch):
    # Given a project path whose ancestor and asset subtree both contain Assets.
    sender = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(scripts, "send_mutation", sender)
    monkeypatch.setattr(
        scripts, "get_unity_instance_from_context", AsyncMock(return_value="selected")
    )
    # When deleting by an absolute URI.
    result = await scripts.delete_script(None, "file:///C:/Assets/Game/Assets/Nested/Assets/Foo.cs")
    # Then the original directory reaches the selected Editor's containment check.
    assert result["success"] is True
    assert sender.await_args.args[1:4] == (
        "selected",
        "manage_script",
        {"action": "delete", "name": "Foo", "path": "C:/Assets/Game/Assets/Nested/Assets"},
    )


@pytest.mark.parametrize(
    "uri",
    [
        "mcpforunity://path/Assets/Scripts%2fNested/Foo.cs",
        "Assets/../Foo.cs",
        "Assets/Scripts/../../Foo.cs",
        "Assets/Editor/../../ProjectSettings/Foo.cs",
        "Assets/Scripts/%2e%2e/%2e%2e/Foo.cs",
        "file:///proj/Assets/../Foo.cs",
        "Foo.cs",
        "ProjectSettings/Foo.cs",
    ],
)
def test_script_locator_refuses_traversal_and_rerooted_directories(uri):
    # Given a locator that normalization would map onto a different Assets file.
    # When the shared locator parses it.
    # Then it refuses instead of re-rooting the request.
    with pytest.raises(ValueError):
        scripts._split_uri(uri)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "uri",
    [
        "Assets/Scripts/../../Foo.cs",
        "Assets/Editor/../../ProjectSettings/Foo.cs",
        "file:///C:/Game/Assets/Nest\t/Foo.cs",
        "file:///C:/Game/Assets/Ne%09st/Foo.cs",
        "file:///C:/Game/Assets/Ne\r\nst/Foo.cs",
    ],
)
@pytest.mark.parametrize(
    "entrypoint", ["apply_text_edits", "get_sha", "delete_script", "validate_script"]
)
async def test_traversal_locator_makes_no_editor_call(monkeypatch, uri, entrypoint):
    sender = AsyncMock(return_value={"success": True, "data": {}})
    monkeypatch.setattr(scripts, "send_mutation", sender)
    monkeypatch.setattr(scripts, "send_with_unity_instance", sender)
    monkeypatch.setattr(scripts, "get_unity_instance_from_context", AsyncMock(return_value=None))
    parameters = {"ctx": None, "uri": uri}
    if entrypoint == "apply_text_edits":
        parameters["edits"] = [
            {"startLine": 1, "startCol": 1, "endLine": 1, "endCol": 1, "newText": ""}
        ]
    response = await getattr(scripts, entrypoint)(**parameters)
    assert response["success"] is False
    assert sender.await_count == 0


@pytest.mark.parametrize("path", ["Assets/Scripts/../../Foo.cs", ""])
def test_structured_locator_refuses_traversal(path):
    with pytest.raises(ValueError):
        structured._normalize_script_locator("Foo" if path else "../Foo.cs", path)


def test_structured_locator_keeps_bare_name_under_assets():
    assert structured._normalize_script_locator("Foo", "") == ("Foo", "Assets")


@pytest.mark.asyncio
@pytest.mark.parametrize("options", [None, {"preview": True}])
async def test_reversed_text_edit_is_refused_before_dispatch(monkeypatch, options):
    sender = AsyncMock(return_value={"success": True, "data": {}})
    monkeypatch.setattr(scripts, "send_mutation", sender)
    monkeypatch.setattr(scripts, "send_with_unity_instance", sender)
    monkeypatch.setattr(scripts, "get_unity_instance_from_context", AsyncMock(return_value=None))
    edits = [{"startLine": 5, "startCol": 1, "endLine": 3, "endCol": 1, "newText": "X"}]
    response = await scripts.apply_text_edits(
        None, "Assets/Scripts/Foo.cs", edits, precondition_sha256="0" * 64, options=options
    )
    assert response["success"] is False
    assert response["code"] == "invalid_range"
    assert sender.await_count == 0


@pytest.mark.asyncio
@pytest.mark.parametrize("separator", ["\v", "\f", "\x1c", "\x85", " ", " "])
async def test_find_in_file_line_is_the_line_an_edit_replaces(monkeypatch, separator):
    # Given a separator that is not a line break for edits before the match.
    source = f"using System;\n// a{separator}b\nclass Foo {{\n    int target = 2;\n    int keep = 8;\n}}\n"
    monkeypatch.setattr(
        search,
        "send_with_unity_instance",
        AsyncMock(return_value={"success": True, "data": {"contents": source, "sha256": "x"}}),
    )
    monkeypatch.setattr(search, "get_unity_instance_from_context", AsyncMock(return_value=None))
    # When the reported line is replaced through the production span replay.
    found = await search.find_in_file(None, "Assets/Foo.cs", "int target")
    line = found["data"]["matches"][0]["line"]
    edited = structured._preview_text_spans(
        source,
        [
            {
                "startLine": line,
                "startCol": 1,
                "endLine": line + 1,
                "endCol": 1,
                "newText": "    int target = 3;\n",
            }
        ],
    )
    # Then only the matched line changes.
    assert edited == source.replace("int target = 2;", "int target = 3;")


@pytest.mark.asyncio
async def test_reversed_index_range_is_refused(monkeypatch):
    sender = AsyncMock(return_value={"success": True, "data": {"contents": "abcdef\n"}})
    monkeypatch.setattr(scripts, "send_mutation", sender)
    monkeypatch.setattr(scripts, "send_with_unity_instance", sender)
    monkeypatch.setattr(scripts, "get_unity_instance_from_context", AsyncMock(return_value=None))
    response = await scripts.apply_text_edits(
        None,
        "Assets/Scripts/Foo.cs",
        [{"range": [4, 1], "text": "X"}],
        precondition_sha256="0" * 64,
    )
    assert response["success"] is False
    assert response["code"] == "invalid_range"
    sender.assert_not_awaited()


@pytest.mark.parametrize(
    ("path", "directory"),
    [
        ("/Foo.cs", "/"),
        ("C:/Foo.cs", "C:/"),
        ("//server/share/Foo.cs", "//server/share"),
        ("Assets/Foo.cs/Foo.cs", "Assets/Foo.cs/"),
    ],
)
def test_cli_paths_preserve_root_and_cs_directory(path, directory):
    from cli.commands.code import _script_locator
    from cli.commands.script import _split_script_path

    assert _script_locator(path) == _split_script_path(path) == ("Foo", directory)
    if path.startswith("Assets"):
        assert structured._normalize_script_locator("Foo", directory) == ("Foo", directory)


@pytest.mark.parametrize(
    "raw", ["Assets/Scripts/Foo.cs", "mcpforunity://path/Assets/Scripts/Foo.cs"]
)
def test_structured_legacy_full_file_and_explicit_child_keep_distinct_wire_intent(raw):
    from utils.script_paths import confirmed_script_path, script_source_candidates

    name, directory = structured._normalize_script_locator("Foo", raw)
    assert (name, directory) == ("Foo", "Assets/Scripts/Foo.cs")
    assert script_source_candidates(name, directory) == (
        "Assets/Scripts/Foo.cs",
        "Assets/Scripts/Foo.cs/Foo.cs",
    )
    assert (
        confirmed_script_path(name, directory, {"data": {"path": "Assets/Scripts/Foo.cs"}})
        == "Assets/Scripts/Foo.cs"
    )
    assert structured._normalize_script_locator("Foo", raw + "/") == (
        "Foo",
        "Assets/Scripts/Foo.cs/",
    )


def test_case_only_legacy_script_aliases_refuse_before_batch_dispatch():
    from services.verification.batch import require_script_verification_capacity
    from utils.script_paths import confirmed_script_path

    def command(name, path):
        return {"tool": "manage_script", "params": {"action": "update", "name": name, "path": path}}

    for alias in ("Assets/foo.cs", "Assets"):
        with pytest.raises(ValueError, match="only in case"):
            require_script_verification_capacity(
                [command("Foo", "Assets/Foo.cs"), command("foo", alias)]
            )
    require_script_verification_capacity(
        [command("Foo", "Assets/One.cs"), command("foo", "Assets/Two.cs")]
    )
    assert (
        confirmed_script_path("Foo", "Scripts", {"data": {"path": "Assets/Scripts/Foo.cs"}})
        == "Assets/Scripts/Foo.cs"
    )


def test_ligature_directory_is_not_an_ascii_script_filename():
    from utils.script_paths import (
        script_source_candidates,
        observed_script_path,
        mark_script_directory,
    )

    folder = "Assets/\ufb03.cs"
    assert script_source_candidates("ffi", folder) == (folder + "/ffi.cs",)
    assert structured._normalize_script_locator("ffi", folder) == ("ffi", folder + "/")
    assert not observed_script_path("ffi", folder, {"data": {"path": "Assets/ffi.cs"}})
    assert mark_script_directory({"name": "ffi", "path": folder})["path"] == folder + "/"
    assert (
        mark_script_directory({"name": "ffi", "path": "Assets/FFI.cs"})["path"] == "Assets/FFI.cs"
    )
    with pytest.raises(ValueError, match="strings"):
        mark_script_directory({"name": True, "path": folder})


def test_legacy_file_uses_native_name_and_directory_keeps_its_case():
    from utils.script_paths import observed_script_path, script_source_candidates

    assert script_source_candidates("Foo", "assets/Sub/Foo.CS") == (
        "Assets/Sub/Foo.cs",
        "Assets/Sub/Foo.CS/Foo.cs",
    )
    assert script_source_candidates("Foo", "assets/Sub/Foo.CS/") == ("Assets/Sub/Foo.CS/Foo.cs",)
    assert (
        observed_script_path("Foo", "assets/Sub/Foo.CS", {"data": {"path": "Assets/sub/Foo.cs"}})
        is None
    )


@pytest.mark.parametrize(
    ("directory", "observed", "matches"),
    [
        ("C:/Project/assets/Sub/Foo.CS", "Assets/Sub/Foo.cs", True),
        ("//server/share/project/ASSETS/Sub/Foo.CS/", "Assets/Sub/Foo.CS/Foo.cs", True),
        ("C:/Project/assets/Sub/Foo.CS", "Assets/sub/Foo.cs", False),
        ("/project/assets/Sub/Foo.CS", "Assets/Sub/Foo.cs", False),
        ("/project/Assets/Sub/Foo.CS", "Assets/Sub/Foo.cs", True),
    ],
)
def test_native_absolute_receipt_preserves_host_root_and_child_identity(
    directory, observed, matches
):
    from utils.script_paths import observed_script_path

    result = observed_script_path("Foo", directory, {"data": {"path": observed}})
    assert result == (observed if matches else None)


@pytest.mark.parametrize(
    "uri",
    [
        "mcpforunity://path-v2/Assets/Nest%C2%A0/Foo.cs",
        "Assets/Nest /Foo.cs",
        "file:///C:/Game/Assets/Nest%20/Foo.cs",
    ],
)
def test_paths_cannot_collapse_onto_another_directory(uri):
    with pytest.raises(ValueError):
        scripts._split_uri(uri, mutation=True)


def test_literal_control_escape_in_a_directory_is_not_a_decoded_control():
    assert (
        scripts._split_uri("Assets/Data%09A/Foo.cs", mutation=True)
        == scripts._split_uri("mcpforunity://path-v2/Assets/Data%2509A/Foo.cs", mutation=True)
        == ("Foo", "Assets/Data%09A")
    )

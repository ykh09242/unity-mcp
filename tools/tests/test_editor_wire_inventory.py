"""Keep review boundaries visible when a native request reader or URI builder is added."""

from pathlib import Path
import re

EDITOR = Path(__file__).resolve().parents[2] / "MCPForUnity" / "Editor"


def test_native_project_uri_producers_share_the_script_encoder():
    reader = EDITOR / "Tools" / "ManageScript.cs"
    prefixes = re.compile(r"mcpforunity://path(?:-v2)?/", re.I)
    uses = {
        (file.relative_to(EDITOR).as_posix(), line.strip())
        for file in EDITOR.rglob("*.cs")
        for line in file.read_text(encoding="utf-8-sig").splitlines()
        if prefixes.search(line)
    }
    # Only the encoder and the two branches of the locator decoder own these literals.
    for file, line in uses:
        assert file == "Tools/ManageScript.cs" and line.startswith(
            (
                "return (raw == encoded ?",
                "if (p.StartsWith(",
                "else if (p.StartsWith(",
                "p = Uri.UnescapeDataString(",
                "p = p.Substring(",
            )
        ), (file, line)
    source = reader.read_text(encoding="utf-8-sig")
    assert len(re.findall(r"\buri\s*=\s*ScriptUri\(", source)) == 14


def test_addressable_entry_writers_have_an_explicit_capacity_and_group_policy():
    # The public capability binder returns a MethodInfo, including for moves.
    # Inventory its callers as well as direct and reflected provider calls.
    writes = re.compile(r"\bCreateOrMoveEntry\b|\bAddressablesCapabilities\s*\.\s*Writer\s*\(")
    callers = {
        path.relative_to(EDITOR).as_posix(): len(matches)
        for path in EDITOR.rglob("*.cs")
        if (matches := writes.findall(path.read_text(encoding="utf-8-sig")))
    }
    assert callers == {
        "Tools/Addressables/AddressablesCapabilities.cs": 1,  # binding only
        "Tools/Addressables/AddressablesEdit.cs": 1,  # existing explicit GUID
        "Tools/Addressables/AddressablesRegistration.cs": 2,  # register and rename
        "Tools/Addressables/AddressablePrefabWorkflow.cs": 1,
        "Tools/Localization/LocalizationAssetEdits.cs": 1,
    }
    for path in callers:
        if path != "Tools/Addressables/AddressablesCapabilities.cs":
            assert ".IsPlayerDataGroup(" in (EDITOR / path).read_text(encoding="utf-8-sig"), path


# Explicit top-level JObject reads in annotated handlers. Indirect reads and
# nested payloads require the separate native parity tests and manual tracing.
# Exact/handler-owned keys are retained, including the two batch admission checks.
PRESERVED = {
    "BatchExecute": "capture_source preview_token",
    "CancelTestJob": "job_id",
    "CapturePrefab": "prefab_path ui_parent",
    "CaptureUISnapshot": "component_type identity_map",
    "ExecuteCode": "history_id safety_checks",
    "ExecuteMenuItem": "timeout_ms wait_for",
    "ExportTestJob": "job_id",
    "GetCompileJob": "compile_id observe_source",
    "GetTestJob": "page_size",
    "ManageAudio": "search_method",
    "ManageBuild": "build_id",
    "ManageEditor": "wait_until",
    "ManageObjectHandles": "instance_id",
    "ManageReferenceGraph": "expected_instance_id expected_project_id",
    "ManageScene": "timeout_seconds",
    "ManageSceneEdits": "component_index expected_old preview_id search_method undo_name",
    "ManageScript": "line_count precondition_sha256 source_contents start_line validate_final",
    "ManageScriptQuality": "include_suppressed job_id",
    "ManageUGUI": "max_evaluations",
    "ManageUI": "inventory_revision page_number page_size preview_token strict_style verify_target warmup_updates",
    "ManageVerification": "expected_hash profile_id",
    "RefreshUnity": "compile_id force_recompile",
    "RunTests": "clear_stuck console_window_id source_token",
    "TailConsole": "verification_window",
    "ManageGameObject": "preview_token",
    "ManageInputActions": "expected_revision",
    "ManageLocalization": "argument_names expected_revision is_smart key_id key_name",
    "ManageProjectAuditor": "audit_id page_size",
    "ManageSimulationProfiles": "profile_revision",
}

# These handlers read the legacy camel spelling too, normalize to a third
# spelling (texture), or explicitly reject either top-level spelling (test mode).
ALIASED = {
    "ExecuteMenuItem": "menu_path",
    "FindGameObjects": "page_number page_size",
    "GetTestJob": "job_id",
    "ManageAsset": "asset_type page_number page_size",
    "ManageComponents": "component_index component_type search_method",
    "ManageMaterial": "color_range search_method",
    "ManageScene": (
        "allow_overwrite auto_repair build_index include_image include_transform max_children_per_node "
        "max_depth max_nodes max_resolution orbit_angles orbit_distance orbit_elevations orbit_fov "
        "output_folder page_size remove_scene super_size view_position view_rotation view_target"
    ),
    "ManageScriptableObject": "asset_name dry_run folder_path type_name",
    "ManageTexture": "as_sprite import_settings",
    "RefreshUnity": "wait_for_ready",
    "RunTests": "case_id scene_save_policy",
    "ManagePrefabs": "component_properties create_child delete_child preview_only preview_scope",
}


def test_classify_direct_snake_case_readers_before_batch_conversion():
    read = re.compile(
        r"\b(?:p|args|parameters|request|@?params|rawParams|input|payload)\s*"
        r'(?:\??\[|\.GetValue\(|\.TryGetValue\(|\.Value<\w+>\()"(\w+_\w+)"'
    )
    optional = re.compile(r'TryReadOptionalValue<\w+>\(\s*@?params,\s*"(\w+_\w+)"')
    found = set()
    for file in (EDITOR / "Tools").rglob("*.cs"):
        source = file.read_text(encoding="utf-8-sig")
        if "[McpForUnityTool(" in source:
            found.update(
                (file.stem, field) for field in read.findall(source) + optional.findall(source)
            )
    classified = {
        (handler, field)
        for group in (PRESERVED, ALIASED)
        for handler, fields in group.items()
        for field in fields.split()
    }
    assert found == classified, (found - classified, classified - found)


def test_scene_dirty_calls_share_the_play_mode_guard():
    from pathlib import Path
    import re

    editor = Path(__file__).resolve().parents[2] / "MCPForUnity" / "Editor"
    calls = [
        path.relative_to(editor).as_posix()
        for path in editor.rglob("*.cs")
        for _ in re.finditer(
            r"\bEditorSceneManager\s*\.\s*MarkSceneDirty\s*\(", path.read_text(encoding="utf-8-sig")
        )
    ]
    assert calls == ["Helpers/SceneValidation.cs"]

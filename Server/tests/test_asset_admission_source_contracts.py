"""Boundary wiring guards; executable metadata/copy behavior lives in AssetAdmissionTests."""

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
ASSET = ROOT / "MCPForUnity/Editor/Services/AssetGen"


def source(relative: str) -> str:
    return (ASSET / relative).read_text(encoding="utf-8-sig")


def test_every_provider_and_remote_catalog_uses_structural_json_admission():
    for path in [*(ASSET / "Providers").glob("*Adapter.cs"), *(ASSET.glob("*ModelCatalog.cs"))]:
        text = path.read_text(encoding="utf-8-sig")
        assert "JObject.Parse(" not in text, path.name
        assert "JObject.Load(" not in text, path.name
    assert "BoundedJson.ParseObject" in source("Import/ModelDependencyBundle.cs")
    assert "BoundedJson.ParseObject" in source("Providers/TripoAdapter.cs")


def test_image_admission_runs_before_publication_and_native_import():
    prepared = source("PreparedArtifact.cs")
    create = prepared[prepared.index("private static PreparedArtifact CreateReserved(") :]
    assert create.index("DetectExtension(") < create.index("FileMode.CreateNew")
    detect = prepared[prepared.index("internal static string DetectExtension(") :]
    assert "new ImageAdmission().Inspect" in detect
    assert "ModelMetadataAdmission.Inspect" in detect
    image = source("Import/ImageImportPipeline.cs")
    assert image.index("new ImageAdmission().File") < image.index("AssetDatabase.ImportAsset")


def test_archive_inventory_is_admitted_before_extraction_and_recursive_import():
    model = source("Import/ModelImportPipeline.cs")
    preparation = model[
        model.index("internal sealed class PreparedArchive") : model.index(
            "private static AssetGenJob ImportArchive("
        )
    ]
    assert (
        preparation.index("ArchiveAssetAdmission.Validate")
        < preparation.index("Inspected = true")
        < preparation.index("copy.MoveDirectory(")
    )
    assert "AssetDatabase." not in preparation and "Application.dataPath" not in preparation
    archive = model[model.index("private static AssetGenJob ImportArchive(") :]
    assert (
        archive.index("local?.Prepare()")
        < archive.index("owner.Publish(")
        < archive.index("AssetDatabase.ImportAsset")
    )
    manager = source("AssetGenJobManager.cs")
    assert "validation.PrepareArchive(" in manager and "validation.Archive" in manager
    assert manager.index("Digest(content, length") < manager.index("Archive?.Prepare()")
    extractor = source("Import/SafeZipExtractor.cs")
    assert extractor.index("inspectArchive?.Invoke") < extractor.index("new LocalAssetCopy(")
    assert extractor.index("new LocalAssetCopy(") < extractor.index("outputs.CreateOutput(")
    assert "FileMode.CreateNew" not in extractor
    assert "File.Delete(" not in extractor


def test_local_zip_preparation_is_tracked_and_awaited_before_import():
    local = (ROOT / "MCPForUnity/Editor/Tools/AssetGen/ImportModelFile.cs").read_text(
        encoding="utf-8-sig"
    )
    # Match the call site so the ImportStaged declaration cannot satisfy this check.
    before_import, dispatch, _ = local.partition("result = ImportStaged(")
    assert dispatch
    # Reload and shutdown must see the archive and its worker while the handler is suspended.
    _, registered, preparation = before_import.partition("lifetime.Archive = archive;")
    assert registered
    assert re.search(
        r"\bawait\s*\(\s*lifetime\.Pending\s*=\s*archive\.PrepareAsync\(\)\s*\)\s*;",
        preparation,
    )


def test_local_single_and_bundle_copy_share_project_ledger_before_creating_files():
    tool = (ROOT / "MCPForUnity/Editor/Tools/AssetGen/ImportModelFile.cs").read_text()
    assert "File.Copy(" not in tool
    assert "LocalModelPreparation.Prepare" in tool
    single = source("Import/LocalModelPreparation.cs")
    bundle = source("Import/ModelDependencyBundle.cs")
    assert "new LocalAssetCopy(Path.GetDirectoryName(assetsRoot)" in single
    assert "BundleStageResult Stage(" not in bundle
    assert "File.Copy(" not in single and "File.Copy(" not in bundle
    assert "new LocalAssetCopy(" not in bundle
    assert single.index("new LocalAssetCopy(") < single.index("copying.Copy(")
    assert "return PreparePlan(plan, assetsRoot, token)" in single
    assert "copying.MoveDirectory(" in single and "copying.MoveFile(" in single
    copy = source("Http/LocalAssetCopy.cs")
    assert "AssetDiskBudget.ReserveExtraction" in copy
    assert "FileMode.CreateNew" in copy
    assert copy.index("if (expected.Owns(path))") < copy.index("File.Delete(")
    assert "expected.Removed(path)" in copy
    budget = source("Http/AssetDiskBudget.cs")
    assert "FileRevision.SameObject(file.Value, current)" in budget
    assert "file.Identity.Removed(file.Path)" in budget
    assert "lease.RetainUntilFilesRemoved(created, identities)" in copy
    # Cleanup accounting is exercised by AssetDiskBudgetTests, including admission
    # after owner loss. Do not require the obsolete transfer-completion helper here.


def test_structural_admission_precedes_any_jtoken_materialization():
    text = source("BoundedJson.cs")
    assert text.index("Validate(text, limits)") < text.index("JObject.Load(")
    for budget in ("MaxTokens", "MaxProperties", "MaxContainerItems", "MaxDepth"):
        assert budget in text


def test_metadata_readers_never_call_untrusted_pixel_decoders():
    for relative in (
        "Import/ImageAdmission.cs",
        "Import/ArchiveAssetAdmission.cs",
        "Import/ModelMetadataAdmission.cs",
    ):
        text = source(relative)
        for forbidden in ("LoadImage(", "Texture2D(", "Image.FromStream(", "File.ReadAllBytes("):
            assert forbidden not in text, (relative, forbidden)


def test_every_native_asset_copy_has_a_pending_edit_guard():
    from pathlib import Path
    import re

    editor = Path(__file__).resolve().parents[2] / "MCPForUnity" / "Editor"
    expected = {
        "Tools/ManageAsset.cs": 1,
        "Tools/Vfx/VfxGraphAssets.cs": 1,
        "Tools/Addressables/AddressablePrefabWorkflow.cs": 1,
    }
    found = {}
    for file in editor.rglob("*.cs"):
        source = file.read_text(encoding="utf-8-sig")
        calls = list(re.finditer(r"\bAssetDatabase\s*\.\s*CopyAsset\s*\(", source))
        if calls:
            found[file.relative_to(editor).as_posix()] = len(calls)
        for call in calls:
            assert (
                "PendingEditsBeforeCopy()"
                in source[: call.start()].split("AssetDatabase.CopyAsset")[-1][-2400:]
            ), file
    assert found == expected


def test_hashed_text_readers_track_raw_bytes_in_blocks():
    """Inventory readers only. Localization and Timeline hash outgoing values."""
    import re

    editor = ROOT / "MCPForUnity/Editor"
    tracked = set()
    for file in editor.rglob("*.cs"):
        text = file.read_text(encoding="utf-8-sig")
        if "StreamReader" not in text:
            continue
        if "SHA256" in text:
            assert not re.search(r"\bCryptoStreamMode\s*\.\s*Read\b", text), file
        if re.search(r"\.\s*TrackReads\s*\(", text):
            tracked.add(file.relative_to(editor).as_posix())
    assert tracked == {
        "Helpers/AtomicAssetFile.cs",
        "Services/AssetGen/Import/ModelDependencyBundle.cs",
    }


def test_standalone_atomic_builds_include_the_digest_reader():
    fixtures = ROOT / "tools/tests/fixtures"
    consumers = set()
    for pattern in ("*.csproj", "*.py"):
        for file in fixtures.rglob(pattern):
            text = file.read_text(encoding="utf-8-sig")
            if "AtomicAssetFile.cs" in text:
                consumers.add(file.relative_to(fixtures).as_posix())
                assert "ArtifactDigest.cs" in text, file
    assert consumers == {
        "atomic_asset_file/AtomicHarness.csproj",
        "generation_journal/JournalHarness.csproj",
        "prepared_script_commit/run.py",
    }

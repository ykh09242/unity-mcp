"""Hermetic contracts for CI package selection and isolated project staging."""

import importlib.util
import io
import json
import hashlib
import os
from pathlib import Path
import sys
import subprocess
import shutil
import stat
import tarfile

import pytest
import yaml


ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location(
    "unity_ci_packages", ROOT / "tools" / "unity_ci_packages.py"
)
assert SPEC and SPEC.loader
packages = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = packages
SPEC.loader.exec_module(packages)


def make_package(
    root: Path,
    name: str,
    version: str,
    dependencies: dict[str, str] | None = None,
    unity: str = "2019.4",
) -> Path:
    path = root / name
    path.mkdir(parents=True)
    (path / "package.json").write_text(
        json.dumps(
            {"name": name, "version": version, "unity": unity, "dependencies": dependencies or {}}
        ),
        encoding="utf-8",
    )
    return path


@pytest.fixture
def environment(tmp_path: Path) -> tuple[Path, Path, Path, Path]:
    repo, data, cache = (tmp_path / name for name in ("repo", "editor-data", "cache"))
    (repo / "MCPForUnity" / "Runtime").mkdir(parents=True)
    (repo / "MCPForUnity" / "Runtime" / "Fixture.cs").write_text(
        "class Fixture {}", encoding="utf-8"
    )
    (repo / "MCPForUnity" / "Runtime" / "Fixture.cs.meta").write_text(
        "guid: preserved", encoding="utf-8"
    )
    (repo / "MCPForUnity" / "package.json").write_text(
        json.dumps(
            {
                "name": "com.coplaydev.unity-mcp",
                "dependencies": {
                    "com.unity.test-framework": "1.4.6",
                    "com.unity.ext.nunit": "2.0.5",
                    "com.unity.nuget.newtonsoft-json": "3.2.2",
                },
            }
        ),
        encoding="utf-8",
    )
    project = repo / "TestProjects" / "UnityMCPTests"
    for name in ("Assets", "ProjectSettings", "Packages", "Library"):
        (project / name).mkdir(parents=True)
    (project / "Assets" / "Fixture.cs").write_text("class TestFixture {}", encoding="utf-8")
    (project / "ProjectSettings" / "ProjectVersion.txt").write_text(
        "m_EditorVersion: 2021.3.45f2\n", encoding="utf-8"
    )
    (project / "Packages" / "manifest.json").write_text(
        '{"dependencies":{"legacy.ide":"1.0.0"}}', encoding="utf-8"
    )
    (project / "Packages" / "packages-lock.json").write_text("original lock", encoding="utf-8")
    (project / "Library" / "stale.dll").write_bytes(b"not copied")
    builtin = data / "Resources" / "PackageManager" / "BuiltInPackages"
    framework = make_package(
        builtin,
        "com.unity.test-framework",
        "1.6.0",
        {"com.unity.ext.nunit": "2.0.3", "com.unity.modules.imgui": "1.0.0"},
        unity="6000.0",
    )
    for assembly in ("UnityEngine.TestRunner", "UnityEditor.TestRunner"):
        (framework / assembly).mkdir()
        (framework / assembly / "Fixture.cs").write_text("class VendorFixture {}", encoding="utf-8")
    nunit = make_package(builtin, "com.unity.ext.nunit", "2.0.5")
    (nunit / "net40" / "unity-custom").mkdir(parents=True)
    (nunit / "net40" / "unity-custom" / "nunit.framework.dll").write_bytes(b"selected nunit")
    make_package(builtin, "com.unity.ugui", "2.0.0", {"com.unity.modules.ui": "1.0.0"})
    make_package(builtin, "com.unity.modules.ui", "1.0.0")
    make_package(builtin, "com.unity.modules.imgui", "1.0.0")
    json_package = make_package(cache, "com.unity.nuget.newtonsoft-json@3.2.2", "3.2.2")
    metadata = json.loads((json_package / "package.json").read_text(encoding="utf-8"))
    metadata["name"] = "com.unity.nuget.newtonsoft-json"
    (json_package / "package.json").write_text(json.dumps(metadata), encoding="utf-8")
    (json_package / "Runtime").mkdir()
    (json_package / "Runtime" / "Newtonsoft.Json.dll").write_bytes(b"selected json")
    for version, minimum in (("1.0.1", "2018.1"), ("1.1.0", "2022.3")):
        coroutines = make_package(
            cache, f"com.unity.editorcoroutines@{version}", version, unity=minimum
        )
        metadata = json.loads((coroutines / "package.json").read_text(encoding="utf-8"))
        metadata["name"] = "com.unity.editorcoroutines"
        (coroutines / "package.json").write_text(json.dumps(metadata), encoding="utf-8")
        (coroutines / "Editor").mkdir()
        (coroutines / "Editor/Fixture.cs").write_text(
            "class EditorCoroutineFixture {}", encoding="utf-8"
        )
        (coroutines / "Editor/Unity.EditorCoroutines.Editor.asmdef").write_text(
            json.dumps({"name": "Unity.EditorCoroutines.Editor", "includePlatforms": ["Editor"]}),
            encoding="utf-8",
        )
    profiles = repo / "profiles.json"
    profiles.write_text(
        json.dumps(
            {
                "schemaVersion": 1,
                "requiredModules": [],
                "profiles": {
                    "modern": {
                        "unityMajors": [6000],
                        "packages": {
                            "com.unity.test-framework": {"source": "editor"},
                            "com.unity.ext.nunit": {"source": "editor"},
                            "com.unity.ugui": {"source": "editor"},
                            "com.unity.nuget.newtonsoft-json": {
                                "source": "registry",
                                "version": "3.2.2",
                            },
                            "com.unity.editorcoroutines": {
                                "source": "registry",
                                "version": "1.1.0",
                            },
                        },
                    }
                },
            }
        ),
        encoding="utf-8",
    )
    return repo, data, cache, profiles


def prepare(
    environment: tuple[Path, Path, Path, Path],
    version: str = "6000.0.69f1",
    *,
    include_optional: bool = False,
) -> packages.Preparation:
    repo, data, cache, profiles = environment
    return packages.prepare(
        version,
        data,
        repo / ".unity-ci" / version,
        repo=repo,
        profiles_path=profiles,
        registry_cache=cache,
        include_optional=include_optional,
    )


def add_optional_profile(environment: tuple[Path, Path, Path, Path]) -> None:
    """Provide reviewed optional packages without relying on live registry/editor state."""
    _, data, cache, profiles = environment
    builtin = data / "Resources/PackageManager/BuiltInPackages"
    make_package(
        builtin, "com.unity.inputsystem", "1.14.0", {"com.unity.modules.jsonserialize": "1.0.0"}
    )
    make_package(builtin, "com.unity.modules.jsonserialize", "1.0.0")
    navigation = make_package(cache, "com.unity.ai.navigation@2.0.9", "2.0.9", unity="6000.0")
    metadata = json.loads((navigation / "package.json").read_text(encoding="utf-8"))
    metadata["name"] = "com.unity.ai.navigation"
    (navigation / "package.json").write_text(json.dumps(metadata), encoding="utf-8")
    config = json.loads(profiles.read_text(encoding="utf-8"))
    config["optionalProfiles"] = {
        "unity-six-lts": {
            "unityFamilies": ["6000.0"],
            "packages": {
                "com.unity.inputsystem": {"source": "editor"},
                "com.unity.ai.navigation": {"source": "registry", "version": "2.0.9"},
            },
            "testables": ["com.unity.inputsystem"],
            "activeInputHandler": 2,
        }
    }
    profiles.write_text(json.dumps(config), encoding="utf-8")


def test_input_system_compile_preparation_uses_only_matching_package_and_its_closure(environment):
    add_optional_profile(environment)
    repo, data, cache, profiles = environment
    result = packages.prepare(
        "6000.0.69f1",
        data,
        repo / ".unity-ci/input-compile",
        repo=repo,
        profiles_path=profiles,
        registry_cache=cache,
        include_input_system=True,
    )
    assert result.input_system_source.endswith("/packages/com.unity.inputsystem")
    assert (repo / result.input_system_source / "package.json").is_file()
    resolution = json.loads((repo / result.resolution_report).read_text(encoding="utf-8"))
    names = {package["name"] for package in resolution["packages"]}
    assert "com.unity.inputsystem" in names
    assert "com.unity.modules.jsonserialize" in names
    assert "com.unity.ai.navigation" not in names
    assert "optionalProfile" not in resolution


def test_input_system_compile_preparation_rejects_unprofiled_version(environment):
    add_optional_profile(environment)
    repo, data, cache, profiles = environment
    with pytest.raises(packages.PreparationError, match="Input System profile"):
        packages.prepare(
            "6000.3.25f1",
            data,
            repo / ".unity-ci/input-compile",
            repo=repo,
            profiles_path=profiles,
            registry_cache=cache,
            include_input_system=True,
        )


TMP_ASSETS = (
    "Assets/TextMesh Pro/Resources/TMP Settings.asset",
    "Assets/TextMesh Pro/Fonts/LiberationSans.ttf",
    "Assets/TextMesh Pro/Resources/Fonts & Materials/LiberationSans SDF.asset",
)


@pytest.fixture
def dependency_cache(environment, monkeypatch):
    """Keep the actual filesystem/preparer and substitute only Docker and registry I/O."""
    monkeypatch.setitem(sys.modules, "unity_ci_packages", packages)
    for name in ("unity_ci", "unity_ci_package_cache"):
        spec = importlib.util.spec_from_file_location(name, ROOT / "tools" / f"{name}.py")
        assert spec and spec.loader
        module = importlib.util.module_from_spec(spec)
        sys.modules[name] = module
        spec.loader.exec_module(module)
    helper = sys.modules["unity_ci_package_cache"]
    repo, data, registry, profiles = environment
    monkeypatch.setattr(helper, "ROOT", repo)
    add_optional_profile(environment)
    manifest = repo / "versions.json"
    manifest.write_text(
        json.dumps(
            {
                "defaultVersion": "6000.0.69f1",
                "previewBaseImage": "unityci/base:ubuntu-3.2.2@sha256:" + "a" * 64,
                "versions": [
                    {
                        "id": "6000.0.69f1",
                        "role": "lts",
                        "channel": "lts",
                        "image": "unityci/editor:ubuntu-6000.0.69f1-base-3@sha256:" + "b" * 64,
                        "testImage": "unityci/editor:ubuntu-6000.0.69f1-linux-il2cpp-3@sha256:"
                        + "c" * 64,
                    }
                ],
            }
        ),
        encoding="utf-8",
    )
    for relative in helper.LOGIC_INPUTS:
        target = repo / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(ROOT / relative, target)
    monkeypatch.setattr(
        packages,
        "registry_pin",
        lambda name, version: hashlib.sha256(f"archive:{name}@{version}".encode()).hexdigest(),
    )
    calls = []

    def copy_image(image, destination, *, unity_version=None):
        calls.append(("editor", image, unity_version))
        shutil.copytree(data / "Resources", destination / "Resources")
        return destination

    def download(name, version, destination):
        calls.append(("registry", name, version))
        source = registry / f"{name}@{version}"
        shutil.copytree(source, destination)
        return hashlib.sha256(f"archive:{name}@{version}".encode()).hexdigest()

    monkeypatch.setattr(packages, "copy_image_packages", copy_image)
    monkeypatch.setattr(packages, "fetch_registry_package", download)
    request = helper.CacheRequest("6000.0.69f1", repo, manifest, profiles)
    return helper, request, calls


def test_optional_dependency_cache_warm_run_matches_cold_and_stages_current_source(
    dependency_cache,
):
    # Given a validated cold cache and current source edits after its creation.
    helper, request, calls = dependency_cache
    cold = helper.prepare(request, request.repo / ".unity-ci/cold")
    report = (request.repo / cold.preparation.resolution_report).read_bytes()
    original_calls = list(calls)
    source = request.repo / "MCPForUnity/Runtime/Fixture.cs"
    source.write_text("class ChangedAfterCache {}", encoding="utf-8")
    asset = request.repo / "TestProjects/UnityMCPTests/Assets/Fixture.cs"
    asset.write_text("class ChangedTestAfterCache {}", encoding="utf-8")
    # When the same inputs prepare another isolated project.
    warm = helper.prepare(request, request.repo / ".unity-ci/warm")
    # Then cached immutable dependencies replace network/Docker work, with full fresh staging.
    assert cold.populated is True and warm.populated is False
    assert calls == original_calls
    assert (request.repo / warm.preparation.resolution_report).read_bytes() == report
    assert (
        request.repo / ".unity-ci/warm/package/Runtime/Fixture.cs"
    ).read_bytes() == source.read_bytes()
    assert (
        request.repo / ".unity-ci/warm/project/Assets/Fixture.cs"
    ).read_bytes() == asset.read_bytes()
    receipt = json.loads((helper.destination(request) / "receipt.json").read_text(encoding="utf-8"))
    assert receipt["archiveSha256"]
    assert all(
        item["integrity"]["archiveSha256"]
        for item in json.loads(report)["packages"]
        if item["source"] == "registry-cache"
    )
    assert {path.name for path in helper.destination(request).iterdir()} == {
        "Data",
        "Registry",
        "receipt.json",
    }


def test_optional_dependency_cache_omits_unused_editor_packages_and_preserves_full_closure(
    dependency_cache,
):
    # Given a large unrelated Editor package and complete required package/resource inputs.
    helper, request, calls = dependency_cache
    source = request.repo.parent / "editor-data/Resources/PackageManager/BuiltInPackages"
    unused = make_package(source, "com.unity.unused.large", "1.0.0")
    payload = unused / "large-publisher-resource.bin"
    payload.write_bytes(b"unused publisher input" * 65536)
    archive = make_tmp_archive(source, folder=True)
    profile = json.loads(request.profiles_path.read_text(encoding="utf-8"))
    profile["optionalProfiles"]["unity-six-lts"]["essentialResources"] = ["textmeshpro"]
    request.profiles_path.write_text(json.dumps(profile), encoding="utf-8")
    extra = source / "com.unity.ugui/Resources/retained.asset"
    extra.parent.mkdir()
    extra.write_bytes(b"complete package resource")
    (extra.parent / "retained.asset.meta").write_bytes(b"guid: retained-package-resource")
    (extra.parent / "empty-directory").mkdir()
    original_ugui = helper.inventory(source / "com.unity.ugui")
    # When a cold cache is prepared and consumed by a warm run.
    cold = helper.prepare(request, request.repo / ".unity-ci/cold")
    original_calls = list(calls)
    warm = helper.prepare(request, request.repo / ".unity-ci/warm")
    # Then only the validated closure is cached and all required package contents survive.
    directory = helper.destination(request)
    builtin = directory / "Data/Resources/PackageManager/BuiltInPackages"
    assert not (builtin / unused.name).exists()
    assert {path.name for path in directory.parent.iterdir()} == {request.version}
    receipt = json.loads((directory / "receipt.json").read_text(encoding="utf-8"))
    assert set(receipt["editorPackages"]) == {path.name for path in builtin.iterdir()}
    assert {
        "com.unity.modules.ui",
        "com.unity.modules.imgui",
        "com.unity.modules.jsonserialize",
    } <= set(receipt["editorPackages"])
    assert helper.inventory(builtin / "com.unity.ugui") == original_ugui
    assert (
        builtin / "com.unity.ugui/Package Resources" / archive.name
    ).read_bytes() == archive.read_bytes()
    assert (
        sum(path.stat().st_size for path in directory.rglob("*") if path.is_file())
        < payload.stat().st_size
    )
    assert (request.repo / cold.preparation.resolution_report).read_bytes() == (
        request.repo / warm.preparation.resolution_report
    ).read_bytes()
    for relative in TMP_ASSETS:
        assert (request.repo / ".unity-ci/warm/project" / relative).read_bytes() == (
            request.repo / ".unity-ci/cold/project" / relative
        ).read_bytes()
        assert (request.repo / ".unity-ci/warm/project" / f"{relative}.meta").read_bytes() == (
            request.repo / ".unity-ci/cold/project" / f"{relative}.meta"
        ).read_bytes()
    assert calls == original_calls


@pytest.mark.parametrize("damage", ["missing-package", "altered-metadata", "missing-resource"])
def test_optional_dependency_cache_rejects_damaged_required_editor_inputs(dependency_cache, damage):
    # Given a sparse cache with the complete TMP essential-resource and transitive-module inputs.
    helper, request, _ = dependency_cache
    source = request.repo.parent / "editor-data/Resources/PackageManager/BuiltInPackages"
    make_tmp_archive(source)
    config = json.loads(request.profiles_path.read_text(encoding="utf-8"))
    config["optionalProfiles"]["unity-six-lts"]["essentialResources"] = ["textmeshpro"]
    request.profiles_path.write_text(json.dumps(config), encoding="utf-8")
    helper.prepare(request, request.repo / ".unity-ci/cold")
    directory = helper.destination(request)
    builtin = directory / "Data/Resources/PackageManager/BuiltInPackages"
    if damage == "missing-package":
        (builtin / "com.unity.modules.ui").rename(directory.parent / "removed-editor-package")
    elif damage == "altered-metadata":
        (builtin / "com.unity.modules.ui/package.json").write_text("{}", encoding="utf-8")
    else:
        (builtin / "com.unity.ugui/Package Resources/TMP Essential Resources.unitypackage").unlink()
    # When restored required data differs from the exact published receipt.
    with pytest.raises(packages.PreparationError, match="size, mode or SHA256 mismatch"):
        helper.prepare(request, request.repo / ".unity-ci/warm")
    # Then a partial sparse cache cannot stage a warm output.
    assert not (request.repo / ".unity-ci/warm").exists()


def test_optional_dependency_cache_rejects_hash_consistent_missing_transitive_module(
    dependency_cache,
):
    # Given an internally hash-consistent sparse cache whose transitive UI module was omitted.
    helper, request, _ = dependency_cache
    helper.prepare(request, request.repo / ".unity-ci/cold")
    directory = helper.destination(request)
    module = directory / "Data/Resources/PackageManager/BuiltInPackages/com.unity.modules.ui"
    module.rename(directory.parent / "removed-editor-module")
    receipt_path = directory / "receipt.json"
    receipt = json.loads(receipt_path.read_text(encoding="utf-8"))
    receipt["editorPackages"].remove(module.name)
    receipt["files"] = helper.inventory(directory)
    receipt_path.write_text(json.dumps(receipt), encoding="utf-8")
    # When warm preparation revalidates the real dependency closure.
    with pytest.raises(packages.PreparationError, match="Required package metadata not found"):
        helper.prepare(request, request.repo / ".unity-ci/warm")
    # Then matching hashes cannot replace the required transitive package.
    assert not (request.repo / ".unity-ci/warm").exists()


def test_optional_dependency_cache_rejects_hash_consistent_missing_essential_resource(
    dependency_cache,
):
    # Given a sparse cache with its TMP essentials removed and its file inventory refreshed.
    helper, request, _ = dependency_cache
    source = request.repo.parent / "editor-data/Resources/PackageManager/BuiltInPackages"
    make_tmp_archive(source)
    config = json.loads(request.profiles_path.read_text(encoding="utf-8"))
    config["optionalProfiles"]["unity-six-lts"]["essentialResources"] = ["textmeshpro"]
    request.profiles_path.write_text(json.dumps(config), encoding="utf-8")
    helper.prepare(request, request.repo / ".unity-ci/cold")
    directory = helper.destination(request)
    (
        directory
        / "Data/Resources/PackageManager/BuiltInPackages/com.unity.ugui/Package Resources/TMP Essential Resources.unitypackage"
    ).unlink()
    receipt_path = directory / "receipt.json"
    receipt = json.loads(receipt_path.read_text(encoding="utf-8"))
    receipt["files"] = helper.inventory(directory)
    receipt_path.write_text(json.dumps(receipt), encoding="utf-8")
    # When warm preparation validates required package/resource contents.
    with pytest.raises(packages.PreparationError, match="TMP Essential Resources archive missing"):
        helper.prepare(request, request.repo / ".unity-ci/warm")
    # Then package identity and matching hashes alone cannot omit reviewed resources.
    assert not (request.repo / ".unity-ci/warm").exists()


def test_optional_dependency_cache_rejects_hash_consistent_unrelated_editor_package(
    dependency_cache,
):
    # Given a restored cache and receipt with a complete but unrelated extra Editor package.
    helper, request, _ = dependency_cache
    helper.prepare(request, request.repo / ".unity-ci/cold")
    directory = helper.destination(request)
    builtin = directory / "Data/Resources/PackageManager/BuiltInPackages"
    extra = make_package(builtin, "com.unity.unrelated", "1.0.0")
    receipt_path = directory / "receipt.json"
    receipt = json.loads(receipt_path.read_text(encoding="utf-8"))
    receipt["editorPackages"].append(extra.name)
    receipt["files"] = helper.inventory(directory)
    receipt_path.write_text(json.dumps(receipt), encoding="utf-8")
    # When preparation compares the cache membership with the current validated closure.
    with pytest.raises(packages.PreparationError, match="do not match current dependency closure"):
        helper.prepare(request, request.repo / ".unity-ci/warm")
    # Then self-consistent unrelated cache data still cannot produce a successful warm result.


@pytest.mark.parametrize(
    "editor_inventory",
    [None, [], {}, "invalid", ["../external"], ["com.unity.ugui", "com.unity.ugui"]],
)
def test_optional_dependency_cache_rejects_invalid_editor_membership(
    dependency_cache, editor_inventory
):
    # Given a restored cache whose exact Editor membership receipt is malformed.
    helper, request, _ = dependency_cache
    helper.prepare(request, request.repo / ".unity-ci/cold")
    path = helper.destination(request) / "receipt.json"
    receipt = json.loads(path.read_text(encoding="utf-8"))
    receipt["editorPackages"] = editor_inventory
    path.write_text(json.dumps(receipt), encoding="utf-8")
    # When restored input membership crosses the cache boundary.
    with pytest.raises(packages.PreparationError, match="Invalid exact Editor package inventory"):
        helper.prepare(request, request.repo / ".unity-ci/warm")
    # Then no malformed membership drives filesystem operations or output staging.
    assert not (request.repo / ".unity-ci/warm").exists()


def test_optional_dependency_cache_profile_change_invalidates_published_sparse_cache(
    dependency_cache,
):
    # Given a validated sparse cache and a reviewed package pin update.
    helper, request, calls = dependency_cache
    helper.prepare(request, request.repo / ".unity-ci/cold")
    original = helper.identity(request).cache_key
    config = json.loads(request.profiles_path.read_text(encoding="utf-8"))
    config["optionalProfiles"]["unity-six-lts"]["packages"]["com.unity.ai.navigation"][
        "version"
    ] = "2.0.10"
    request.profiles_path.write_text(json.dumps(config), encoding="utf-8")
    original_calls = list(calls)
    # When the updated profile tries to reuse the prior cache directory.
    with pytest.raises(
        packages.PreparationError, match="Optional dependency input identity changed"
    ):
        helper.prepare(request, request.repo / ".unity-ci/warm")
    # Then the exact key and cache validation reject stale dependency selectors.
    assert helper.identity(request).cache_key != original
    assert calls == original_calls
    assert not (request.repo / ".unity-ci/warm").exists()


@pytest.mark.skipif(os.name != "posix", reason="GNU tar permission/umask semantics require POSIX")
@pytest.mark.parametrize(
    "preserve_permissions", [False, True], ids=["default-umask", "workflow-options"]
)
def test_optional_dependency_cache_survives_gnu_tar_roundtrip(
    dependency_cache, preserve_permissions
):
    # Given a validated cold cache containing publisher file and directory modes.
    if getattr(os, "geteuid", lambda: 0)() == 0:
        pytest.skip("The cache runner uses unprivileged GNU tar extraction")
    tar = shutil.which("tar")
    shell = shutil.which("sh")
    assert tar and shell, "GNU tar and a POSIX shell are required on the Linux CI runner"
    version = subprocess.run([tar, "--version"], check=True, capture_output=True, text=True)
    if "GNU tar" not in version.stdout:
        pytest.skip("The Actions Linux cache uses GNU tar")
    helper, request, calls = dependency_cache
    provider = request.repo.parent / "editor-data/Resources/PackageManager/BuiltInPackages"
    executable = provider / "com.unity.ext.nunit/helper.sh"
    executable.write_bytes(b"#!/bin/sh\nexit 0\n")
    executable.chmod(0o777)
    writable = provider / "com.unity.test-framework/UnityEditor.TestRunner/Fixture.cs"
    writable.chmod(0o666)
    writable.parent.chmod(0o777)
    cold = helper.prepare(request, request.repo / ".unity-ci/cold")
    report = (request.repo / cold.preparation.resolution_report).read_bytes()
    directory = helper.destination(request)
    relative = "Data/Resources/PackageManager/BuiltInPackages"
    archived_executable = directory / relative / "com.unity.ext.nunit/helper.sh"
    archived_writable = (
        directory / relative / "com.unity.test-framework/UnityEditor.TestRunner/Fixture.cs"
    )
    archive = directory.parent / "cache.tar"
    subprocess.run(
        [tar, "--posix", "-cf", str(archive), "-P", "-C", str(directory.parent), directory.name],
        check=True,
    )
    directory.rename(directory.with_name("original-inputs"))
    environment = {key: value for key, value in os.environ.items() if key != "TAR_OPTIONS"}
    if preserve_permissions:
        config = yaml.safe_load(
            (ROOT / ".github/workflows/unity-tests.yml").read_text(encoding="utf-8")
        )
        restore = next(
            step
            for step in config["jobs"]["optionalPackageInputs"]["steps"]
            if step.get("id") == "package-cache"
        )
        environment["TAR_OPTIONS"] = restore["env"]["TAR_OPTIONS"]
    # When the action's tar extraction shape runs as an unprivileged user with umask 022.
    subprocess.run(
        [
            shell,
            "-c",
            'umask 022; exec "$1" -xf "$2" -P -C "$3"',
            "cache-restore",
            tar,
            str(archive),
            str(directory.parent),
        ],
        env=environment,
        check=True,
    )
    # Then preserving permissions makes a real restored cache valid without weakening its receipt.
    assert stat.S_IMODE(archived_executable.stat().st_mode) == (
        0o777 if preserve_permissions else 0o755
    )
    assert stat.S_IMODE(archived_writable.stat().st_mode) == (
        0o666 if preserve_permissions else 0o644
    )
    assert stat.S_IMODE(archived_writable.parent.stat().st_mode) == (
        0o777 if preserve_permissions else 0o755
    )
    original_calls = list(calls)
    if preserve_permissions:
        warm = helper.prepare(request, request.repo / ".unity-ci/warm")
        assert warm.populated is False
        assert (request.repo / warm.preparation.resolution_report).read_bytes() == report
        assert (
            stat.S_IMODE(
                (request.repo / ".unity-ci/warm/packages/com.unity.ext.nunit/helper.sh")
                .stat()
                .st_mode
            )
            == 0o777
        )
    else:
        with pytest.raises(packages.PreparationError, match="size, mode or SHA256 mismatch"):
            helper.prepare(request, request.repo / ".unity-ci/warm")
        assert not (request.repo / ".unity-ci/warm").exists()
    assert calls == original_calls


@pytest.mark.parametrize("damage", ["content", "missing", "extra", "receipt", "mode"])
def test_optional_dependency_cache_rejects_corrupt_restore_before_staging(dependency_cache, damage):
    # Given a successful cache whose restored inventory has been corrupted.
    helper, request, calls = dependency_cache
    helper.prepare(request, request.repo / ".unity-ci/cold")
    directory = helper.destination(request)
    target = directory / "Registry/com.unity.editorcoroutines@1.1.0/Editor/Fixture.cs"
    if damage == "content":
        target.write_text("corrupt", encoding="utf-8")
    elif damage == "missing":
        target.unlink()
    elif damage == "extra":
        (directory / "Registry/unexpected.txt").write_text("extra", encoding="utf-8")
    elif damage == "receipt":
        (directory / "receipt.json").write_text("{}", encoding="utf-8")
    else:
        target.chmod(stat.S_IMODE(target.stat().st_mode) ^ stat.S_IWUSR)
    original_calls = list(calls)
    # When preparation consumes the corrupted cache.
    with pytest.raises(packages.PreparationError, match="Invalid optional dependency cache"):
        helper.prepare(request, request.repo / ".unity-ci/warm")
    # Then it fails closed without network work or a prepared project.
    assert calls == original_calls
    assert not (request.repo / ".unity-ci/warm").exists()


@pytest.mark.parametrize("input_name", ["manifest", "profiles", "logic", "package", "project"])
def test_optional_dependency_cache_key_changes_with_immutable_inputs(dependency_cache, input_name):
    # Given the identity for reviewed dependency/preparation inputs.
    helper, request, _ = dependency_cache
    original = helper.identity(request)
    paths = {
        "manifest": request.manifest_path,
        "profiles": request.profiles_path,
        "logic": request.repo / "tools/unity_ci_packages.py",
        "package": request.repo / "MCPForUnity/package.json",
        "project": request.repo / "TestProjects/UnityMCPTests/Packages/manifest.json",
    }
    # When one selected immutable input changes semantically.
    path = paths[input_name]
    if input_name == "logic":
        with path.open("a", encoding="utf-8") as output:
            output.write("\n")
    else:
        document = json.loads(path.read_text(encoding="utf-8"))
        if input_name == "manifest":
            document["versions"][0]["testImage"] = (
                document["versions"][0]["testImage"].split("@sha256:")[0] + "@sha256:" + "d" * 64
            )
        elif input_name == "profiles":
            document["profiles"]["modern"]["packages"]["com.unity.editorcoroutines"]["version"] = (
                "1.1.1"
            )
        elif input_name == "package":
            document["version"] = "1.0.1"
        else:
            document["dependencies"]["com.unity.modules.audio"] = "1.0.0"
        path.write_text(json.dumps(document), encoding="utf-8")
    changed = helper.identity(request)
    # Then the cache key changes and no source tree is included in the cache key.
    assert changed.cache_key != original.cache_key


@pytest.mark.parametrize("input_name", ["manifest", "profiles", "package", "project"])
def test_optional_dependency_cache_json_formatting_keeps_identity(dependency_cache, input_name):
    # Given validated dependency inputs and their exact cache identity.
    helper, request, _ = dependency_cache
    original = helper.identity(request)
    paths = {
        "manifest": request.manifest_path,
        "profiles": request.profiles_path,
        "package": request.repo / "MCPForUnity/package.json",
        "project": request.repo / "TestProjects/UnityMCPTests/Packages/manifest.json",
    }
    document = json.loads(paths[input_name].read_text(encoding="utf-8"))
    # When only JSON whitespace and object property ordering change.
    paths[input_name].write_text(
        json.dumps(document, indent=4, sort_keys=True) + "\n\n", encoding="utf-8"
    )
    # Then semantically identical inputs reuse both the key and receipt provenance.
    assert helper.identity(request) == original


def test_optional_dependency_cache_key_changes_when_reviewed_artifact_pin_changes(dependency_cache):
    helper, request, calls = dependency_cache
    original = helper.identity(request)
    lock = request.repo / "tools/unity-registry-pins.json"
    document = json.loads(lock.read_text(encoding="utf-8"))
    identity = "com.unity.nuget.newtonsoft-json@3.2.2"
    digest = document["artifacts"][identity]
    document["artifacts"][identity] = ("0" if digest[0] != "0" else "1") + digest[1:]
    lock.write_text(json.dumps(document), encoding="utf-8")
    assert helper.identity(request).cache_key != original.cache_key
    assert calls == []


@pytest.mark.parametrize(
    "change",
    ["version", "base-profile", "optional-profile", "default-version", "metadata", "preview-base"],
)
def test_optional_dependency_cache_unrelated_reviewed_inputs_keep_identity(
    dependency_cache, change
):
    # Given an additional valid Unity row and profiles that do not select the requested family.
    helper, request, _ = dependency_cache
    manifest = json.loads(request.manifest_path.read_text(encoding="utf-8"))
    selected = manifest["versions"][0]
    other = {
        **selected,
        "id": "6000.3.25f1",
        "image": selected["image"].replace(request.version, "6000.3.25f1"),
        "testImage": selected["testImage"].replace(request.version, "6000.3.25f1"),
    }
    manifest["versions"].append(other)
    config = json.loads(request.profiles_path.read_text(encoding="utf-8"))
    config["profiles"]["other-base"] = {
        "unityFamilies": ["2022.3"],
        "packages": {"com.unity.test-framework": {"source": "registry", "version": "1.4.6"}},
    }
    config["optionalProfiles"]["other-optional"] = {
        "unityFamilies": ["6000.3"],
        "packages": {"com.unity.cinemachine": {"source": "registry", "version": "3.1.7"}},
    }
    request.manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
    request.profiles_path.write_text(json.dumps(config), encoding="utf-8")
    original = helper.identity(request)
    # When one unrelated reviewed configuration value changes.
    if change == "version":
        other["testImage"] = other["testImage"].split("@sha256:")[0] + "@sha256:" + "e" * 64
    elif change == "base-profile":
        config["profiles"]["other-base"]["packages"]["com.unity.test-framework"]["version"] = (
            "1.4.7"
        )
    elif change == "optional-profile":
        config["optionalProfiles"]["other-optional"]["packages"]["com.unity.cinemachine"][
            "version"
        ] = "3.1.8"
    elif change == "default-version":
        manifest["defaultVersion"] = other["id"]
    elif change == "metadata":
        manifest["$comment"] = "Updated review metadata"
        config["$comment"] = "Updated review metadata"
    else:
        manifest["previewBaseImage"] = (
            manifest["previewBaseImage"].split("@sha256:")[0] + "@sha256:" + "f" * 64
        )
    request.manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
    request.profiles_path.write_text(json.dumps(config), encoding="utf-8")
    # Then unrelated changes do not invalidate selected immutable dependency inputs.
    assert helper.identity(request) == original


@pytest.mark.parametrize(
    "change",
    [
        "base-pin",
        "optional-pin",
        "editor-source",
        "required-module",
        "testables",
        "essential-resources",
        "input-handler",
        "profile-name",
        "base-selector",
    ],
)
def test_optional_dependency_cache_selected_profile_inputs_invalidate(dependency_cache, change):
    # Given the selected reviewed profiles and shared dependency selectors.
    helper, request, _ = dependency_cache
    original = helper.identity(request)
    config = json.loads(request.profiles_path.read_text(encoding="utf-8"))
    base = config["profiles"]["modern"]
    optional = config["optionalProfiles"]["unity-six-lts"]
    # When a relevant reviewed selector, pin, profile identity or preparation setting changes.
    if change == "base-pin":
        base["packages"]["com.unity.editorcoroutines"]["version"] = "1.1.1"
    elif change == "optional-pin":
        optional["packages"]["com.unity.ai.navigation"]["version"] = "2.0.10"
    elif change == "editor-source":
        base["packages"]["com.unity.ugui"] = {"source": "registry", "version": "2.0.0"}
    elif change == "required-module":
        config["requiredModules"].append("com.unity.modules.audio")
    elif change == "testables":
        optional["testables"].append("com.unity.ugui")
    elif change == "essential-resources":
        optional["essentialResources"] = ["textmeshpro"]
    elif change == "input-handler":
        optional["activeInputHandler"] = 1
    elif change == "profile-name":
        config["profiles"]["reviewed-modern"] = config["profiles"].pop("modern")
    else:
        base["unityMajors"].append(7000)
    request.profiles_path.write_text(json.dumps(config), encoding="utf-8")
    # Then selected dependency/policy changes cannot reuse the previous identity.
    assert helper.identity(request).cache_key != original.cache_key


def test_optional_dependency_cache_invalid_unrelated_version_still_fails_validation(
    dependency_cache,
):
    # Given a selected valid Editor and an invalid unrelated row in the same manifest.
    helper, request, calls = dependency_cache
    manifest = json.loads(request.manifest_path.read_text(encoding="utf-8"))
    selected = manifest["versions"][0]
    manifest["versions"].append(
        {
            **selected,
            "id": "6000.3.25f1",
            "image": "unpinned-image",
            "testImage": selected["testImage"].replace(request.version, "6000.3.25f1"),
        }
    )
    request.manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
    # When identity selection loads and validates the complete manifest.
    with pytest.raises(ValueError, match="digest pin"):
        helper.identity(request)
    # Then narrowing the fingerprint never bypasses configuration validation.
    assert calls == []


@pytest.mark.parametrize(
    "group,selected", [("profiles", "modern"), ("optionalProfiles", "unity-six-lts")]
)
def test_optional_dependency_cache_ambiguous_matching_profile_still_rejected(
    dependency_cache, group, selected
):
    # Given a duplicated reviewed profile that also matches the selected Editor family.
    helper, request, calls = dependency_cache
    config = json.loads(request.profiles_path.read_text(encoding="utf-8"))
    config[group]["duplicate-match"] = config[group][selected]
    request.profiles_path.write_text(json.dumps(config), encoding="utf-8")
    # When selecting immutable cache inputs from ambiguous configuration.
    with pytest.raises(packages.PreparationError, match="Exactly one reviewed base and optional"):
        helper.identity(request)
    # Then no arbitrary profile selection or provider work occurs.
    assert calls == []


def test_optional_dependency_cache_unrelated_edits_reuse_warm_inputs_and_stage_current_source(
    dependency_cache,
):
    # Given a validated cold cache followed by unrelated configuration edits and source changes.
    helper, request, calls = dependency_cache
    cold = helper.prepare(request, request.repo / ".unity-ci/cold")
    cold_report = (request.repo / cold.preparation.resolution_report).read_bytes()
    original_calls = list(calls)
    config = json.loads(request.profiles_path.read_text(encoding="utf-8"))
    config["profiles"]["unrelated"] = {"unityFamilies": ["2022.3"], "packages": {}}
    request.profiles_path.write_text(json.dumps(config, indent=4, sort_keys=True), encoding="utf-8")
    manifest = json.loads(request.manifest_path.read_text(encoding="utf-8"))
    manifest["$comment"] = "Unrelated editor review metadata"
    request.manifest_path.write_text(
        json.dumps(manifest, indent=4, sort_keys=True), encoding="utf-8"
    )
    source = request.repo / "MCPForUnity/Runtime/Fixture.cs"
    source.write_text("class FreshAfterUnrelatedConfig {}", encoding="utf-8")
    # When a warm run uses unchanged selected immutable inputs.
    warm = helper.prepare(request, request.repo / ".unity-ci/warm")
    # Then no providers run and the current source is still staged with the same dependency report.
    assert warm.populated is False and calls == original_calls
    assert (request.repo / warm.preparation.resolution_report).read_bytes() == cold_report
    assert (
        request.repo / ".unity-ci/warm/package/Runtime/Fixture.cs"
    ).read_bytes() == source.read_bytes()


def test_optional_dependency_cache_warm_path_still_checks_dependency_closure(dependency_cache):
    # Given a cache with individually valid packages but incompatible transitive versions.
    helper, request, _ = dependency_cache
    helper.prepare(request, request.repo / ".unity-ci/cold")
    directory = helper.destination(request)
    metadata = (
        directory / "Data/Resources/PackageManager/BuiltInPackages/com.unity.ugui/package.json"
    )
    document = json.loads(metadata.read_text(encoding="utf-8"))
    document["dependencies"]["com.unity.modules.ui"] = "9.0.0"
    metadata.write_text(json.dumps(document), encoding="utf-8")
    receipt_path = directory / "receipt.json"
    receipt = json.loads(receipt_path.read_text(encoding="utf-8"))
    receipt["files"] = helper.inventory(directory)
    receipt_path.write_text(json.dumps(receipt), encoding="utf-8")
    # When a restored cache with matching hashes is used.
    with pytest.raises(packages.PreparationError, match="requires com.unity.modules.ui"):
        helper.prepare(request, request.repo / ".unity-ci/warm")
    # Then semantic validation runs even on a cache hit.
    assert not (request.repo / ".unity-ci/warm").exists()


@pytest.mark.parametrize("damage", ["identity", "minimum", "archive", "wrong_pin"])
def test_optional_dependency_cache_warm_path_checks_package_metadata(dependency_cache, damage):
    # Given a hash-consistent cache with invalid package or archive provenance metadata.
    helper, request, _ = dependency_cache
    helper.prepare(request, request.repo / ".unity-ci/cold")
    directory = helper.destination(request)
    metadata = directory / "Registry/com.unity.ai.navigation@2.0.9/package.json"
    document = json.loads(metadata.read_text(encoding="utf-8"))
    if damage == "identity":
        document["version"] = "2.0.8"
    elif damage == "minimum":
        document["unity"] = "7000.0"
    metadata.write_text(json.dumps(document), encoding="utf-8")
    receipt_path = directory / "receipt.json"
    receipt = json.loads(receipt_path.read_text(encoding="utf-8"))
    receipt["files"] = helper.inventory(directory)
    if damage == "archive":
        receipt["archiveSha256"].pop("com.unity.ai.navigation@2.0.9")
    if damage == "wrong_pin":
        receipt["archiveSha256"]["com.unity.ai.navigation@2.0.9"] = "0" * 64
    receipt_path.write_text(json.dumps(receipt), encoding="utf-8")
    # When the matching hash inventory is consumed on a warm path.
    with pytest.raises(packages.PreparationError):
        helper.prepare(request, request.repo / ".unity-ci/warm")
    # Then metadata compatibility and provenance still prevent a successful preparation.
    assert not (request.repo / ".unity-ci/warm").exists()


@pytest.mark.parametrize("excluded", [".env.local", "signing.key"])
def test_optional_dependency_cache_rejects_excluded_input_before_hashing(
    dependency_cache, excluded
):
    # Given a valid cache restore with an excluded extra input.
    helper, request, _ = dependency_cache
    helper.prepare(request, request.repo / ".unity-ci/cold")
    target = helper.destination(request) / "Registry" / excluded
    target.write_bytes(b"excluded fixture")
    # When it is inventoried for warm preparation.
    with pytest.raises(packages.PreparationError, match="Excluded input"):
        helper.prepare(request, request.repo / ".unity-ci/warm")
    # Then source staging has not occurred.
    assert not (request.repo / ".unity-ci/warm").exists()


def test_optional_dependency_cache_rejects_linked_input(dependency_cache, tmp_path):
    # Given a valid cache restored with a symbolic link to an external fixture.
    helper, request, _ = dependency_cache
    helper.prepare(request, request.repo / ".unity-ci/cold")
    target = helper.destination(request) / "Registry/external"
    try:
        target.symlink_to(tmp_path, target_is_directory=True)
    except OSError:
        pytest.skip("Symbolic link creation is unavailable on this host")
    # When preparation inventories the cache.
    with pytest.raises(packages.PreparationError, match="Linked optional dependency input"):
        helper.prepare(request, request.repo / ".unity-ci/warm")
    # Then no linked data is copied into the prepared output.
    assert not (request.repo / ".unity-ci/warm").exists()


def test_optional_dependency_cache_cli_cold_warm_reports_outputs(
    dependency_cache, monkeypatch, capsys
):
    # Given the actual CLI parser, a hermetic dependency provider and GitHub output surface.
    helper, request, calls = dependency_cache
    monkeypatch.setattr(helper, "ROOT", request.repo)
    outputs = request.repo / "github-output.txt"
    monkeypatch.setenv("GITHUB_OUTPUT", str(outputs))
    common = ["--manifest", str(request.manifest_path), "--profiles", str(request.profiles_path)]
    assert helper.main(["identity", request.version, *common]) == 0
    assert "cache_key=unity-ci-optional-v2-" in outputs.read_text(encoding="utf-8")
    assert (
        helper.main(
            ["prepare", request.version, *common, "--output", str(request.repo / ".unity-ci/cold")]
        )
        == 0
    )
    cold = json.loads(capsys.readouterr().out.splitlines()[-1])
    original_calls = list(calls)
    # When the CLI prepares a second isolated output from warm inputs.
    status = helper.main(
        ["prepare", request.version, *common, "--output", str(request.repo / ".unity-ci/warm")]
    )
    warm = json.loads(capsys.readouterr().out.splitlines()[-1])
    # Then downstream paths are valid and the cache status observes the actual path used.
    assert status == 0 and calls == original_calls
    assert cold["cache_populated"] == "true" and warm["cache_populated"] == "false"
    for key in ("project_path", "resolution_report", "refs"):
        assert (request.repo / warm[key]).exists()
        assert f"{key}={warm[key]}" in outputs.read_text(encoding="utf-8")


def test_optional_dependency_cache_refuses_prepared_source_inside_cache(dependency_cache):
    # Given the controlled dependency cache destination.
    helper, request, calls = dependency_cache
    # When a caller requests prepared source inside that destination.
    with pytest.raises(packages.PreparationError, match="separate from dependency cache"):
        helper.prepare(request, helper.destination(request) / "project")
    # Then no dependency download or source staging occurs.
    assert calls == []
    assert not helper.destination(request).exists()


@pytest.mark.parametrize("extension", [".key", ".pem", ".pfx", ".p12", ".PEM"])
def test_optional_dependency_cache_never_opens_excluded_file(
    dependency_cache, monkeypatch, extension
):
    # Given a cache restore with an excluded fixture and an observer for file opens.
    helper, request, _ = dependency_cache
    helper.prepare(request, request.repo / ".unity-ci/cold")
    fixture = (
        helper.destination(request)
        / "Data/Resources/PackageManager/BuiltInPackages"
        / f"fixture{extension}"
    )
    fixture.write_bytes(b"synthetic excluded fixture")
    original_open = Path.open
    opened = []

    def observe(path, *args, **kwargs):
        if path == fixture:
            opened.append(path)
            pytest.fail("Excluded fixture must be rejected before it is opened")
        return original_open(path, *args, **kwargs)

    monkeypatch.setattr(Path, "open", observe)
    # When warm preparation inventories the restored input.
    with pytest.raises(packages.PreparationError, match="Excluded input"):
        helper.prepare(request, request.repo / ".unity-ci/warm")
    # Then the sensitive-shaped file was never read and no output was staged.
    assert opened == []
    assert not (request.repo / ".unity-ci/warm").exists()


@pytest.mark.parametrize("replacement", [None, [], "invalid", 42, {"archiveSha256": []}])
def test_optional_dependency_cache_rejects_malformed_receipt_types(dependency_cache, replacement):
    # Given a valid cache whose restored receipt has a malformed JSON shape.
    helper, request, _ = dependency_cache
    helper.prepare(request, request.repo / ".unity-ci/cold")
    receipt = helper.destination(request) / "receipt.json"
    receipt.write_text(json.dumps(replacement), encoding="utf-8")
    # When the cache crosses the receipt boundary.
    with pytest.raises(packages.PreparationError, match="Invalid optional dependency cache"):
        helper.prepare(request, request.repo / ".unity-ci/warm")
    # Then invalid types fail closed through the normal diagnostic.
    assert not (request.repo / ".unity-ci/warm").exists()


def test_optional_dependency_cache_refuses_other_repository(dependency_cache, tmp_path):
    # Given a request naming an unrelated checkout.
    helper, request, calls = dependency_cache
    other = tmp_path / "unrelated"
    attempted = helper.CacheRequest(
        request.version, other, request.manifest_path, request.profiles_path
    )
    # When the request tries to identify/populate its dependency cache.
    with pytest.raises(packages.PreparationError, match="current repository"):
        helper.prepare(attempted, other / ".unity-ci/project")
    # Then it fails before reads or writes in that other checkout.
    assert calls == []
    assert not other.exists()


def test_optional_dependency_cache_rejects_archive_list_with_expected_keys(dependency_cache):
    # Given a valid receipt with archive provenance incorrectly shaped as a list of exact keys.
    helper, request, _ = dependency_cache
    helper.prepare(request, request.repo / ".unity-ci/cold")
    path = helper.destination(request) / "receipt.json"
    receipt = json.loads(path.read_text(encoding="utf-8"))
    receipt["archiveSha256"] = list(receipt["archiveSha256"])
    path.write_text(json.dumps(receipt), encoding="utf-8")
    # When the restored receipt crosses the cache boundary.
    with pytest.raises(
        packages.PreparationError, match="Missing exact registry archive provenance"
    ):
        helper.prepare(request, request.repo / ".unity-ci/warm")
    # Then it produces the normal fail-closed diagnostic instead of leaking AttributeError.
    assert not (request.repo / ".unity-ci/warm").exists()


def test_optional_dependency_cache_cold_failure_does_not_publish_cache(dependency_cache):
    # Given an exact registry package incompatible with the selected Editor.
    helper, request, _ = dependency_cache
    source = request.repo.parent / "cache/com.unity.ai.navigation@2.0.9/package.json"
    metadata = json.loads(source.read_text(encoding="utf-8"))
    metadata["unity"] = "7000.0"
    source.write_text(json.dumps(metadata), encoding="utf-8")
    # When cold dependency inputs are downloaded and validated.
    with pytest.raises(packages.PreparationError, match="requires Unity"):
        helper.prepare(request, request.repo / ".unity-ci/cold")
    # Then a failed preparation never publishes reusable inputs or a prepared project.
    assert not helper.destination(request).exists()
    assert not (request.repo / ".unity-ci/cold").exists()


def make_tmp_archive(
    packages_root: Path,
    paths: tuple[str, ...] = TMP_ASSETS,
    *,
    empty: bool = False,
    extra: tuple[str, bytes] | None = None,
    omit_meta: bool = False,
    folder: bool = False,
) -> Path:
    archive_path = (
        packages_root / "com.unity.ugui/Package Resources/TMP Essential Resources.unitypackage"
    )
    archive_path.parent.mkdir(parents=True, exist_ok=True)
    with tarfile.open(archive_path, "w:gz") as archive:
        for index, path in enumerate((*paths, "Assets/TextMesh Pro") if folder else paths):
            guid = f"{index + 1:032x}"
            directory = folder and index == len(paths)
            entries = {
                "pathname": path.encode(),
            }
            if not directory:
                entries["asset"] = b"" if empty else f"resource-{index}".encode()
            if not omit_meta:
                entries["asset.meta"] = (
                    f"fileFormatVersion: 2\nguid: {guid}\n"
                    + ("folderAsset: yes\n" if directory else "")
                ).encode()
            for name, content in entries.items():
                member = tarfile.TarInfo(f"./{guid}/{name}")
                member.size = len(content)
                archive.addfile(member, io.BytesIO(content))
        if extra is not None:
            member = tarfile.TarInfo(extra[0])
            member.type = extra[1]
            archive.addfile(member)
    return archive_path


def test_optional_tmp_essentials_stage_only_generated_assets_and_preserve_guids(
    environment: tuple[Path, Path, Path, Path],
) -> None:
    repo, data, _, profiles = environment
    add_optional_profile(environment)
    make_tmp_archive(data / "Resources/PackageManager/BuiltInPackages", folder=True)
    config = json.loads(profiles.read_text(encoding="utf-8"))
    config["optionalProfiles"]["unity-six-lts"]["essentialResources"] = ["textmeshpro"]
    profiles.write_text(json.dumps(config), encoding="utf-8")
    source = repo / "TestProjects/UnityMCPTests"
    originals = {path: path.read_bytes() for path in source.rglob("*") if path.is_file()}
    result = prepare(environment, include_optional=True)
    project = repo / result.project_path
    for index, path in enumerate(TMP_ASSETS):
        assert (project / path).read_bytes() == f"resource-{index}".encode()
        assert f"guid: {index + 1:032x}" in (project / f"{path}.meta").read_text()
        assert not (source / path).exists()
    assert not (project / "Assets/TextMesh Pro/Examples & Extras").exists()
    assert (
        "guid: 00000000000000000000000000000004"
        in (project / "Assets/TextMesh Pro.meta").read_text()
    )
    for path, content in originals.items():
        assert path.read_bytes() == content


@pytest.mark.parametrize("selector", [["unknown"], ["textmeshpro", "textmeshpro"], "textmeshpro"])
def test_optional_essential_selectors_rejected_before_copying(
    environment: tuple[Path, Path, Path, Path],
    monkeypatch: pytest.MonkeyPatch,
    selector,
) -> None:
    _, _, _, profiles = environment
    add_optional_profile(environment)
    config = json.loads(profiles.read_text(encoding="utf-8"))
    config["optionalProfiles"]["unity-six-lts"]["essentialResources"] = selector
    profiles.write_text(json.dumps(config), encoding="utf-8")
    monkeypatch.setattr(packages, "copy_source", lambda *args: pytest.fail("unexpected copy"))
    with pytest.raises(packages.PreparationError, match="resource"):
        prepare(environment, include_optional=True)


@pytest.mark.parametrize(
    "unsafe",
    [
        "../escape",
        "/Assets/escape",
        "C:/escape",
        "C:\\escape",
        "\\\\server\\escape",
        "Assets/TextMesh Pro/../escape",
        "Assets/TextMesh Pro/CON.asset",
        "Assets/TextMesh Pro/Fonts/unsafe. ",
    ],
)
def test_tmp_essential_pathnames_preflight_all_entries_before_writing(
    tmp_path: Path,
    unsafe: str,
) -> None:
    project = tmp_path / "project"
    (project / "Assets").mkdir(parents=True)
    package_root = tmp_path / "packages"
    make_tmp_archive(package_root, (*TMP_ASSETS, unsafe))
    with pytest.raises(packages.PreparationError):
        packages.stage_tmp_essential_resources(project, package_root)
    assert list((project / "Assets").iterdir()) == []


@pytest.mark.parametrize(
    "name,kind",
    [
        ("../escape", tarfile.REGTYPE),
        ("/absolute", tarfile.REGTYPE),
        ("C:\\escape", tarfile.REGTYPE),
        ("./" + "f" * 32 + "/asset", tarfile.SYMTYPE),
        ("./" + "f" * 32 + "/asset", tarfile.LNKTYPE),
    ],
)
def test_tmp_essential_archive_rejects_unsafe_members(
    tmp_path: Path,
    name: str,
    kind: bytes,
) -> None:
    project = tmp_path / "project"
    (project / "Assets").mkdir(parents=True)
    make_tmp_archive(tmp_path / "packages", extra=(name, kind))
    with pytest.raises(packages.PreparationError):
        packages.stage_tmp_essential_resources(project, tmp_path / "packages")
    assert list((project / "Assets").iterdir()) == []


def test_tmp_essential_ignores_official_appledouble_metadata(tmp_path: Path) -> None:
    project = tmp_path / "project"
    (project / "Assets").mkdir(parents=True)
    make_tmp_archive(
        tmp_path / "packages", extra=("./" + f"{1:032x}" + "/._asset", tarfile.REGTYPE)
    )
    packages.stage_tmp_essential_resources(project, tmp_path / "packages")
    assert (project / TMP_ASSETS[0]).read_bytes() == b"resource-0"
    assert not list(project.rglob("._asset"))


@pytest.mark.parametrize(
    "failure",
    [
        "missing-archive",
        "empty-archive",
        "empty",
        "missing-required",
        "missing-meta",
        "overwrite",
        "meta-overwrite",
        "ancestor-file",
        "duplicate",
    ],
)
def test_tmp_essential_missing_or_conflicting_inputs_leave_project_unchanged(
    tmp_path: Path,
    failure: str,
) -> None:
    project = tmp_path / "project"
    (project / "Assets").mkdir(parents=True)
    package_root = tmp_path / "packages"
    if failure != "missing-archive":
        paths = TMP_ASSETS[:2] if failure == "missing-required" else TMP_ASSETS
        if failure == "empty-archive":
            paths = ()
        if failure == "duplicate":
            paths = (*paths, paths[0])
        make_tmp_archive(
            package_root, paths, empty=failure == "empty", omit_meta=failure == "missing-meta"
        )
    if failure == "overwrite":
        target = project / TMP_ASSETS[0]
        target.parent.mkdir(parents=True)
        target.write_bytes(b"source-project-content")
    if failure == "meta-overwrite":
        target = project / f"{TMP_ASSETS[0]}.meta"
        target.parent.mkdir(parents=True)
        target.write_bytes(b"source-project-guid")
    if failure == "ancestor-file":
        (project / "Assets/TextMesh Pro").write_bytes(b"source-project-file")
    originals = {path: path.read_bytes() for path in project.rglob("*") if path.is_file()}
    with pytest.raises(packages.PreparationError):
        packages.stage_tmp_essential_resources(project, package_root)
    assert {path: path.read_bytes() for path in project.rglob("*") if path.is_file()} == originals


def test_tmp_essential_rejects_linked_destination_before_any_writes(
    tmp_path: Path,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    project = tmp_path / "project"
    (project / "Assets").mkdir(parents=True)
    make_tmp_archive(tmp_path / "packages")
    original = Path.is_symlink
    linked = project / "Assets/TextMesh Pro/Fonts"
    monkeypatch.setattr(Path, "is_symlink", lambda path: path == linked or original(path))
    with pytest.raises(packages.PreparationError, match="Linked"):
        packages.stage_tmp_essential_resources(project, tmp_path / "packages")
    assert list((project / "Assets").iterdir()) == []


@pytest.mark.parametrize("existing_setting", ["absent", "present", "missing-key"])
def test_optional_profile_materializes_dependencies_and_changes_only_isolated_settings(
    environment: tuple[Path, Path, Path, Path], existing_setting: str
) -> None:
    repo, _, _, _ = environment
    add_optional_profile(environment)
    source = repo / "TestProjects/UnityMCPTests"
    settings = source / "ProjectSettings/ProjectSettings.asset"
    if existing_setting != "absent":
        input_handler = "  activeInputHandler: 0\n" if existing_setting == "present" else ""
        settings.write_text(
            f"%YAML 1.1\n--- !u!129 &1\nPlayerSettings:\n{input_handler}  companyName: Keep\n",
            encoding="utf-8",
        )
    originals = {
        path: path.read_bytes()
        for path in (
            source / "Packages/manifest.json",
            source / "Packages/packages-lock.json",
            source / "ProjectSettings/ProjectVersion.txt",
        )
    }
    if existing_setting != "absent":
        originals[settings] = settings.read_bytes()
    result = prepare(environment, include_optional=True)
    project = repo / result.project_path
    manifest = json.loads((project / "Packages/manifest.json").read_text(encoding="utf-8"))
    assert manifest["testables"] == ["com.unity.inputsystem"]
    assert {
        "com.unity.inputsystem",
        "com.unity.ai.navigation",
        "com.unity.modules.jsonserialize",
    } <= manifest["dependencies"].keys()
    generated = (project / "ProjectSettings/ProjectSettings.asset").read_text(encoding="utf-8")
    assert generated.count("activeInputHandler: 2") == 1
    if existing_setting != "absent":
        assert "companyName: Keep" in generated
    else:
        assert "PlayerSettings:" in generated
        assert not settings.exists()
    report = json.loads((repo / result.resolution_report).read_text(encoding="utf-8"))
    assert report["optionalProfile"] == "unity-six-lts"
    for path, content in originals.items():
        assert path.read_bytes() == content


def test_optional_profile_is_opt_in_and_base_output_is_unchanged(
    environment: tuple[Path, Path, Path, Path],
) -> None:
    repo, _, _, _ = environment
    add_optional_profile(environment)
    settings = repo / "TestProjects/UnityMCPTests/ProjectSettings/ProjectSettings.asset"
    original = b"%YAML 1.1\n--- !u!129 &1\nPlayerSettings:\n  activeInputHandler: 0\n"
    settings.write_bytes(original)
    result = prepare(environment)
    project = repo / result.project_path
    manifest = json.loads((project / "Packages/manifest.json").read_text(encoding="utf-8"))
    assert "testables" not in manifest
    assert "com.unity.inputsystem" not in manifest["dependencies"]
    assert "com.unity.ai.navigation" not in manifest["dependencies"]
    assert (project / "ProjectSettings/ProjectSettings.asset").read_bytes() == original
    assert settings.read_bytes() == original
    report = json.loads((repo / result.resolution_report).read_text(encoding="utf-8"))
    assert "optionalProfile" not in report


def test_optional_overlay_replaces_base_package_spec_before_dependency_resolution(
    environment: tuple[Path, Path, Path, Path],
) -> None:
    repo, _, _, profiles = environment
    add_optional_profile(environment)
    config = json.loads(profiles.read_text(encoding="utf-8"))
    config["profiles"]["modern"]["packages"]["com.unity.inputsystem"] = {
        "source": "registry",
        "version": "99.0.0",
    }
    profiles.write_text(json.dumps(config), encoding="utf-8")
    result = prepare(environment, include_optional=True)
    report = json.loads((repo / result.resolution_report).read_text(encoding="utf-8"))
    resolved = {item["name"]: item for item in report["packages"]}
    assert resolved["com.unity.inputsystem"]["source"] == "editor"
    assert resolved["com.unity.inputsystem"]["version"] == "1.14.0"
    assert "com.unity.modules.jsonserialize" in resolved


@pytest.mark.parametrize("ambiguous", [False, True])
def test_optional_profile_requires_exactly_one_family_match_before_output_creation(
    environment: tuple[Path, Path, Path, Path], ambiguous: bool
) -> None:
    repo, _, _, profiles = environment
    add_optional_profile(environment)
    config = json.loads(profiles.read_text(encoding="utf-8"))
    profile = config["optionalProfiles"]["unity-six-lts"]
    if ambiguous:
        config["optionalProfiles"]["duplicate"] = profile
    else:
        profile["unityFamilies"] = ["6000.3"]
    profiles.write_text(json.dumps(config), encoding="utf-8")
    with pytest.raises(packages.PreparationError, match="Exactly one optional package profile"):
        prepare(environment, include_optional=True)
    assert not (repo / ".unity-ci/6000.0.69f1").exists()


def test_optional_matrix_selects_existing_compatible_version_rows(
    environment: tuple[Path, Path, Path, Path],
) -> None:
    _, _, _, profiles = environment
    add_optional_profile(environment)
    rows = packages.optional_matrix(ROOT / "tools/unity-versions.json", profiles_path=profiles)
    manifest = json.loads((ROOT / "tools/unity-versions.json").read_text(encoding="utf-8"))
    expected = [
        {"version": row["id"], "channel": row["channel"]}
        for row in manifest["versions"]
        if row["id"].startswith("6000.0.")
    ]
    assert rows == expected
    assert rows


@pytest.mark.parametrize("ambiguous", [False, True])
def test_optional_matrix_rejects_missing_or_ambiguous_compatible_profiles(
    environment: tuple[Path, Path, Path, Path], ambiguous: bool
) -> None:
    _, _, _, profiles = environment
    add_optional_profile(environment)
    config = json.loads(profiles.read_text(encoding="utf-8"))
    profile = config["optionalProfiles"]["unity-six-lts"]
    if ambiguous:
        config["optionalProfiles"]["duplicate"] = profile
    else:
        profile["unityFamilies"] = ["9999.0"]
    profiles.write_text(json.dumps(config), encoding="utf-8")
    with pytest.raises(packages.PreparationError, match="optional"):
        packages.optional_matrix(ROOT / "tools/unity-versions.json", profiles_path=profiles)


def test_optional_matrix_cli_emits_rows_without_preparing_editor(
    environment: tuple[Path, Path, Path, Path],
    monkeypatch: pytest.MonkeyPatch,
    capsys: pytest.CaptureFixture[str],
) -> None:
    _, _, _, profiles = environment
    add_optional_profile(environment)
    monkeypatch.setattr(
        sys,
        "argv",
        [
            "unity_ci_packages.py",
            "optional-matrix",
            "--profiles",
            str(profiles),
        ],
    )
    monkeypatch.setattr(
        packages,
        "copy_image_packages",
        lambda *args, **kwargs: pytest.fail("unexpected Docker operation"),
    )
    monkeypatch.setattr(
        packages, "prepare", lambda *args, **kwargs: pytest.fail("unexpected project preparation")
    )
    assert packages.main() == 0
    rows = json.loads(capsys.readouterr().out)
    assert rows
    assert all(row["version"].startswith("6000.0.") for row in rows)
    assert all(set(row) == {"version", "channel"} for row in rows)


def test_prepare_cli_forwards_optional_opt_in(
    tmp_path: Path,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.delenv("GITHUB_OUTPUT", raising=False)
    profiles = tmp_path / "profiles.json"
    monkeypatch.setattr(
        sys,
        "argv",
        [
            "unity_ci_packages.py",
            "prepare",
            "--unity-version",
            "6000.0.84f1",
            "--unity-data",
            str(tmp_path),
            "--output",
            ".unity-ci/optional",
            "--profiles",
            str(profiles),
            "--include-optional",
        ],
    )
    calls = []

    def record(*args, **kwargs):
        calls.append((args, kwargs))
        return packages.Preparation("refs", "framework", "project", "receipt", "coroutines")

    monkeypatch.setattr(packages, "prepare", record)
    assert packages.main() == 0
    assert len(calls) == 1
    assert calls[0][1]["include_optional"] is True
    assert calls[0][1]["profiles_path"] == profiles


@pytest.mark.parametrize("missing", ["--unity-version", "--unity-data", "--output"])
def test_prepare_cli_still_requires_existing_arguments(
    tmp_path: Path,
    monkeypatch: pytest.MonkeyPatch,
    missing: str,
) -> None:
    arguments = {
        "--unity-version": "6000.0.84f1",
        "--unity-data": str(tmp_path),
        "--output": ".unity-ci/optional",
    }
    del arguments[missing]
    monkeypatch.setattr(
        sys,
        "argv",
        [
            "unity_ci_packages.py",
            "prepare",
            "--include-optional",
            *(part for pair in arguments.items() for part in pair),
        ],
    )
    with pytest.raises(SystemExit) as error:
        packages.main()
    assert error.value.code == 2


def test_modern_profile_uses_editor_framework_and_preserves_originals(
    environment: tuple[Path, Path, Path, Path],
) -> None:
    repo, _, _, _ = environment
    originals = {
        path: path.read_bytes()
        for path in (
            repo / "MCPForUnity" / "package.json",
            repo / "TestProjects" / "UnityMCPTests" / "Packages" / "manifest.json",
            repo / "TestProjects" / "UnityMCPTests" / "Packages" / "packages-lock.json",
            repo / "TestProjects" / "UnityMCPTests" / "ProjectSettings" / "ProjectVersion.txt",
        )
    }
    result = prepare(environment)
    project = repo / result.project_path
    framework = repo / result.test_framework_source
    assert (
        json.loads((framework / "package.json").read_text(encoding="utf-8"))["version"] == "1.6.0"
    )
    assert (repo / result.refs / "nunit.framework.dll").read_bytes() == b"selected nunit"
    manifest = json.loads((project / "Packages" / "manifest.json").read_text(encoding="utf-8"))
    assert "legacy.ide" not in manifest["dependencies"]
    for name in (
        "com.unity.test-framework",
        "com.unity.ext.nunit",
        "com.unity.ugui",
        "com.unity.nuget.newtonsoft-json",
        "com.unity.editorcoroutines",
        "com.coplaydev.unity-mcp",
    ):
        target = (
            project / "Packages" / manifest["dependencies"][name].removeprefix("file:")
        ).resolve()
        assert target.is_dir()
    copied = json.loads(
        (repo / ".unity-ci" / "6000.0.69f1" / "package" / "package.json").read_text(
            encoding="utf-8"
        )
    )
    assert copied["dependencies"]["com.unity.test-framework"] == "1.6.0"
    assert (
        repo / ".unity-ci" / "6000.0.69f1" / "package" / "Runtime" / "Fixture.cs.meta"
    ).read_text(encoding="utf-8") == "guid: preserved"
    assert not (project / "Library").exists()
    assert not (project / "Packages" / "packages-lock.json").exists()
    assert (project / "ProjectSettings" / "ProjectVersion.txt").read_text(encoding="utf-8") == (
        "m_EditorVersion: 6000.0.69f1\n"
    )
    assert all(path.read_bytes() == original for path, original in originals.items())
    assert (repo / result.editor_coroutines_source / "Editor/Fixture.cs").is_file()


@pytest.mark.parametrize("missing", ["Editor", "asmdef", "sources", "assembly-name"])
def test_editor_coroutines_requires_verified_editor_assembly_sources(
    environment: tuple[Path, Path, Path, Path],
    missing: str,
) -> None:
    repo, _, cache, _ = environment
    editor = cache / "com.unity.editorcoroutines@1.1.0/Editor"
    if missing == "Editor":
        shutil.rmtree(editor)
    elif missing == "asmdef":
        (editor / "Unity.EditorCoroutines.Editor.asmdef").unlink()
    elif missing == "sources":
        (editor / "Fixture.cs").unlink()
    else:
        (editor / "Unity.EditorCoroutines.Editor.asmdef").write_text(
            '{"name":"Wrong.Assembly"}', encoding="utf-8"
        )
    with pytest.raises(packages.PreparationError, match="Editor Coroutines"):
        prepare(environment)
    assert not (repo / ".unity-ci/6000.0.69f1").exists()


def test_missing_builtin_fails_without_registry_fallback(
    environment: tuple[Path, Path, Path, Path], monkeypatch: pytest.MonkeyPatch
) -> None:
    _, data, _, _ = environment
    (
        data
        / "Resources"
        / "PackageManager"
        / "BuiltInPackages"
        / "com.unity.test-framework"
        / "package.json"
    ).unlink()
    monkeypatch.setattr(
        packages,
        "fetch_registry_package",
        lambda *args: pytest.fail("unexpected registry fallback"),
    )
    with pytest.raises(packages.PreparationError, match="com.unity.test-framework"):
        prepare(environment)


def test_package_minimum_unity_is_enforced(environment: tuple[Path, Path, Path, Path]) -> None:
    _, data, _, _ = environment
    metadata = (
        data
        / "Resources"
        / "PackageManager"
        / "BuiltInPackages"
        / "com.unity.test-framework"
        / "package.json"
    )
    value = json.loads(metadata.read_text(encoding="utf-8"))
    value["unity"] = "6000.7"
    metadata.write_text(json.dumps(value), encoding="utf-8")
    with pytest.raises(packages.PreparationError, match="requires Unity"):
        prepare(environment)


@pytest.mark.parametrize("selected", ["6000.7.0a6", "6000.7.0b2"])
def test_prerelease_cannot_satisfy_explicit_stable_minimum(
    environment: tuple[Path, Path, Path, Path], selected: str
) -> None:
    _, data, _, _ = environment
    metadata = (
        data
        / "Resources"
        / "PackageManager"
        / "BuiltInPackages"
        / "com.unity.test-framework"
        / "package.json"
    )
    value = json.loads(metadata.read_text(encoding="utf-8"))
    value.update(unity="6000.7", unityRelease="0f1")
    metadata.write_text(json.dumps(value), encoding="utf-8")
    with pytest.raises(packages.PreparationError, match="requires Unity"):
        prepare(environment, selected)


def test_transitive_minimum_cannot_be_silently_downgraded(
    environment: tuple[Path, Path, Path, Path],
) -> None:
    _, data, _, _ = environment
    metadata = (
        data
        / "Resources"
        / "PackageManager"
        / "BuiltInPackages"
        / "com.unity.ext.nunit"
        / "package.json"
    )
    value = json.loads(metadata.read_text(encoding="utf-8"))
    value["version"] = "2.0.2"
    metadata.write_text(json.dumps(value), encoding="utf-8")
    with pytest.raises(packages.PreparationError, match="requires com.unity.ext.nunit"):
        prepare(environment)


def test_missing_nunit_reports_bundled_layout_without_selecting_unverified_dll(
    environment: tuple[Path, Path, Path, Path],
) -> None:
    repo, data, _, _ = environment
    builtin = data / "Resources/PackageManager/BuiltInPackages"
    nunit = builtin / "com.unity.ext.nunit"
    (nunit / "net40/unity-custom/nunit.framework.dll").unlink()
    alternative = nunit / "unverified-target/nunit.framework.dll"
    alternative.parent.mkdir()
    alternative.write_bytes(b"not an established Editor reference")
    (alternative.with_suffix(".dll.meta")).write_text(
        "PluginImporter:\n  platformData:\n  - first:\n      Editor: Editor\n    second:\n      enabled: 0\n",
        encoding="utf-8",
    )
    asmdef = (
        builtin / "com.unity.test-framework/UnityEditor.TestRunner/UnityEditor.TestRunner.asmdef"
    )
    asmdef.write_text(
        json.dumps(
            {
                "name": "UnityEditor.TestRunner",
                "includePlatforms": ["Editor"],
                "precompiledReferences": ["nunit.framework.dll"],
            }
        ),
        encoding="utf-8",
    )
    with pytest.raises(packages.PreparationError) as caught:
        prepare(environment, "6000.6.4f1")
    message = str(caught.value)
    assert message.startswith(
        "Required reference DLL missing: com.unity.ext.nunit/net40/unity-custom/nunit.framework.dll"
    )
    diagnostic = json.loads(message.split("; diagnostic=", 1)[1])
    assert diagnostic["unityVersion"] == "6000.6.4f1"
    assert diagnostic["package"] == "com.unity.ext.nunit@2.0.5"
    assert diagnostic["dllPaths"] == ["unverified-target/nunit.framework.dll"]
    assert "enabled: 0" in diagnostic["pluginMetadata"][0]["content"]
    assert diagnostic["referencingAssemblies"] == [
        {
            "path": "com.unity.test-framework/UnityEditor.TestRunner/UnityEditor.TestRunner.asmdef",
            "name": "UnityEditor.TestRunner",
            "includePlatforms": ["Editor"],
            "precompiledReferences": ["nunit.framework.dll"],
        }
    ]
    assert not (repo / ".unity-ci/6000.6.4f1").exists()


def test_missing_reference_diagnostic_is_bounded_and_single_line(
    environment: tuple[Path, Path, Path, Path],
) -> None:
    _, data, _, _ = environment
    nunit = data / "Resources/PackageManager/BuiltInPackages/com.unity.ext.nunit"
    (nunit / "net40/unity-custom/nunit.framework.dll").unlink()
    for index in range(30):
        dll = nunit / f"candidate-{index:02}/nunit.framework.dll"
        dll.parent.mkdir()
        dll.write_bytes(b"unverified")
        dll.with_suffix(".dll.meta").write_text("PluginImporter:\n" + "x" * 8000, encoding="utf-8")
    with pytest.raises(packages.PreparationError) as caught:
        prepare(environment)
    message = str(caught.value)
    assert "\n" not in message and "\r" not in message
    diagnostic = json.loads(message.split("; diagnostic=", 1)[1])
    assert len(diagnostic["dllPaths"]) == 20
    assert diagnostic["dllPathsTruncated"] is True
    assert len(diagnostic["pluginMetadata"]) == 4
    assert all(
        len(item["content"]) <= 4096 and item["truncated"] for item in diagnostic["pluginMetadata"]
    )
    assert len(message) < 20000


def bundled_nunit_21(environment: tuple[Path, Path, Path, Path], version: str = "2.1.0") -> Path:
    _, data, _, _ = environment
    directory = data / "Resources/PackageManager/BuiltInPackages/com.unity.ext.nunit"
    metadata = json.loads((directory / "package.json").read_text(encoding="utf-8"))
    metadata.update(version=version, unity="6000.6")
    (directory / "package.json").write_text(json.dumps(metadata), encoding="utf-8")
    previous = directory / "net40/unity-custom/nunit.framework.dll"
    dll = directory / "net472/unity-custom/nunit.framework.dll"
    dll.parent.mkdir(parents=True)
    previous.rename(dll)
    dll.with_suffix(".dll.meta").write_text(
        "fileFormatVersion: 2\nguid: e59094b434ebb46e6844f02ec9c4dc42", encoding="utf-8"
    )
    return dll


@pytest.mark.parametrize("version", ["6000.6.4f1", "6000.7.0b2", "6000.7.0a6"])
@pytest.mark.parametrize("nunit_version", ["2.1.0", "2.1.1"])
def test_bundled_nunit_21_uses_verified_net472_editor_reference(
    environment: tuple[Path, Path, Path, Path], version: str, nunit_version: str
) -> None:
    repo, _, _, _ = environment
    dll = bundled_nunit_21(environment, nunit_version)
    original = dll.read_bytes()
    result = prepare(environment, version)
    assert (repo / result.refs / "nunit.framework.dll").read_bytes() == original
    report = json.loads((repo / result.resolution_report).read_text(encoding="utf-8"))
    assert (
        next(item for item in report["packages"] if item["name"] == "com.unity.ext.nunit")[
            "version"
        ]
        == nunit_version
    )
    assert dll.read_bytes() == original


def test_unity7_profile_stages_its_verified_bundled_framework_nunit_and_ugui(environment):
    # Given the package versions and default Editor import metadata in 7000.0.0a7.
    repo, data, cache, _ = environment
    dll = bundled_nunit_21(environment, "2.1.2")
    builtin = data / "Resources/PackageManager/BuiltInPackages"
    for name, version in (("com.unity.test-framework", "1.9.0"), ("com.unity.ugui", "7.0.0")):
        metadata = builtin / name / "package.json"
        value = json.loads(metadata.read_text(encoding="utf-8"))
        value["version"] = version
        metadata.write_text(json.dumps(value), encoding="utf-8")
    config = json.loads(packages.PROFILES.read_text(encoding="utf-8"))
    for name in config["requiredModules"]:
        if not (builtin / name).exists():
            make_package(builtin, name, "1.0.0")
    # When preparing the real Unity 7 profile, preserve the public package minimum.
    result = packages.prepare(
        "7000.0.0a7", data, repo / ".unity-ci/7000.0.0a7", repo=repo, registry_cache=cache
    )
    # Then native testing and compilation consume these bundled sources and NUnit DLL.
    report = json.loads((repo / result.resolution_report).read_text(encoding="utf-8"))
    assert report["profile"] == "unity-seven"
    assert (repo / result.refs / "nunit.framework.dll").read_bytes() == dll.read_bytes()
    resolved = {item["name"]: item for item in report["packages"]}
    for name in ("com.unity.test-framework", "com.unity.ext.nunit", "com.unity.ugui"):
        assert resolved[name]["source"] == "editor"
    assert resolved["com.unity.ext.nunit"]["version"] == "2.1.2"


@pytest.mark.parametrize(
    "invalid", ["missing", "ambiguous", "importer", "metadata", "version", "registry", "old-editor"]
)
@pytest.mark.parametrize("nunit_version", ["2.1.0", "2.1.1"])
def test_bundled_nunit_21_rejects_unverified_layout(
    environment: tuple[Path, Path, Path, Path], invalid: str, nunit_version: str
) -> None:
    repo, _, cache, profiles = environment
    dll = bundled_nunit_21(environment, nunit_version)
    selected = "6000.6.4f1"
    if invalid == "missing":
        dll.unlink()
    elif invalid == "ambiguous":
        other = dll.parents[2] / "netstandard/nunit.framework.dll"
        other.parent.mkdir()
        other.write_bytes(b"another target")
    elif invalid == "importer":
        dll.with_suffix(".dll.meta").write_text(
            "PluginImporter:\n  platformData:\n  - first:\n      Editor: Editor\n    second:\n      enabled: 0\n",
            encoding="utf-8",
        )
    elif invalid == "metadata":
        dll.with_suffix(".dll.meta").unlink()
    elif invalid == "version":
        metadata = dll.parents[2] / "package.json"
        value = json.loads(metadata.read_text(encoding="utf-8"))
        value["version"] = "2.1.2"
        metadata.write_text(json.dumps(value), encoding="utf-8")
    elif invalid == "registry":
        shutil.copytree(dll.parents[2], cache / f"com.unity.ext.nunit@{nunit_version}")
        value = json.loads(profiles.read_text(encoding="utf-8"))
        value["profiles"]["modern"]["packages"]["com.unity.ext.nunit"] = {
            "source": "registry",
            "version": nunit_version,
        }
        profiles.write_text(json.dumps(value), encoding="utf-8")
    else:
        selected = "6000.3.25f1"
        metadata = dll.parents[2] / "package.json"
        value = json.loads(metadata.read_text(encoding="utf-8"))
        value["unity"] = "6000.0"
        metadata.write_text(json.dumps(value), encoding="utf-8")
    with pytest.raises(packages.PreparationError, match="diagnostic="):
        prepare(environment, selected)
    assert not (repo / ".unity-ci" / selected).exists()


@pytest.mark.parametrize(
    "image",
    [
        "unity-mcp-editor:6000.7.0b2",
        "unity-mcp-editor:6000.7.0b2-tests",
        "unityci/editor:ubuntu-6000.7.0b2-base-3@sha256:" + "a" * 64,
        "unityci/editor:ubuntu-6000.7.0b2-linux-il2cpp-3@sha256:" + "a" * 64,
        "unityci/editor:ubuntu-6000.7.0b2-base-4@sha256:" + "a" * 64,
        "unityci/editor:ubuntu-6000.7.0b2-linux-il2cpp-4@sha256:" + "a" * 64,
    ],
)
def test_image_extraction_never_starts_editor_and_cleans_container(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, image: str
) -> None:
    calls: list[list[str]] = []

    def run(command: list[str], **kwargs):
        calls.append(command)
        return subprocess.CompletedProcess(command, 0, stdout="b" * 64 + "\n")

    monkeypatch.setattr(packages.subprocess, "run", run)
    packages.copy_image_packages(image, tmp_path / "editor", unity_version="6000.7.0b2")
    assert [call[1] for call in calls] == ["create", "cp", "rm"]
    assert calls[1][2].endswith(":/opt/unity/Editor/Data/Resources/PackageManager/BuiltInPackages")
    assert calls[2] == ["docker", "rm", "b" * 64]


def test_image_copy_failure_still_removes_stopped_container(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    calls: list[list[str]] = []

    def run(command: list[str], **kwargs):
        calls.append(command)
        if command[1] == "cp":
            raise subprocess.CalledProcessError(1, command)
        return subprocess.CompletedProcess(command, 0, stdout="c" * 64)

    monkeypatch.setattr(packages.subprocess, "run", run)
    with pytest.raises(subprocess.CalledProcessError):
        packages.copy_image_packages(
            "unity-mcp-editor:6000.7.0a6", tmp_path / "editor", unity_version="6000.7.0a6"
        )
    assert calls[-1] == ["docker", "rm", "c" * 64]


@pytest.mark.parametrize(
    "image",
    [
        "ubuntu:latest",
        "unityci/editor:latest",
        "unityci/editor:ubuntu-6000.7.0b2-base-3",
        "unity-mcp-editor:6000.7.0a6",
    ],
)
def test_image_validation_rejects_mutable_or_mismatched_provider_refs(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, image: str
) -> None:
    monkeypatch.setattr(
        packages.subprocess,
        "run",
        lambda *args, **kwargs: pytest.fail("unexpected Docker operation"),
    )
    with pytest.raises(packages.PreparationError):
        packages.copy_image_packages(image, tmp_path / "editor", unity_version="6000.7.0b2")


@pytest.mark.parametrize(
    "name,kind",
    [
        ("../escape", tarfile.REGTYPE),
        ("/absolute", tarfile.REGTYPE),
        ("package/link", tarfile.SYMTYPE),
        ("package/hardlink", tarfile.LNKTYPE),
        ("package/device", tarfile.CHRTYPE),
    ],
)
def test_registry_extraction_rejects_unsafe_members(tmp_path: Path, name: str, kind: bytes) -> None:
    content = io.BytesIO()
    with tarfile.open(fileobj=content, mode="w:gz") as archive:
        member = tarfile.TarInfo(name)
        member.type = kind
        archive.addfile(member)
    with pytest.raises(packages.PreparationError, match="Unsafe"):
        packages.extract_package(content.getvalue(), tmp_path / "destination")
    assert not (tmp_path / "escape").exists()


@pytest.mark.parametrize(
    "version,profile,framework,coroutines",
    [
        ("2021.3.45f2", "legacy-lts", "1.4.6", "1.0.1"),
        ("2022.3.76f1", "unity-2022-lts", "1.4.6", "1.1.0"),
        ("6000.0.84f1", "unity-six", "1.6.0", "1.1.0"),
        ("6000.3.25f1", "unity-six", "1.6.0", "1.1.0"),
        ("6000.6.4f1", "unity-six", "1.6.0", "1.1.0"),
        ("6000.7.0b2", "unity-six", "1.6.0", "1.1.0"),
        ("6000.7.0a6", "unity-six", "1.6.0", "1.1.0"),
    ],
)
def test_real_profile_matrix_selects_verified_legacy_or_editor_sources(
    environment: tuple[Path, Path, Path, Path],
    version: str,
    profile: str,
    framework: str,
    coroutines: str,
) -> None:
    repo, data, cache, _ = environment
    builtin = data / "Resources/PackageManager/BuiltInPackages"
    config = json.loads(packages.PROFILES.read_text(encoding="utf-8"))
    for name in config["requiredModules"]:
        if not (builtin / name).exists():
            make_package(builtin, name, "1.0.0")
    for name, selected in (("com.unity.test-framework", "1.4.6"), ("com.unity.ext.nunit", "2.0.5")):
        target = cache / f"{name}@{selected}"
        shutil.copytree(builtin / name, target)
        metadata = json.loads((target / "package.json").read_text(encoding="utf-8"))
        metadata.update(version=selected, unity="2019.4")
        (target / "package.json").write_text(json.dumps(metadata), encoding="utf-8")
    result = packages.prepare(
        version, data, repo / ".unity-ci" / version, repo=repo, registry_cache=cache
    )
    report = json.loads((repo / result.resolution_report).read_text(encoding="utf-8"))
    assert report["profile"] == profile
    resolved = {item["name"]: item for item in report["packages"]}
    assert resolved["com.unity.test-framework"]["version"] == framework
    assert resolved["com.unity.test-framework"]["source"] == (
        "editor" if profile == "unity-six" else "registry-cache"
    )
    assert resolved["com.unity.editorcoroutines"]["version"] == coroutines
    assert resolved["com.unity.editorcoroutines"]["source"] == "registry-cache"
    assert resolved["com.unity.editorcoroutines"]["minimumUnity"] == (
        "2018.1" if coroutines == "1.0.1" else "2022.3"
    )
    assert (
        repo / result.editor_coroutines_source / "Editor/Unity.EditorCoroutines.Editor.asmdef"
    ).is_file()
    assert {"com.unity.ugui", "com.unity.modules.ai"} <= resolved.keys()
    assert (
        not {"com.unity.ai.navigation", "com.unity.textmeshpro", "com.unity.timeline"}
        & resolved.keys()
    )


def test_unknown_transitive_dependency_fails_closed(
    environment: tuple[Path, Path, Path, Path],
) -> None:
    repo, data, _, _ = environment
    metadata = (
        data / "Resources/PackageManager/BuiltInPackages/com.unity.test-framework/package.json"
    )
    value = json.loads(metadata.read_text(encoding="utf-8"))
    value["dependencies"]["com.unity.unreviewed"] = "1.0.0"
    metadata.write_text(json.dumps(value), encoding="utf-8")
    with pytest.raises(packages.PreparationError, match="Unprofiled transitive"):
        prepare(environment)
    assert not (repo / ".unity-ci/6000.0.69f1").exists()


def test_registry_archive_integrity_failure_does_not_extract(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    metadata = {
        "versions": {
            "3.2.2": {
                "name": "com.unity.nuget.newtonsoft-json",
                "version": "3.2.2",
                "dist": {"tarball": "https://packages.unity.com/package.tgz", "shasum": "a" * 40},
            }
        }
    }
    responses = iter((json.dumps(metadata).encode(), b"wrong archive"))
    monkeypatch.setattr(packages, "urlopen", lambda *args, **kwargs: io.BytesIO(next(responses)))
    target = tmp_path / "package"
    with pytest.raises(packages.PreparationError, match="integrity mismatch"):
        packages.fetch_registry_package("com.unity.nuget.newtonsoft-json", "3.2.2", target)
    assert not target.exists()


def test_main_exports_all_outputs_only_after_success(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    output = tmp_path / "github-output"
    monkeypatch.setenv("GITHUB_OUTPUT", str(output))
    monkeypatch.setattr(
        sys,
        "argv",
        [
            "unity_ci_packages.py",
            "prepare",
            "--unity-version",
            "6000.7.0b2",
            "--unity-data",
            str(tmp_path),
            "--output",
            ".unity-ci/profile",
        ],
    )
    expected = packages.Preparation(
        "a/refs", "a/framework", "a/project", "a/resolved-packages.json", "a/coroutines"
    )
    monkeypatch.setattr(packages, "prepare", lambda *args, **kwargs: expected)
    assert packages.main() == 0
    assert dict(line.split("=", 1) for line in output.read_text(encoding="utf-8").splitlines()) == {
        "refs": expected.refs,
        "test_framework_source": expected.test_framework_source,
        "project_path": expected.project_path,
        "resolution_report": expected.resolution_report,
        "editor_coroutines_source": expected.editor_coroutines_source,
        "input_system_source": expected.input_system_source,
    }

    def fail(*args, **kwargs):
        raise packages.PreparationError("missing bundle")

    monkeypatch.setattr(packages, "prepare", fail)
    previous = output.read_bytes()
    assert packages.main() == 1
    assert output.read_bytes() == previous


def test_family_only_minimum_accepts_prerelease_editor(
    environment: tuple[Path, Path, Path, Path],
) -> None:
    _, data, _, _ = environment
    metadata = (
        data / "Resources/PackageManager/BuiltInPackages/com.unity.test-framework/package.json"
    )
    value = json.loads(metadata.read_text(encoding="utf-8"))
    value["unity"] = "6000.7"
    metadata.write_text(json.dumps(value), encoding="utf-8")
    assert prepare(environment, "6000.7.0a6").project_path.endswith("/project")


@pytest.mark.parametrize("input_kind", ["editor", "registry-cache"])
def test_output_inside_package_inputs_is_rejected_before_copying_or_creating_parents(
    environment: tuple[Path, Path, Path, Path],
    monkeypatch: pytest.MonkeyPatch,
    input_kind: str,
) -> None:
    repo, data, cache, profiles = environment
    inputs = repo / "package-inputs"
    shutil.copytree(data if input_kind == "editor" else cache, inputs)
    if input_kind == "editor":
        data = inputs
        package = inputs / "Resources/PackageManager/BuiltInPackages/com.unity.ugui"
    else:
        cache = inputs
        package = inputs / "com.unity.nuget.newtonsoft-json@3.2.2"
    output = package / "new-parent/output"
    original_files = {
        path.relative_to(inputs): path.read_bytes() for path in inputs.rglob("*") if path.is_file()
    }
    original_directories = {path.relative_to(inputs) for path in inputs.rglob("*") if path.is_dir()}
    monkeypatch.setattr(
        packages,
        "copy_source",
        lambda *args: pytest.fail("copied before rejecting output inside inputs"),
    )
    with pytest.raises(packages.PreparationError, match="[Oo]utput"):
        packages.prepare(
            "6000.0.69f1", data, output, repo=repo, profiles_path=profiles, registry_cache=cache
        )
    assert not output.parent.exists()
    assert {
        path.relative_to(inputs): path.read_bytes() for path in inputs.rglob("*") if path.is_file()
    } == original_files
    assert {
        path.relative_to(inputs) for path in inputs.rglob("*") if path.is_dir()
    } == original_directories


@pytest.mark.parametrize("input_kind", ["editor", "registry-cache"])
def test_repo_local_package_inputs_allow_separate_output_with_existing_owned_parent(
    environment: tuple[Path, Path, Path, Path],
    input_kind: str,
) -> None:
    repo, data, cache, profiles = environment
    inputs = repo / "package-inputs"
    shutil.copytree(data if input_kind == "editor" else cache, inputs)
    if input_kind == "editor":
        data = inputs
    else:
        cache = inputs
    output = repo / "owned/nested/output"
    output.parent.mkdir(parents=True)
    original_files = {
        path.relative_to(inputs): path.read_bytes() for path in inputs.rglob("*") if path.is_file()
    }
    result = packages.prepare(
        "6000.0.69f1", data, output, repo=repo, profiles_path=profiles, registry_cache=cache
    )
    assert (repo / result.project_path).is_dir()
    assert {
        path.relative_to(inputs): path.read_bytes() for path in inputs.rglob("*") if path.is_file()
    } == original_files


def registry_archive(entries: list[tuple[str, bytes]]) -> bytes:
    content = io.BytesIO()
    with tarfile.open(fileobj=content, mode="w:gz") as archive:
        for name, payload in entries:
            member = tarfile.TarInfo(name)
            member.size = len(payload)
            archive.addfile(member, io.BytesIO(payload))
    return content.getvalue()


@pytest.mark.parametrize("good_archive", [True, False])
def test_native_fixture_sources_and_exact_editor_archive(environment, tmp_path, good_archive):
    repo, data, cache, profiles = environment
    name = "com.unity.fixture-rules"
    entry = json.dumps({"name": name, "version": "1.0.1"}).encode()
    content = registry_archive([("package/package.json", entry)])
    archive = data / f"Resources/PackageManager/Editor/{name}-1.0.1.tgz"
    archive.parent.mkdir()
    archive.write_bytes(content)
    source = repo / "Selected.cs"
    source.write_bytes(b"class Selected {}")
    output = tmp_path / "external-output"
    digest = hashlib.sha256(content).hexdigest() if good_archive else "0" * 64

    def stage():
        return packages.prepare(
            "6000.0.69f1",
            data,
            output,
            repo=repo,
            profiles_path=profiles,
            registry_cache=cache,
            extra_packages={
                name: {"source": "editor-archive", "version": "1.0.1", "sha256": digest}
            },
            fixture_sources={"Assets/Scripts/Selected.cs": source},
        )

    if not good_archive:
        with pytest.raises(packages.PreparationError, match="archive integrity mismatch"):
            stage()
        assert not output.exists()
        return
    result = stage()
    project = Path(result.project_path)
    assert project == output / "project"
    assert (project / "Assets/Scripts/Selected.cs").read_bytes() == source.read_bytes()
    assert not (project / "Assets/Fixture.cs").exists()
    assert (output / "package/package.json").read_bytes() == (
        repo / "MCPForUnity/package.json"
    ).read_bytes()
    report = json.loads(Path(result.resolution_report).read_bytes())
    record = next(item for item in report["packages"] if item["name"] == name)
    assert record["source"] == "editor-archive" and record["integrity"]["archiveSha256"] == digest


@pytest.mark.parametrize("conflict", ["package/a", "package/./a", "package/A", "package/a/child"])
def test_registry_archive_collisions_fail_before_extracting_any_files(
    tmp_path: Path,
    conflict: str,
) -> None:
    destination = tmp_path / "destination"
    content = registry_archive([("package/a", b"first"), (conflict, b"second")])
    with pytest.raises(packages.PreparationError):
        packages.extract_package(content, destination)
    assert not destination.exists()


def test_registry_archive_existing_file_conflict_preserves_all_destination_files(
    tmp_path: Path,
) -> None:
    destination = tmp_path / "destination"
    destination.mkdir()
    original = destination / "existing"
    original.write_bytes(b"preserve")
    content = registry_archive([("package/new", b"new"), ("package/existing", b"overwrite")])
    with pytest.raises(packages.PreparationError):
        packages.extract_package(content, destination)
    assert original.read_bytes() == b"preserve"
    assert not (destination / "new").exists()


@pytest.mark.parametrize(
    "unsafe", ["package/CON.asset", "package/a.", "package/a ", "package/a?b", "package/a\nb"]
)
def test_registry_archive_nonportable_paths_fail_before_writing(
    tmp_path: Path, unsafe: str
) -> None:
    destination = tmp_path / "destination"
    content = registry_archive([("package/valid", b"valid"), (unsafe, b"unsafe")])
    with pytest.raises(packages.PreparationError):
        packages.extract_package(content, destination)
    assert not destination.exists()


@pytest.mark.skipif(
    sys.platform == "win32", reason="Windows does not preserve POSIX executable bits"
)
def test_registry_archive_preserves_executable_mode_without_special_bits(tmp_path: Path) -> None:
    # Given an official package archive with an executable tool and special permission bits.
    content = io.BytesIO()
    with tarfile.open(fileobj=content, mode="w:gz") as archive:
        entry = tarfile.TarInfo("package/tool")
        entry.size = len(b"tool")
        entry.mode = 0o4755
        archive.addfile(entry, io.BytesIO(b"tool"))
    # When the registry package is materialized for CI.
    destination = tmp_path / "destination"
    packages.extract_package(content.getvalue(), destination)
    # Then the ordinary executable mode is preserved and special bits are stripped.
    assert stat.S_IMODE((destination / "tool").stat().st_mode) == 0o755


def test_registry_archive_accepts_nested_files_and_existing_owned_directories(
    tmp_path: Path,
) -> None:
    destination = tmp_path / "destination"
    (destination / "nested").mkdir(parents=True)
    (destination / "nested/keep").write_bytes(b"keep")
    content = io.BytesIO()
    with tarfile.open(fileobj=content, mode="w:gz") as archive:
        for name in ("package", "package/nested", "package/nested"):
            member = tarfile.TarInfo(name)
            member.type = tarfile.DIRTYPE
            archive.addfile(member)
        member = tarfile.TarInfo("package/nested/new")
        member.size = 3
        archive.addfile(member, io.BytesIO(b"new"))
    packages.extract_package(content.getvalue(), destination)
    assert (destination / "nested/keep").read_bytes() == b"keep"
    assert (destination / "nested/new").read_bytes() == b"new"


def test_incompatible_dependency_is_rejected_before_materializing_package_sources(
    environment: tuple[Path, Path, Path, Path],
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    repo, data, _, _ = environment
    metadata = data / "Resources/PackageManager/BuiltInPackages/com.unity.ext.nunit/package.json"
    value = json.loads(metadata.read_text(encoding="utf-8"))
    value["version"] = "2.0.2"
    metadata.write_text(json.dumps(value), encoding="utf-8")
    monkeypatch.setattr(
        packages,
        "copy_source",
        lambda *args: pytest.fail("materialized package sources before dependency validation"),
    )
    with pytest.raises(packages.PreparationError, match="requires com.unity.ext.nunit"):
        prepare(environment)
    assert not (repo / ".unity-ci/6000.0.69f1").exists()


def test_local_copies_keep_package_and_editor_state_private(tmp_path):
    root = tmp_path / "checkout"
    for part in ["Assets", "ProjectSettings", "Packages", "Library"]:
        folder = root / "TestProjects/UnityMCPTests" / part
        folder.mkdir(parents=True)
        (folder / "marker").write_text("source")
    (root / "MCPForUnity").mkdir()
    (root / "MCPForUnity/package.json").write_text("{}")
    for run in ("first", "second"):
        copy = tmp_path / run
        packages.prepare_local_copy(copy, root)
        project = copy / "TestProjects/UnityMCPTests"
        assert not (project / "Library").exists()
        assert (project / "ProjectSettings/marker").read_text() == "source"
        assert (project / "Packages/../../../MCPForUnity/package.json").is_file()
        (project / "Library").mkdir()
        (project / "ProjectSettings/marker").write_text(run)
    assert (root / "TestProjects/UnityMCPTests/ProjectSettings/marker").read_text() == "source"


@pytest.mark.parametrize("tree", ["MCPForUnity", "TestProjects/UnityMCPTests"])
def test_copy_rejects_output_inside_sources(tmp_path, tree):
    output = tmp_path / tree / "scratch"
    output.parent.mkdir(parents=True)
    with pytest.raises(packages.PreparationError, match="outside source trees"):
        packages.prepare_local_copy(output, tmp_path)
    assert not output.exists()


def test_staging_cannot_publish_mismatched_registry_provenance(dependency_cache, monkeypatch):
    helper, request, _ = dependency_cache
    monkeypatch.setattr(packages, "registry_pin", lambda *_: "0" * 64)
    output = request.repo / ".unity-ci/cold"
    with pytest.raises(packages.PreparationError, match="archive"):
        helper.prepare(request, output)
    assert not output.exists()
    assert not helper.destination(request).exists()

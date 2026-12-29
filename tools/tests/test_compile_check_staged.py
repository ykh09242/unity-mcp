"""Staged Editor and test assembly compilation contracts."""

import json

import os

from pathlib import Path

import shutil

import subprocess

import pytest

from .compile_check_helpers import (
    COROUTINES_ASSEMBLY,
    CompileHarness,
    OWNED_ASSEMBLIES,
    ROOT,
    SCRIPT,
    harness,
    modern_sdk,
    staged_tests,
)


def test_unity7_compiles_bundled_ui_before_all_consumers_without_template_cache(
    harness: CompileHarness, staged_tests: tuple[Path, Path]
) -> None:
    # Given the verified alpha's top-level SDK and actual declared reference manifests.
    project, framework = staged_tests
    shutil.rmtree(harness.data / "Tools/Scripting/DotNetSdk")
    modern_sdk(harness, root="DotNetSdk", version="10.0.303")
    profile = Path("tools/compile-refs/7000.0")
    for name in ("Runtime", "Editor"):
        text = (ROOT / profile / f"{name}.txt").read_text(encoding="utf-8")
        (harness.repo / profile / f"{name}.txt").write_text(text, encoding="utf-8")
        for entry in text.splitlines():
            if entry.startswith("DATA/") or entry.startswith("EXTRA/"):
                prefix, relative = entry.split("/", 1)
                target = (harness.data if prefix == "DATA" else harness.extra) / relative
                target.parent.mkdir(parents=True, exist_ok=True)
                target.touch()
    extensions = "BCLExtensions/TargetingPacks/netstandard2.1/ref"
    vendor_references = {
        "Microsoft.Bcl.AsyncInterfaces.dll",
        "System.Collections.Immutable.dll",
        "System.IO.Pipelines.dll",
        "System.Reflection.Metadata.dll",
        "System.Runtime.CompilerServices.Unsafe.dll",
        "System.Text.Encodings.Web.dll",
        "System.Text.Json.dll",
    }
    (harness.data / "Managed/StandardApi.dll").touch()
    (harness.repo / "tools/compile-refs/BCL/Runtime.txt").write_text(
        "DATA/Managed/StandardApi.dll\n", encoding="utf-8"
    )
    # When all target defines compile, uGUI must come from sources before any consumer.
    for platform in ("win", "osx"):
        (harness.output / platform).mkdir()
    result = harness.run("7000.0.0a20", "win osx linux", test_project=project, framework=framework)
    assert result.returncode == 0, result.stdout + result.stderr
    # Then every platform compiles both UI assemblies and all nine previous assemblies.
    calls = [Path(line).stem for line in harness.calls.read_text(encoding="utf-8").splitlines()]
    assert len(calls) == 45
    for platform in ("win", "osx", "linux"):
        for name in ("UnityEngine.UI", "UnityEditor.UI"):
            rsp = (harness.output / platform / f"{name}.rsp").read_text(encoding="utf-8")
            assert "/UGUI/Fixture.cs" in rsp
            assert ("-define:PACKAGE_UITOOLKIT" in rsp) == (name == "UnityEngine.UI")
            assert '/Managed/UnityEngine/UnityEngine.TypeRegistryModule.dll"' in rsp
        editor = (harness.output / platform / "MCPForUnity.Editor.rsp").read_text(encoding="utf-8")
        editor_runner = (harness.output / platform / "UnityEditor.TestRunner.rsp").read_text(
            encoding="utf-8"
        )
        engine_runner = (harness.output / platform / "UnityEngine.TestRunner.rsp").read_text(
            encoding="utf-8"
        )
        assert '/Managed/StandardApi.dll"' in editor_runner
        assert '/Managed/StandardApi.dll"' in editor
        runner_references = [
            line.rsplit("/", 1)[-1].rstrip('"')
            for line in editor_runner.splitlines()
            if f"/{extensions}/" in line
        ]
        assert sorted(runner_references) == sorted(vendor_references)
        assert "/ref/net10.0/" not in editor_runner
        assert extensions not in editor and extensions not in engine_runner
        assert "-define:UNITY_MODULE_IMGUI" in engine_runner
        assert "-define:UNITY_MODULE_IMGUI" not in editor_runner
        assert f'/{platform}/UnityEditor.UI.dll"' in editor
        assert f'/{platform}/UnityEngine.UI.dll"' in editor
        assert "Unity.Scripting.dll" in editor
        assert "UnityEngine.EntitiesModule.dll" in editor
        assert '/Managed/UnityEngine/System.CodeDom.dll"' in editor
    assert not (harness.data / "Resources/PackageManager/ProjectTemplates/libcache").exists()


@pytest.mark.parametrize(
    "version,has_projects",
    [
        ("6000.7.0b2", False),
        ("7000.0.0a20", False),
        ("7000.0.0a22", False),
        ("7000.0.0a23", True),
        ("7000.0.0b2", True),
        ("7000.0.1f1", True),
    ],
)
def test_compilation_project_api_matches_editor_asmdef(
    harness: CompileHarness, version: str, has_projects: bool
) -> None:
    result = harness.run(version)
    assert result.returncode == 0, result.stdout + result.stderr
    for assembly in ("MCPForUnity.Editor", "MCPForUnity.Runtime"):
        flags = (harness.output / f"linux/{assembly}.rsp").read_text(encoding="utf-8").splitlines()
        assert flags.count("-define:MCP_FOR_UNITY_COMPILATION_PROJECTS") == int(
            has_projects and assembly == "MCPForUnity.Editor"
        )


@pytest.mark.parametrize("version", ["6000.7.0b2", "7000.0.0a7"])
def test_coreclr_netstandard_editor_contract_does_not_change_older_versions(
    harness: CompileHarness, version: str
) -> None:
    # Given distinct framework and standard reference APIs and the shared legacy defines.
    legacy = {"ENABLE_MONO", "PLATFORM_SUPPORTS_MONO", "NET_4_6", "NET_UNITY_4_8"}
    (harness.repo / "tools/compile-defines.txt").write_text("\n".join(sorted(legacy)) + "\n")
    for assembly, reference in (("Editor", "FrameworkApi"), ("Runtime", "StandardApi")):
        (harness.data / "Managed" / f"{reference}.dll").touch()
        (harness.repo / "tools/compile-refs/BCL" / f"{assembly}.txt").write_text(
            f"DATA/Managed/{reference}.dll\n"
        )
    # When compiling either Editor generation, select the matching API and backend contract.
    result = harness.run(version)
    assert result.returncode == 0, result.stdout + result.stderr
    editor = (harness.output / "linux/MCPForUnity.Editor.rsp").read_text(encoding="utf-8")
    flags = {
        line.removeprefix("-define:") for line in editor.splitlines() if line.startswith("-define:")
    }
    # Then Unity 7 uses Standard 2.1/CoreCLR and Unity 6 retains its prior framework/Mono setup.
    if version.startswith("7000."):
        assert '/Managed/StandardApi.dll"' in editor
        assert "FrameworkApi.dll" not in editor
        assert not flags & legacy
        assert {
            "ENABLE_CORECLR",
            "NET_STANDARD_2_1",
            "NET_STANDARD",
            "NETSTANDARD2_1",
            "NETSTANDARD",
        } <= flags
    else:
        assert '/Managed/FrameworkApi.dll"' in editor
        assert "StandardApi.dll" not in editor
        assert legacy <= flags
        assert "ENABLE_CORECLR" not in flags


@pytest.mark.parametrize("version", ["6000.0.84f1", "6000.0.85f1", "6000.7.0b3", "7000.0.0a7"])
def test_warning_policy_keeps_owned_warnings_fatal_and_vendor_exceptions_scoped(
    harness: CompileHarness, staged_tests: tuple[Path, Path], version: str
) -> None:
    # Given repository assemblies and vendor packages on current and adjacent Editor versions.
    project, framework = staged_tests
    result = harness.run(version, test_project=project, framework=framework)
    assert result.returncode == 0, result.stdout + result.stderr
    calls = [Path(line) for line in harness.calls.read_text(encoding="utf-8").splitlines()]
    assert set(OWNED_ASSEMBLIES) <= {path.stem for path in calls}
    # Then every owned assembly rejects warnings without inheriting vendor suppressions.
    for response in calls:
        lines = response.read_text(encoding="utf-8").splitlines()
        assert ("-warnaserror+" in lines) == (response.stem in OWNED_ASSEMBLIES)
        suppressed = {
            code
            for line in lines
            if line.startswith("-nowarn:")
            for code in line.removeprefix("-nowarn:").split(",")
        }
        expected = {"CS1701", "CS1702"}
        if response.stem == "MCPForUnityTests.PlayMode":
            expected.add("CS0649")
        if response.stem == "UnityEditor.TestRunner":
            expected |= {"CS0169", "CS0649"}
            if version == "6000.0.84f1":
                expected.add("CS0618")
        assert suppressed == expected, response.stem


def test_explicit_staged_project_compiles_fixture_and_editmode_all_platforms(
    harness: CompileHarness,
    staged_tests: tuple[Path, Path],
) -> None:
    project, framework = staged_tests
    for platform in ("win", "osx"):
        (harness.output / platform).mkdir()
    result = harness.run("6000.7.0b2", "win osx linux", test_project=project, framework=framework)
    assert result.returncode == 0, result.stdout + result.stderr
    assert len(harness.calls.read_text(encoding="utf-8").splitlines()) == 39
    for platform in ("win", "osx", "linux"):
        rsp = (harness.output / platform / "MCPForUnityTests.EditMode.rsp").read_text(
            encoding="utf-8"
        )
        assert "/Assets/Tests/EditMode/Fixture.cs" in rsp
        for name in (
            "MCPForUnity.Runtime",
            "MCPForUnity.Editor",
            "TestAsmdef",
            "UnityEngine.TestRunner",
            "UnityEditor.TestRunner",
            COROUTINES_ASSEMBLY,
        ):
            assert f'/{name}.dll"' in rsp


@pytest.mark.parametrize("missing", ["package", "Editor", "asmdef", "sources"])
def test_required_editor_coroutines_sources_fail_before_compiler(
    harness: CompileHarness, missing: str
) -> None:
    if missing == "package":
        shutil.rmtree(harness.coroutines)
    elif missing == "Editor":
        shutil.rmtree(harness.coroutines / "Editor")
    elif missing == "asmdef":
        (harness.coroutines / f"Editor/{COROUTINES_ASSEMBLY}.asmdef").unlink()
    else:
        (harness.coroutines / "Editor/Fixture.cs").unlink()
    result = harness.run("2021.3.45f2")
    assert result.returncode == 2
    assert not harness.calls.exists()


def test_editor_coroutines_source_environment_is_required(harness: CompileHarness) -> None:
    env = dict(
        os.environ,
        UNITY_DATA=harness.data.as_posix(),
        REPO=harness.repo.as_posix(),
        EDITOR_COROUTINES_SOURCE="",
        OUT=harness.output.as_posix(),
    )
    result = subprocess.run(
        [harness.bash, SCRIPT.as_posix()], env=env, capture_output=True, text=True
    )
    assert result.returncode == 2
    assert "EDITOR_COROUTINES_SOURCE must be set" in result.stderr
    assert not harness.calls.exists()


def test_editor_coroutines_compiles_only_editor_sources_and_is_referenced(
    harness: CompileHarness,
) -> None:
    result = harness.run("2021.3.45f2", "win osx linux")
    assert result.returncode == 0, result.stdout + result.stderr
    for platform in ("win", "osx", "linux"):
        rsp = (harness.output / platform / f"{COROUTINES_ASSEMBLY}.rsp").read_text(encoding="utf-8")
        assert "/Editor/Fixture.cs" in rsp
        assert "/Tests/" not in rsp
        editor = (harness.output / platform / "MCPForUnity.Editor.rsp").read_text(encoding="utf-8")
        assert f'/{COROUTINES_ASSEMBLY}.dll"' in editor


def test_missing_editor_coroutines_output_blocks_editor_and_tests(
    harness: CompileHarness,
    staged_tests: tuple[Path, Path],
) -> None:
    project, framework = staged_tests
    compiler = harness.data / "Tools/Scripting/DotNetSdk/dotnet"
    compiler.write_text(
        compiler.read_text(encoding="utf-8").replace(
            ': > "$output"',
            f'case "$output" in *{COROUTINES_ASSEMBLY}.dll) ;; *) : > "$output" ;; esac',
        ),
        encoding="utf-8",
    )
    result = harness.run("6000.7.0b2", test_project=project, framework=framework)
    assert result.returncode != 0
    assert f"{COROUTINES_ASSEMBLY} failed to compile" in result.stdout
    calls = [Path(line).stem for line in harness.calls.read_text(encoding="utf-8").splitlines()]
    assert "MCPForUnity.Editor" not in calls
    assert "MCPForUnityTests.EditMode" not in calls


@pytest.mark.parametrize("missing", ["Assets/Scripts/TestAsmdef", "Assets/Tests/EditMode"])
def test_explicit_staged_project_missing_sources_fails_closed(
    harness: CompileHarness,
    staged_tests: tuple[Path, Path],
    missing: str,
) -> None:
    project, framework = staged_tests
    (project / missing / "Fixture.cs").unlink()
    result = harness.run("6000.7.0a6", test_project=project, framework=framework)
    assert result.returncode != 0
    assert "source" in result.stderr.lower()
    assert not harness.calls.exists()


def test_staged_project_missing_assembly_definition_fails_before_compiler(
    harness: CompileHarness,
    staged_tests: tuple[Path, Path],
) -> None:
    project, framework = staged_tests
    (project / "Assets/Tests/EditMode/MCPForUnityTests.Editor.asmdef").unlink()
    result = harness.run("6000.7.0a6", test_project=project, framework=framework)
    assert result.returncode != 0
    assert "assembly definition not found" in result.stderr
    assert not harness.calls.exists()


@pytest.mark.parametrize("location", ["Assets/Tests/EditMode/Nested", "Assets/Scripts/Other"])
def test_unknown_nested_test_assembly_fails_inventory_before_compiler(
    harness: CompileHarness, staged_tests: tuple[Path, Path], location: str
) -> None:
    project, framework = staged_tests
    unknown = project / location / "New.asmdef"
    unknown.parent.mkdir(parents=True)
    unknown.write_text('{"name":"New"}', encoding="utf-8")
    result = harness.run("6000.7.0a6", test_project=project, framework=framework)
    assert result.returncode != 0
    assert "unclassified test assembly definition" in result.stderr
    assert not harness.calls.exists()


@pytest.mark.parametrize("version", ["2021.3.45f2", "6000.0.84f1", "7000.0.0a7"])
def test_optional_addressables_fixture_is_classified_without_entering_parent_assembly(
    harness: CompileHarness, staged_tests: tuple[Path, Path], version: str
) -> None:
    project, framework = staged_tests
    relative = Path("Assets/Tests/EditMode/Tools/AddressablesFixtures")
    directory = project / relative
    directory.mkdir(parents=True)
    source = ROOT / "TestProjects/UnityMCPTests" / relative
    shutil.copy2(
        source / "MCPForUnity.Addressables.Fixtures.asmdef",
        directory / "MCPForUnity.Addressables.Fixtures.asmdef",
    )
    (directory / "CustomAddressablesReferenceFixture.cs").write_text(
        "#error Optional Addressables sources must not enter the parent assembly\n",
        encoding="utf-8",
    )
    result = harness.run(version, test_project=project, framework=framework)
    assert result.returncode == 0, result.stdout + result.stderr
    responses = [Path(line) for line in harness.calls.read_text(encoding="utf-8").splitlines()]
    assert "MCPForUnityTests.EditMode" in {path.stem for path in responses}
    assert "MCPForUnity.Addressables.Fixtures" not in {path.stem for path in responses}
    for response in responses:
        text = response.read_text(encoding="utf-8")
        assert "AddressablesFixtures/" not in text
        assert "Unity.Addressables.dll" not in text
        assert "MCP_ADDRESSABLES_FIXTURE" not in text


def test_fixture_assembly_inventory_matches_declared_graph() -> None:
    root = ROOT / "TestProjects/UnityMCPTests/Assets/Scripts"
    expected = {
        "TestAsmdef/TestAsmdef.asmdef": ("TestAsmdef", set(), set()),
        "ScenarioPlayerFixture/MCPForUnity.ScenarioPlayerFixture.asmdef": (
            "MCPForUnity.ScenarioPlayerFixture",
            {"MCPForUnity.Runtime", "UnityEngine.UI"},
            {"MCP_INPUT_UGUI"},
        ),
        "ScenarioPlayerFixture/Editor/MCPForUnity.ScenarioPlayerFixture.Editor.asmdef": (
            "MCPForUnity.ScenarioPlayerFixture.Editor",
            {
                "MCPForUnity.ScenarioPlayerFixture",
                "MCPForUnity.Runtime",
                "MCPForUnity.Editor",
                "UnityEngine.UI",
            },
            {"MCP_INPUT_UGUI"},
        ),
    }
    assert {path.relative_to(root).as_posix() for path in root.rglob("*.asmdef")} == set(expected)
    for relative, (name, references, constraints) in expected.items():
        definition = json.loads((root / relative).read_text(encoding="utf-8"))
        assert definition["name"] == name
        assert set(definition.get("references", [])) == references
        assert set(definition.get("defineConstraints", [])) == constraints


def test_test_assembly_inventory_matches_declared_graph() -> None:
    root = ROOT / "TestProjects/UnityMCPTests/Assets/Tests"
    expected = {
        "EditMode/MCPForUnityTests.Editor.asmdef": (
            "MCPForUnityTests.EditMode",
            {
                "MCPForUnity.Editor",
                "MCPForUnity.Runtime",
                "TestAsmdef",
                "UnityEngine.TestRunner",
                "UnityEditor.TestRunner",
                "Unity.EditorCoroutines.Editor",
            },
            {"UNITY_INCLUDE_TESTS"},
        ),
        "PlayMode/MCPForUnityTests.PlayMode.asmdef": (
            "MCPForUnityTests.PlayMode",
            {"UnityEngine.TestRunner", "UnityEditor.TestRunner", "MCPForUnity.Runtime"},
            {"UNITY_INCLUDE_TESTS"},
        ),
        "UI16CaretRuntime/MCPForUnityTests.UI16CaretRuntime.asmdef": (
            "MCPForUnityTests.UI16CaretRuntime",
            set(),
            set(),
        ),
        "EditMode/Tools/AddressablesFixtures/MCPForUnity.Addressables.Fixtures.asmdef": (
            "MCPForUnity.Addressables.Fixtures",
            {"Unity.Addressables"},
            {"UNITY_INCLUDE_TESTS", "MCP_ADDRESSABLES_FIXTURE"},
        ),
        "EditMode/Tools/PlayScenarios/Integration/Runtime/MCPForUnity.PlayScenarios.Integration.Runtime.asmdef": (
            "MCPForUnity.PlayScenarios.Integration.Runtime",
            {"UnityEngine.UI", "MCPForUnity.Runtime"},
            {"UNITY_INCLUDE_TESTS", "MCP_INPUT_UGUI"},
        ),
        "EditMode/Tools/PlayScenarios/Integration/Editor/MCPForUnity.PlayScenarios.Integration.Tests.asmdef": (
            "MCPForUnity.PlayScenarios.Integration.Tests",
            {
                "MCPForUnity.Editor",
                "MCPForUnity.Runtime",
                "MCPForUnity.PlayScenarios.Integration.Runtime",
                "UnityEngine.UI",
                "UnityEngine.TestRunner",
                "UnityEditor.TestRunner",
            },
            {"UNITY_INCLUDE_TESTS", "MCP_INPUT_UGUI"},
        ),
        "EditMode/Tools/Input/UGUI/MCPForUnity.Input.UGUI.Tests.asmdef": (
            "MCPForUnity.Input.UGUI.Tests",
            {
                "MCPForUnity.Editor",
                "MCPForUnity.Runtime",
                "MCPForUnity.Input.UGUI.Editor",
                "MCPForUnity.Input.UGUI.Runtime",
                "UnityEngine.UI",
                "UnityEngine.TestRunner",
                "UnityEditor.TestRunner",
            },
            {"UNITY_INCLUDE_TESTS", "MCP_INPUT_UGUI"},
        ),
        "EditMode/Tools/Input/InputSystem/MCPForUnity.Input.InputSystem.Tests.asmdef": (
            "MCPForUnity.Input.InputSystem.Tests",
            {
                "MCPForUnity.Editor",
                "MCPForUnity.Runtime",
                "MCPForUnity.Input.InputSystem.Editor",
                "MCPForUnity.Input.InputSystem.Runtime",
                "MCPForUnity.Input.UGUI.Runtime",
                "Unity.InputSystem",
                "Unity.InputSystem.TestFramework",
                "UnityEngine.UI",
                "UnityEngine.TestRunner",
                "UnityEditor.TestRunner",
            },
            {"UNITY_INCLUDE_TESTS", "MCP_INPUT_SYSTEM"},
        ),
    }
    assert {path.relative_to(root).as_posix() for path in root.rglob("*.asmdef")} == set(expected)
    for relative, (name, references, constraints) in expected.items():
        definition = json.loads((root / relative).read_text(encoding="utf-8"))
        assert definition["name"] == name
        assert set(definition.get("references", [])) == references
        assert set(definition.get("defineConstraints", [])) == constraints

    addressables = json.loads(
        (
            root / "EditMode/Tools/AddressablesFixtures/MCPForUnity.Addressables.Fixtures.asmdef"
        ).read_text(encoding="utf-8")
    )
    assert addressables["versionDefines"] == [
        {
            "name": "com.unity.addressables",
            "expression": "",
            "define": "MCP_ADDRESSABLES_FIXTURE",
        }
    ]
    assert addressables["includePlatforms"] == [], (
        "The guarded MonoBehaviour fixture must be runtime-attachable."
    )


def test_missing_owned_assembly_does_not_report_editmode_success(
    harness: CompileHarness,
    staged_tests: tuple[Path, Path],
) -> None:
    project, framework = staged_tests
    compiler = harness.data / "Tools/Scripting/DotNetSdk/dotnet"
    compiler.write_text(
        compiler.read_text(encoding="utf-8").replace(
            ': > "$output"', 'case "$output" in *TestAsmdef.dll) ;; *) : > "$output" ;; esac'
        ),
        encoding="utf-8",
    )
    result = harness.run("6000.7.0b2", test_project=project, framework=framework)
    assert result.returncode != 0
    assert "TestAsmdef failed to compile" in result.stdout
    assert "MCPForUnityTests.EditMode" not in harness.calls.read_text(encoding="utf-8")


def test_missing_cecil_reports_bounded_candidates_without_selecting_them(
    harness: CompileHarness,
    staged_tests: tuple[Path, Path],
) -> None:
    project, framework = staged_tests
    (harness.data / "Tools/Compilation/ApiUpdater/Mono.Cecil.Mdb.dll").unlink()
    candidate = harness.data / "Tools/ScriptUpdater/Mono.Cecil.Mdb.dll"
    candidate.parent.mkdir(parents=True)
    candidate.touch()
    (harness.data / "Managed/Unity.Cecil.dll").touch()
    result = harness.run("6000.0.84f1", test_project=project, framework=framework)
    assert result.returncode != 0
    assert "available Cecil reference candidates" in result.stderr
    assert "Tools/ScriptUpdater/Mono.Cecil.Mdb.dll" in result.stderr
    assert "Managed/Unity.Cecil.dll" in result.stderr
    assert len(harness.calls.read_text(encoding="utf-8").splitlines()) == 1


@pytest.mark.parametrize(
    "version",
    ["2021.3.45f2", "2022.3.76f1", "6000.3.25f1", "6000.6.4f1", "6000.7.0b2", "6000.7.0a6"],
)
def test_managed_cecil_uses_complete_editor_managed_fork_group(
    harness: CompileHarness,
    staged_tests: tuple[Path, Path],
    version: str,
) -> None:
    project, framework = staged_tests
    result = harness.run(version, test_project=project, framework=framework)
    assert result.returncode == 0, result.stdout + result.stderr
    rsp = (harness.output / "linux/UnityEditor.TestRunner.rsp").read_text(encoding="utf-8")
    for suffix in ("", ".Pdb", ".Mdb", ".Rocks"):
        assert f'/Managed/Unity.Cecil{suffix}.dll"' in rsp
    assert "/Tools/Compilation/ApiUpdater/Mono.Cecil" not in rsp


@pytest.mark.parametrize("suffix", ["", ".Pdb", ".Mdb", ".Rocks"])
@pytest.mark.parametrize(
    "version",
    ["2021.3.45f2", "2022.3.76f1", "6000.3.25f1", "6000.6.4f1", "6000.7.0b2", "6000.7.0a6"],
)
def test_managed_missing_cecil_component_cannot_fall_back_to_tools_group(
    harness: CompileHarness,
    staged_tests: tuple[Path, Path],
    suffix: str,
    version: str,
) -> None:
    project, framework = staged_tests
    (harness.data / f"Managed/Unity.Cecil{suffix}.dll").unlink()
    result = harness.run(version, test_project=project, framework=framework)
    assert result.returncode != 0
    assert f"Managed/Unity.Cecil{suffix}.dll" in result.stderr
    assert len(harness.calls.read_text(encoding="utf-8").splitlines()) == 1


def test_staged_assembly_contract_matches_owned_asmdefs() -> None:
    project = ROOT / "TestProjects/UnityMCPTests"
    fixture = json.loads(
        (project / "Assets/Scripts/TestAsmdef/TestAsmdef.asmdef").read_text(encoding="utf-8")
    )
    tests = json.loads(
        (project / "Assets/Tests/EditMode/MCPForUnityTests.Editor.asmdef").read_text(
            encoding="utf-8"
        )
    )
    assert fixture["name"] == "TestAsmdef"
    assert fixture["references"] == fixture["defineConstraints"] == fixture["versionDefines"] == []
    assert fixture["includePlatforms"] == fixture["excludePlatforms"] == []
    assert not fixture["overrideReferences"]
    assert not fixture["noEngineReferences"]
    assert tests["name"] == "MCPForUnityTests.EditMode"
    assert set(tests["references"]) == {
        "MCPForUnity.Editor",
        "MCPForUnity.Runtime",
        "TestAsmdef",
        "UnityEngine.TestRunner",
        "UnityEditor.TestRunner",
        COROUTINES_ASSEMBLY,
    }
    editor = json.loads(
        (ROOT / "MCPForUnity/Editor/MCPForUnity.Editor.asmdef").read_text(encoding="utf-8")
    )
    assert COROUTINES_ASSEMBLY in editor["references"]
    assert tests["defineConstraints"] == ["UNITY_INCLUDE_TESTS"]
    ai_module = {
        "name": "com.unity.modules.ai",
        "expression": "",
        "define": "MCP_FOR_UNITY_AI_MODULE",
    }
    terrain_module = {
        "name": "com.unity.modules.terrain",
        "expression": "",
        "define": "MCP_FOR_UNITY_TERRAIN",
    }
    assert tests["versionDefines"] == [ai_module]
    assert editor["versionDefines"] == [
        {
            "name": "Unity",
            "expression": "7000.0.0a23",
            "define": "MCP_FOR_UNITY_COMPILATION_PROJECTS",
        },
        {"name": "com.unity.visualeffectgraph", "expression": "", "define": "UNITY_VFX_GRAPH"},
        ai_module,
        terrain_module,
        {
            "name": "com.unity.modules.physics",
            "expression": "",
            "define": "MCP_FOR_UNITY_PHYSICS",
        },
        {
            "name": "com.unity.modules.physics2d",
            "expression": "",
            "define": "MCP_FOR_UNITY_PHYSICS2D",
        },
        {
            "name": "com.unity.modules.screencapture",
            "expression": "",
            "define": "MCP_FOR_UNITY_SCREEN_CAPTURE",
        },
    ]
    assert tests["includePlatforms"] == ["Editor"]
    assert tests["overrideReferences"]
    assert set(tests["precompiledReferences"]) == {"nunit.framework.dll", "Newtonsoft.Json.dll"}
    assert {"UNITY_INCLUDE_TESTS", ai_module["define"], terrain_module["define"]} <= set(
        (ROOT / "tools/compile-defines.txt").read_text(encoding="utf-8").splitlines()
    )


@pytest.mark.parametrize("version", ["2021.3.45f2", "6000.0.69f1", "7000.0.0a7"])
def test_owned_module_version_defines_reach_staged_editor_and_test_compilation(
    harness: CompileHarness, staged_tests: tuple[Path, Path], version: str
) -> None:
    # Given the real owned assembly metadata and captured shared compilation defines.
    project, framework = staged_tests
    definitions = {
        "MCPForUnity.Editor": Path("MCPForUnity/Editor/MCPForUnity.Editor.asmdef"),
        "MCPForUnityTests.EditMode": Path(
            "TestProjects/UnityMCPTests/Assets/Tests/EditMode/MCPForUnityTests.Editor.asmdef"
        ),
    }
    expected_module_defines = {
        "MCPForUnity.Editor": {
            "MCP_FOR_UNITY_AI_MODULE",
            "MCP_FOR_UNITY_TERRAIN",
            "MCP_FOR_UNITY_PHYSICS",
            "MCP_FOR_UNITY_PHYSICS2D",
            "MCP_FOR_UNITY_SCREEN_CAPTURE",
        },
        "MCPForUnityTests.EditMode": {"MCP_FOR_UNITY_AI_MODULE"},
    }
    for name, relative in definitions.items():
        destination = (
            harness.repo / relative
            if name == "MCPForUnity.Editor"
            else project / "Assets/Tests/EditMode/MCPForUnityTests.Editor.asmdef"
        )
        shutil.copy2(ROOT / relative, destination)
    shutil.copy2(ROOT / "tools/compile-defines.txt", harness.repo / "tools/compile-defines.txt")
    # When the actual shell harness produces each platform's compiler response files.
    result = harness.run(version, "win osx linux", test_project=project, framework=framework)
    # Then both owned consumers receive their declared module symbol, not just test activation.
    assert result.returncode == 0, result.stdout + result.stderr
    for name, relative in definitions.items():
        definition = json.loads((ROOT / relative).read_text(encoding="utf-8"))
        module_defines = {
            row["define"]
            for row in definition["versionDefines"]
            if row["name"].startswith("com.unity.modules.")
        }
        assert module_defines == expected_module_defines[name]
        for platform in ("win", "osx", "linux"):
            response = (harness.output / platform / f"{name}.rsp").read_text(encoding="utf-8")
            lines = response.splitlines()
            for symbol in module_defines:
                assert lines.count(f"-define:{symbol}") == 1, (name, platform, symbol)
            assert "-define:UNITY_INCLUDE_TESTS" in lines
            assert "-warnaserror+" in lines

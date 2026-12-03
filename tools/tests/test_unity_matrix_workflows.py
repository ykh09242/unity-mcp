"""All Unity CI channels share validated versions, images and package profiles."""

from fnmatch import fnmatchcase
import json
import os
from pathlib import Path
import re
import shlex
import shutil
import subprocess
import sys
import tarfile
import xml.etree.ElementTree as ET

import pytest
import yaml


ROOT = Path(__file__).resolve().parents[2]
OPTIONAL_SUITES = json.loads(
    (ROOT / "tools/unity-optional-tests.json").read_text(encoding="utf-8")
)["suites"]


def workflow(name):
    config = yaml.safe_load((ROOT / ".github" / "workflows" / name).read_text(encoding="utf-8"))
    for job in config["jobs"].values():
        for step in job.get("steps", []):
            if "name" in step:
                step["name"] = step["name"].split(" [", 1)[0]
    return config


@pytest.mark.parametrize("name", ["compile-check.yml", "unity-tests.yml"])
@pytest.mark.parametrize(
    "first,second,same_group",
    [
        (
            {"head_ref": "fix", "ref": "refs/pull/101/merge", "event.pull_request.number": 101},
            {"head_ref": "fix", "ref": "refs/pull/102/merge", "event.pull_request.number": 102},
            False,
        ),
        (
            {
                "head_ref": "fix",
                "ref": "refs/pull/101/merge",
                "event.pull_request.number": 101,
                "sha": "old-commit",
            },
            {
                "head_ref": "fix",
                "ref": "refs/pull/101/merge",
                "event.pull_request.number": 101,
                "sha": "new-commit",
            },
            True,
        ),
        (
            {"head_ref": "", "ref": "refs/heads/beta", "event.pull_request.number": None},
            {"head_ref": "", "ref": "refs/heads/main", "event.pull_request.number": None},
            False,
        ),
    ],
    ids=["fork-prs-sharing-branch", "new-commit-on-same-pr", "distinct-push-refs"],
)
def test_unity_concurrency_isolates_prs_and_coalesces_updates(name, first, second, same_group):
    concurrency = workflow(name)["concurrency"]

    def group(context):
        # Evaluate the workflow's simple GitHub-context fallback expression against events.
        def fallback(match):
            for operand in match[1].split("||"):
                value = context.get(operand.strip().removeprefix("github."))
                if value:
                    return str(value)
            return ""

        return re.sub(r"\$\{\{\s*(.*?)\s*\}\}", fallback, concurrency["group"])

    assert (group(first) == group(second)) is same_group
    assert concurrency["cancel-in-progress"] is True


@pytest.mark.parametrize(
    "name,job_name,command_text",
    [
        ("compile-check.yml", "compile", "python3 tools/compile_matrix.py"),
        ("unity-tests.yml", "testAllModes", "python3 tools/unity_ci.py matrix"),
    ],
)
def test_every_unity_job_uses_the_full_validated_manifest(name, job_name, command_text):
    jobs = workflow(name)["jobs"]
    matrix = jobs["matrix"]
    command = next(step["run"] for step in matrix["steps"] if step.get("id") == "set")
    assert command_text in command
    assert "defaultVersion" not in command
    assert "FULL_MATRIX_LABEL" not in command
    assert matrix["outputs"]["versions"] == "${{ steps.set.outputs.versions }}"
    job = jobs[job_name]
    assert "matrix" in job["needs"]
    assert job["strategy"]["matrix"]["unity"] == "${{ fromJson(needs.matrix.outputs.versions) }}"
    assert job["strategy"]["fail-fast"] is False
    assert job.get("continue-on-error", False) is False
    assert "${{ matrix.unity.version }}" in job["name"]
    assert "${{ matrix.unity.channel }}" in job["name"]


def test_compile_order_helper_keeps_bounded_concurrency_and_complete_targets():
    config = workflow("compile-check.yml")
    jobs = config["jobs"]
    checkout = next(step for step in jobs["matrix"]["steps"] if "uses" in step)
    assert set(checkout["with"]["sparse-checkout"].splitlines()) == {
        "tools/unity-versions.json",
        "tools/unity_ci.py",
        "tools/compile_matrix.py",
        "tools/ci_scope.py",
        "tools/optional-module-paths.txt",
    }
    triggers = config.get("on", config.get(True))
    parallel = triggers["workflow_dispatch"]["inputs"]["max_parallel"]
    assert parallel["type"] == "choice"
    assert parallel["options"] == ["2", "3"]
    # Both reviewed defaults bound arbitrary dispatch input and preserve the push default.
    assert (parallel["default"], jobs["compile"]["strategy"]["max-parallel"]) in {
        ("2", "${{ inputs.max_parallel == '3' && 3 || 2 }}"),
        ("3", "${{ inputs.max_parallel == '2' && 2 || 3 }}"),
    }
    assert "win/osx/linux" in jobs["compile"]["name"]


def test_qualification_calls_the_full_compile_matrix_without_push_path_dependencies():
    qualification = workflow("release-qualification.yml")
    caller = qualification["jobs"]["compile"]
    assert caller["uses"] == "./.github/workflows/compile-check.yml"
    assert caller["with"] == {"ref": "${{ github.sha }}"}
    assert caller["if"] == (
        "github.ref == 'refs/heads/beta' && "
        "(vars.UNITY_RUN_LICENSED_TESTS == 'true' || github.event_name == 'workflow_dispatch')"
    )
    assert "needs" not in caller and "secrets" not in caller

    config = workflow("compile-check.yml")
    trigger = config.get("on", config.get(True))["workflow_call"]
    assert trigger["inputs"]["ref"]["required"] and "secrets" not in trigger
    assert trigger["outputs"]["checked_sha"]["value"] == "${{ jobs.compile.outputs.checked_sha }}"
    jobs = config["jobs"]
    assert jobs["compile"]["outputs"]["checked_sha"] == (
        "${{ steps.main.outcome == 'success' && steps.candidate.outputs.checked_sha || '' }}"
    )
    assert caller["permissions"] == jobs["performance_report"]["permissions"]
    assert "${{ github.workflow }}" in config["concurrency"]["group"]
    steps = {step.get("id"): step for step in jobs["compile"]["steps"]}
    assert steps["candidate"]["name"] == "Record checked candidate"
    assert "tools/compile-check.sh" in steps["main"]["run"]
    assert "if" not in steps["main"] and not steps["main"].get("continue-on-error")


def test_only_an_independent_licensed_push_can_delegate_compilation():
    jobs = workflow("compile-check.yml")["jobs"]
    scope = next(step for step in jobs["matrix"]["steps"] if step.get("id") == "scope")
    assert scope["if"] == (
        "github.event_name == 'push' && vars.UNITY_RUN_LICENSED_TESTS == 'true' && !inputs.ref"
    )
    checkout = next(step for step in jobs["matrix"]["steps"] if "uses" in step)
    # A multi-commit push's before SHA can lie beyond HEAD's first parent.
    assert checkout["with"]["fetch-depth"] == "${{ " + scope["if"] + " && '0' || '2' }}"
    assert scope["run"] == "python3 tools/ci_scope.py select"
    assert (
        jobs["matrix"]["outputs"]["delegated"]
        == "${{ steps.scope.outputs.qualification_selected }}"
    )
    assert jobs["compile"]["if"] == "needs.matrix.outputs.delegated != 'true'"
    assert "needs.compile.result != 'skipped'" in jobs["performance_report"]["if"]


@pytest.mark.parametrize(
    "event,path,expected",
    [
        ("pull_request", "MCPForUnity/Runtime/Helpers/OptionalUnityModules.cs", True),
        ("pull_request", "MCPForUnity/Editor/Tools/Physics/NewPhysicsAdapter.cs", True),
        ("pull_request", "MCPForUnity/Editor/MCPForUnity.Editor.asmdef", True),
        ("pull_request", "tools/compile-optional-modules.sh", True),
        ("pull_request", "MCPForUnity/Editor/Tools/ManageScript.cs", True),
        ("pull_request", "MCPForUnity/Editor/Tools/NewOptionalConsumer.cs", True),
        ("pull_request", "MCPForUnity/Runtime/NewRuntimeConsumer.cs", True),
        ("pull_request", "MCPForUnity/Editor/Tools/NewOptionalConsumer.cs.meta", False),
        ("pull_request", "docs/feature-readiness.md", False),
        ("pull_request", "MCPForUnity/Editor/Tools/검증.cs", True),
        ("pull_request", "MCPForUnity/Runtime/Physics Check.cs", True),
        ("pull_request", "docs/검증.md", False),
        ("push", "docs/feature-readiness.md", True),
    ],
)
def test_optional_module_ci_selection_follows_boundary_paths(tmp_path, event, path, expected):
    bash = bash_command()
    jobs = workflow("compile-check.yml")["jobs"]
    selection = next(step for step in jobs["matrix"]["steps"] if step.get("id") == "optional")

    def git(*args):
        subprocess.run(
            ["git", "-c", "user.name=CI", "-c", "user.email=ci@example.invalid", *args],
            cwd=tmp_path,
            check=True,
            capture_output=True,
        )

    git("init", "--quiet")
    git("config", "core.quotePath", "true")
    boundaries = Path("tools/optional-module-paths.txt")
    (tmp_path / boundaries).parent.mkdir()
    (tmp_path / boundaries).write_text(
        (ROOT / boundaries).read_text(encoding="utf-8"), encoding="utf-8", newline="\n"
    )
    git("add", "--", boundaries.as_posix())
    git("commit", "--quiet", "-m", "baseline")
    changed = tmp_path / path
    changed.parent.mkdir(parents=True, exist_ok=True)
    changed.write_text("fixture", encoding="utf-8")
    git("add", "--", path)
    git("commit", "--quiet", "-m", "candidate")
    output = tmp_path / "selected.txt"
    result = subprocess.run(
        [*bash, selection["run"]],
        cwd=tmp_path,
        env={
            **os.environ,
            "EVENT_NAME": event,
            "RUNNER_TEMP": tmp_path.as_posix(),
            "GITHUB_OUTPUT": output.as_posix(),
        },
        capture_output=True,
        text=True,
        check=False,
    )
    assert result.returncode == 0, result.stdout + result.stderr
    assert output.read_text(encoding="utf-8").strip() == "enabled=" + str(expected).lower()
    optional = next(
        step
        for step in jobs["compile"]["steps"]
        if step.get("name") == "Compile optional module boundaries"
    )
    assert "needs.matrix.outputs.optional_modules == 'true'" in optional["if"]
    assert "'2021.3.'" in optional["if"] and "'6000.6.'" in optional["if"]
    assert "-e PLATFORMS=linux" in optional["run"]


def test_licensed_tests_prepare_the_selected_immutable_editor_image():
    job = workflow("unity-tests.yml")["jobs"]["testAllModes"]
    preparation = next(step for step in job["steps"] if step.get("id") == "editor")
    assert preparation["env"]["UNITY_VERSION"] == "${{ matrix.unity.version }}"
    assert (
        'python3 tools/unity_ci.py prepare "$UNITY_VERSION" --purpose tests' in preparation["run"]
    )
    runners = [
        step
        for step in job["steps"]
        if step.get("uses", "").startswith("game-ci/unity-test-runner@")
    ]
    assert len(runners) == 2
    for runner in runners:
        assert runner["with"]["customImage"] == "${{ steps.editor.outputs.image }}"
        assert runner["with"]["unityVersion"] == "${{ matrix.unity.version }}"


def test_compilation_restores_exact_sdk_cache_and_validates_it_on_every_run():
    config = workflow("compile-check.yml")
    assert config["permissions"] == {"contents": "read"}
    job = config["jobs"]["compile"]
    assert "permissions" not in job
    steps = job["steps"]
    identity = next(step for step in steps if step.get("id") == "sdk_identity")
    assert identity["env"]["UNITY_VERSION"] == "${{ matrix.unity.version }}"
    assert 'python3 tools/unity_compile_cache.py identity "$UNITY_VERSION"' in identity["run"]
    restore = next(step for step in steps if step.get("id") == "sdk_cache")
    assert restore["uses"] == "actions/cache/restore@55cc8345863c7cc4c66a329aec7e433d2d1c52a9"
    assert restore["env"] == {"TAR_OPTIONS": "--same-permissions"}
    assert restore["with"] == {
        "path": "${{ steps.sdk_identity.outputs.cache_path }}",
        "key": "${{ steps.sdk_identity.outputs.cache_key }}",
    }
    preparation = next(step for step in steps if step.get("id") == "sdk")
    assert "if" not in preparation
    assert preparation["env"]["UNITY_VERSION"] == "${{ matrix.unity.version }}"
    assert preparation["env"]["SDK_PATH"] == "${{ steps.sdk_identity.outputs.cache_path }}"
    assert (
        'python3 tools/unity_compile_cache.py prepare "$UNITY_VERSION" --output "$SDK_PATH"'
        in preparation["run"]
    )
    assert steps.index(identity) < steps.index(restore) < steps.index(preparation)


def test_compilation_saves_new_sdk_before_package_or_compiler_failures():
    steps = workflow("compile-check.yml")["jobs"]["compile"]["steps"]
    save = next(step for step in steps if step.get("uses", "").startswith("actions/cache/save@"))
    assert save["uses"] == "actions/cache/save@55cc8345863c7cc4c66a329aec7e433d2d1c52a9"
    assert save["if"] == (
        "github.event_name != 'pull_request' && steps.sdk_cache.outputs.cache-hit != 'true' "
        "&& steps.sdk.outputs.populated == 'true'"
    )
    assert save["with"] == {
        "path": "${{ steps.sdk_identity.outputs.cache_path }}",
        "key": "${{ steps.sdk_identity.outputs.cache_key }}",
    }
    prepare_index = next(i for i, step in enumerate(steps) if step.get("id") == "sdk")
    package_index = next(i for i, step in enumerate(steps) if step.get("id") == "packages")
    compile_index = next(i for i, step in enumerate(steps) if step.get("name") == "Compile")
    assert prepare_index < steps.index(save) < package_index < compile_index


def test_failed_restored_sdk_has_bounded_read_only_diagnostics():
    steps = workflow("compile-check.yml")["jobs"]["compile"]["steps"]
    diagnostic = next(
        step for step in steps if step.get("name") == "Diagnose restored compiler cache"
    )
    assert diagnostic["if"] == (
        "failure() && steps.sdk.outcome == 'failure' && steps.sdk_cache.outputs.cache-hit == 'true'"
    )
    assert diagnostic["env"] == {
        "UNITY_VERSION": "${{ matrix.unity.version }}",
        "SDK_PATH": "${{ steps.sdk_identity.outputs.cache_path }}",
    }
    assert (
        'python3 tools/unity_compile_cache_diagnostics.py "$UNITY_VERSION" --cache "$SDK_PATH"'
        in diagnostic["run"]
    )
    assert steps.index(diagnostic) > next(
        i for i, step in enumerate(steps) if step.get("id") == "sdk"
    )
    assert "continue-on-error" not in diagnostic


def test_compilation_uses_cached_data_with_small_pinned_runtime_image():
    steps = workflow("compile-check.yml")["jobs"]["compile"]["steps"]
    assert not any(step.get("id") == "editor" for step in steps)
    compile_step = next(step for step in steps if step.get("name") == "Compile")
    assert compile_step["env"]["UNITY_IMAGE"] == "${{ steps.sdk.outputs.runtime_image }}"
    assert compile_step["env"]["UNITY_DATA"] == "${{ steps.sdk.outputs.unity_data }}"
    assert "--entrypoint /bin/bash" in compile_step["run"]
    assert '-e UNITY_DATA="/repo/$UNITY_DATA"' in compile_step["run"]
    assert '"$UNITY_IMAGE" /repo/tools/compile-check.sh' in compile_step["run"]


@pytest.mark.parametrize(
    "path",
    [
        "tools/unity_compile_cache.py",
        "tools/unity_compile_cache_diagnostics.py",
        "tools/compile_matrix.py",
        "tools/tests/test_compile_matrix.py",
    ],
)
def test_compiler_input_and_order_changes_trigger_compilation(path):
    config = workflow("compile-check.yml")
    triggers = config.get("on", config.get(True))
    assert triggers["push"]["branches"] == ["beta"]
    for event in ("push", "pull_request"):
        assert any(fnmatchcase(path, pattern) for pattern in triggers[event]["paths"])


@pytest.mark.parametrize("name", ["compile-check.yml", "unity-tests.yml"])
@pytest.mark.parametrize(
    "path",
    [
        "tools/unity-versions.json",
        "tools/unity_ci.py",
        "tools/unity-ci/Dockerfile",
        "tools/unity_ci_packages.py",
        "tools/unity-ci-packages.json",
        "TestProjects/UnityMCPTests/Assets/Tests/EditMode/Tools/UnityReflectTests.cs",
    ],
)
def test_matrix_and_package_policy_changes_trigger_unity_validation(name, path):
    config = workflow(name)
    triggers = config.get("on", config.get(True))
    assert "workflow_dispatch" in triggers
    assert any(fnmatchcase(path, pattern) for pattern in triggers["pull_request"]["paths"])
    integration = workflow(
        "compile-check.yml" if name == "compile-check.yml" else "fork-beta-tools.yml"
    )
    push = integration.get("on", integration.get(True))["push"]
    assert push["branches"] == ["beta"]
    assert any(fnmatchcase(path, pattern) for pattern in push["paths"])


@pytest.mark.parametrize(
    "name,path",
    [
        ("unity-tests.yml", "tools/unity_ci_package_cache.py"),
        ("unity-tests.yml", "tools/unity-optional-tests.json"),
        ("python-tests.yml", "tools/unity_ci_package_cache.py"),
        ("python-tests.yml", "tools/tests/test_unity_ci_packages.py"),
        ("python-tests.yml", "tools/tests/test_unity_matrix_workflows.py"),
    ],
)
def test_optional_package_inputs_and_contracts_trigger_relevant_validation(name, path):
    # Given an optional-package helper, reviewed suite policy or its direct contract tests.
    config = workflow(name)
    triggers = config.get("on", config.get(True))
    # When that file alone changes in a pull request.
    assert any(fnmatchcase(path, pattern) for pattern in triggers["pull_request"]["paths"]), (
        name,
        path,
    )
    # Beta integration retains the direct compiler or the existing reusable caller.
    integration = workflow(
        "compile-check.yml" if name == "compile-check.yml" else "fork-beta-tools.yml"
    )
    push = integration.get("on", integration.get(True))["push"]
    assert push["branches"] == ["beta"]
    assert any(fnmatchcase(path, pattern) for pattern in push["paths"])


def test_licensed_jobs_keep_license_gate_and_isolate_version_caches():
    job = workflow("unity-tests.yml")["jobs"]["testAllModes"]
    assert (
        job["if"] == "needs.license.outputs.unity_ok == 'true' && !inputs.qualification_owns_editor"
    )
    assert job["strategy"]["max-parallel"] == 1
    cache = next(step for step in job["steps"] if step.get("uses", "").startswith("actions/cache@"))
    assert "${{ matrix.unity.version }}" in cache["with"]["key"]
    for prefix in cache["with"].get("restore-keys", "").splitlines():
        assert "${{ matrix.unity.version }}" in prefix
    assert cache["with"]["path"] == "${{ steps.packages.outputs.project_path }}/Library"
    assert "tools/unity-versions.json" in cache["with"]["key"]


def test_real_matrix_covers_the_support_floor_and_all_release_channels():
    manifest = json.loads((ROOT / "tools" / "unity-versions.json").read_text(encoding="utf-8"))
    result = subprocess.run(
        [sys.executable, str(ROOT / "tools" / "unity_ci.py"), "matrix"],
        capture_output=True,
        text=True,
        check=True,
    )
    matrix = json.loads(result.stdout)
    assert matrix == [
        {"version": row["id"], "channel": row["channel"]} for row in manifest["versions"]
    ]
    assert {row["channel"] for row in matrix} == {"lts", "supported", "beta", "alpha"}
    assert any(row["version"].startswith("2021.3.") for row in matrix)
    assert any(row["version"].startswith("2022.3.") for row in matrix)
    assert any(row["version"].startswith("6000.0.") for row in matrix)
    default = next(row for row in manifest["versions"] if row["id"] == manifest["defaultVersion"])
    assert default["channel"] == "lts"


@pytest.mark.parametrize(
    "name,job_name",
    [
        ("compile-check.yml", "compile"),
        ("unity-tests.yml", "testAllModes"),
    ],
)
def test_compilation_and_editor_tests_share_isolated_package_preparation(name, job_name):
    job = workflow(name)["jobs"][job_name]
    packages = next(step for step in job["steps"] if step.get("id") == "packages")
    assert packages["env"]["UNITY_VERSION"] == "${{ matrix.unity.version }}"
    assert "python3 tools/unity_ci_packages.py prepare" in packages["run"]
    assert '--output ".unity-ci/$UNITY_VERSION"' in packages["run"]
    if name == "unity-tests.yml":
        assert packages["env"]["UNITY_IMAGE"] == "${{ steps.editor.outputs.image }}"
        runners = [
            step
            for step in job["steps"]
            if step.get("uses", "").startswith("game-ci/unity-test-runner@")
        ]
        assert all(
            step["with"]["projectPath"] == "${{ steps.packages.outputs.project_path }}"
            for step in runners
        )
    else:
        assert packages["env"]["UNITY_DATA"] == "${{ steps.sdk.outputs.unity_data }}"
        assert '--unity-data "$UNITY_DATA"' in packages["run"]
        assert "--image" not in packages["run"]
        compile_step = next(step for step in job["steps"] if step.get("name") == "Compile")
        assert compile_step["env"]["EXTRA_REFS"] == "${{ steps.packages.outputs.refs }}"
        assert (
            compile_step["env"]["TEST_FRAMEWORK_SOURCE"]
            == "${{ steps.packages.outputs.test_framework_source }}"
        )
        assert (
            compile_step["env"]["EDITOR_COROUTINES_SOURCE"]
            == "${{ steps.packages.outputs.editor_coroutines_source }}"
        )
        assert compile_step["env"]["TEST_PROJECT"] == "${{ steps.packages.outputs.project_path }}"
        assert '-e TEST_PROJECT="/repo/$TEST_PROJECT"' in compile_step["run"]
        assert (
            '-e EDITOR_COROUTINES_SOURCE="/repo/$EDITOR_COROUTINES_SOURCE"' in compile_step["run"]
        )
        artifact = next(
            step for step in job["steps"] if step.get("name") == "Upload package resolution"
        )
        assert artifact["with"]["path"].splitlines() == [
            "${{ steps.packages.outputs.resolution_report }}",
            ".release-evidence/",
        ]
        assert artifact["with"]["if-no-files-found"] == "error"
        assert artifact["with"]["include-hidden-files"] is True


def bash_command():
    bash = shutil.which("bash")
    if bash is None and os.name == "nt":
        candidate = Path("C:/Program Files/Git/bin/bash.exe")
        bash = str(candidate) if candidate.is_file() else None
    if bash is None:
        pytest.skip("Bash is required to execute the workflow shell regression")
    return [bash, "--noprofile", "--norc", "-c"]


def named_step(job_name, name):
    return next(
        step
        for step in workflow("unity-tests.yml")["jobs"][job_name]["steps"]
        if step.get("name") == name
    )


def test_optional_preparation_validates_immutable_inputs_without_license_or_slim_cache():
    job = workflow("unity-tests.yml")["jobs"]["optionalPackageInputs"]
    assert job["needs"] == ["matrix"]
    assert job["if"] == "${{ !inputs.editor_only }}"
    assert job["strategy"]["fail-fast"] is False
    assert (
        job["strategy"]["matrix"]["unity"]
        == "${{ fromJson(needs.matrix.outputs.optional_versions) }}"
    )
    preparation = named_step("optionalPackageInputs", "Prepare optional integration packages")
    assert 'unity_ci_package_cache.py prepare "$UNITY_VERSION"' in preparation["run"]
    assert '--output ".unity-ci/optional-$UNITY_VERSION"' in preparation["run"]
    assert "if" not in preparation
    assert "--unity-data" not in preparation["run"]
    for step in job["steps"]:
        assert "UNITY_LICENSE" not in str(step)
        assert "unity_compile_cache" not in str(step)
        assert not step.get("uses", "").startswith("game-ci/unity-test-runner@")
    key = named_step("optionalPackageInputs", "Identify optional dependency inputs")
    assert 'unity_ci_package_cache.py identity "$UNITY_VERSION"' in key["run"]
    restore = named_step("optionalPackageInputs", "Restore optional dependency inputs")
    save = named_step("optionalPackageInputs", "Save validated optional dependency inputs")
    assert restore["uses"].startswith("actions/cache/restore@")
    assert restore["env"]["TAR_OPTIONS"] == "--same-permissions"
    assert save["uses"].startswith("actions/cache/save@")
    assert "restore-keys" not in restore["with"]
    assert restore["with"] == save["with"]
    assert restore["with"]["path"] == "${{ steps.package-cache-key.outputs.cache_path }}"
    assert restore["with"]["key"] == "${{ steps.package-cache-key.outputs.cache_key }}"
    assert "github.event_name == 'push'" in save["if"]
    assert "github.ref == 'refs/heads/beta'" in save["if"]
    assert "github.ref == 'refs/heads/main'" in save["if"]
    assert "inputs.ref == '' || inputs.ref == github.sha" in save["if"]
    assert "steps.packages.outputs.cache_populated == 'true'" in save["if"]
    assert not save.get("continue-on-error", False)
    assert job["steps"].index(restore) < job["steps"].index(preparation) < job["steps"].index(save)


def test_optional_project_transfer_requires_the_same_opt_in_as_license_detection():
    # No native consumer can run without the explicit policy opt-in.
    detect = named_step("license", "Detect Unity license secrets")
    for name in ("Archive prepared optional project", "Upload prepared optional project"):
        transfer = named_step("optionalPackageInputs", name)
        assert transfer.get("if") == detect["if"]
    preparation = named_step("optionalPackageInputs", "Prepare optional integration packages")
    assert "if" not in preparation


def test_optional_preparation_retains_only_resolution_metadata_without_native_execution():
    steps = workflow("unity-tests.yml")["jobs"]["optionalPackageInputs"]["steps"]
    reports = [step for step in steps if step.get("name") == "Upload optional package resolution"]
    assert len(reports) == 1, "License-free validation must retain its resolution evidence"
    report = reports[0]
    assert report["uses"].startswith("actions/upload-artifact@")
    assert report["if"] == "always() && steps.packages.outcome == 'success'"
    assert report["with"]["name"] == "optional-package-resolution-${{ matrix.unity.version }}"
    assert report["with"]["path"].splitlines() == [
        "${{ steps.packages.outputs.resolution_report }}",
        ".release-evidence/",
    ]
    assert report["with"]["if-no-files-found"] == "error"
    assert report["with"]["include-hidden-files"] is True
    assert report["with"]["retention-days"] == 7
    assert not report.get("continue-on-error", False)


def test_optional_native_jobs_are_gated_isolated_and_use_suite_filter_and_required_results():
    jobs = workflow("unity-tests.yml")["jobs"]
    job = jobs["optionalIntegrations"]
    assert job["needs"] == ["matrix", "license", "optionalPackageInputs"]
    assert job["if"] == "needs.license.outputs.unity_ok == 'true'"
    assert job["strategy"]["fail-fast"] is False
    assert job["strategy"]["max-parallel"] == 1
    assert job["strategy"]["matrix"] == {
        "unity": "${{ fromJson(needs.matrix.outputs.optional_versions) }}",
        "suite": "${{ fromJson(needs.matrix.outputs.optional_suites) }}",
    }
    cache = next(
        step["with"] for step in job["steps"] if step.get("uses", "").startswith("actions/cache@")
    )
    assert cache["path"] == ".unity-ci/optional-${{ matrix.unity.version }}/project/Library"
    assert cache["key"].startswith("Library-optional-${{ matrix.unity.version }}-")
    assert "restore-keys" not in cache
    baseline_cache = next(
        step["with"]
        for step in jobs["testAllModes"]["steps"]
        if step.get("uses", "").startswith("actions/cache@")
    )
    assert cache["key"] != baseline_cache["key"]
    runner = named_step("optionalIntegrations", "Run optional integration tests")
    assert runner["uses"].startswith("game-ci/unity-test-runner@")
    assert runner["with"]["customImage"] == "${{ steps.editor.outputs.image }}"
    assert runner["with"]["projectPath"] == ".unity-ci/optional-${{ matrix.unity.version }}/project"
    assert runner["with"]["testMode"] == "editmode"
    assert runner["with"]["customParameters"] == "-testFilter ${{ matrix.suite.filter }}"
    assert runner["with"]["githubToken"] == ""
    gate = named_step("optionalIntegrations", "Require optional tests to execute and pass")
    assert "if" not in gate and not gate.get("continue-on-error", False)
    assert gate["env"]["TEST_RUN_OUTCOME"] == "${{ steps.tests.outcome }}"
    assert gate["env"]["REQUIRED_TESTS"] == "${{ toJson(matrix.suite.requiredTests) }}"
    assert job["steps"].index(gate) > job["steps"].index(runner)
    artifact = named_step("optionalIntegrations", "Upload optional integration evidence")
    assert artifact["if"] == "always()"
    assert "${{ matrix.suite.id }}" in artifact["with"]["name"]


def test_optional_matrix_filters_existing_manifest_versions_and_channels():
    result = subprocess.run(
        [sys.executable, str(ROOT / "tools/unity_ci_packages.py"), "optional-matrix"],
        capture_output=True,
        text=True,
        check=True,
    )
    rows = json.loads(result.stdout)
    manifest = json.loads((ROOT / "tools/unity-versions.json").read_text(encoding="utf-8"))
    profiles = json.loads((ROOT / "tools/unity-ci-packages.json").read_text(encoding="utf-8"))
    families = {
        family
        for profile in profiles["optionalProfiles"].values()
        for family in profile["unityFamilies"]
    }
    assert rows == [
        {"version": row["id"], "channel": row["channel"]}
        for row in manifest["versions"]
        if ".".join(row["id"].split(".")[:2]) in families
    ]
    assert rows


def test_optional_matrix_outputs_include_reviewed_suite_manifest():
    job = workflow("unity-tests.yml")["jobs"]["matrix"]
    selection = next(step for step in job["steps"] if step.get("id") == "set")
    assert "python3 tools/unity_ci_packages.py optional-matrix" in selection["run"]
    assert "tools/unity-optional-tests.json" in selection["run"]
    assert job["outputs"]["optional_versions"] == "${{ steps.set.outputs.optional_versions }}"
    assert job["outputs"]["optional_suites"] == "${{ steps.set.outputs.optional_suites }}"
    manifest = json.loads((ROOT / "tools/unity-optional-tests.json").read_text(encoding="utf-8"))
    assert manifest["schemaVersion"] == 1
    assert {
        "cinemachine-configuration",
        "cinemachine-creation",
        "probuilder",
        "input-system",
        "input-pause",
        "input-ugui-focus",
        "vfx-graph",
        "volumes",
    } <= {suite["id"] for suite in OPTIONAL_SUITES}
    assert len(OPTIONAL_SUITES) == len({suite["id"] for suite in OPTIONAL_SUITES})


def test_optional_source_archive_preserves_relative_package_links_and_executable_modes(tmp_path):
    version = "6000.0.75f1"
    producer = tmp_path / "producer"
    source = producer / ".unity-ci" / ("optional-" + version)
    for relative in ("package/Editor", "packages/com.example.optional", "project/Packages"):
        (source / relative).mkdir(parents=True)
    helper = source / "package/Editor/helper.sh"
    helper.write_text("#!/bin/sh\necho package-helper\n", encoding="utf-8")
    helper.chmod(0o755)
    (source / "packages/com.example.optional/package.json").write_text(
        '{"name":"com.example.optional"}', encoding="utf-8"
    )
    (source / "project/Packages/manifest.json").write_text(
        json.dumps(
            {
                "dependencies": {
                    "com.example.optional": "file:../../packages/com.example.optional",
                    "com.example.product": "file:../../package",
                }
            }
        ),
        encoding="utf-8",
    )
    (source / "resolved-packages.json").write_text("{}", encoding="utf-8")
    archive = named_step("optionalPackageInputs", "Archive prepared optional project")
    result = subprocess.run(
        [*bash_command(), archive["run"]],
        cwd=producer,
        capture_output=True,
        text=True,
        env={**os.environ, "UNITY_VERSION": version},
    )
    assert result.returncode == 0, result.stdout + result.stderr
    artifact = producer / "optional-project.tar.gz"
    with tarfile.open(artifact) as tar:
        names = tar.getnames()
        assert {name.split("/")[0] for name in names} == {
            "package",
            "packages",
            "project",
            "resolved-packages.json",
        }
        assert all(not name.startswith("/") and ".." not in name.split("/") for name in names)
        assert all("Library" not in name.split("/") for name in names)
        assert tar.getmember("package/Editor/helper.sh").mode & 0o111
    consumer = tmp_path / "consumer"
    download = consumer / ".unity-ci/download"
    download.mkdir(parents=True)
    shutil.copyfile(artifact, download / artifact.name)
    restoration = named_step("optionalIntegrations", "Restore prepared optional project")
    result = subprocess.run(
        [*bash_command(), restoration["run"]],
        cwd=consumer,
        capture_output=True,
        text=True,
        env={**os.environ, "UNITY_VERSION": version},
    )
    assert result.returncode == 0, result.stdout + result.stderr
    restored = consumer / ".unity-ci" / ("optional-" + version)
    manifest = json.loads((restored / "project/Packages/manifest.json").read_text(encoding="utf-8"))
    for package, reference in manifest["dependencies"].items():
        target = (restored / "project/Packages" / reference.removeprefix("file:")).resolve()
        assert target.is_relative_to(restored.resolve())
        assert target.is_dir(), package
    restored_helper = restored / "package/Editor/helper.sh"
    assert restored_helper.read_bytes() == helper.read_bytes()
    mode = subprocess.run(
        [*bash_command(), 'test -x "$HELPER_PATH"'],
        env={**os.environ, "HELPER_PATH": str(restored_helper)},
        capture_output=True,
        text=True,
    )
    assert mode.returncode == 0, mode.stdout + mode.stderr
    upload = named_step("optionalPackageInputs", "Upload prepared optional project")
    assert upload["with"]["path"] == artifact.name
    assert upload["with"]["if-no-files-found"] == "error"
    assert upload["with"]["compression-level"] == 0


@pytest.mark.parametrize("suite", OPTIONAL_SUITES, ids=lambda suite: suite["id"])
def test_optional_required_tests_exist_in_the_filtered_native_fixture(suite):
    assert suite["requiredTests"]
    assert len(suite["requiredTests"]) == len(set(suite["requiredTests"]))
    windows_only = suite.get("requiredTestsWindows", [])
    assert len(windows_only) == len(set(windows_only))
    assert not set(suite["requiredTests"]) & set(windows_only)
    namespace, fixture = suite["filter"].rsplit(".", 1)
    candidates = list((ROOT / "TestProjects/UnityMCPTests/Assets/Tests").rglob(fixture + ".cs"))
    assert len(candidates) == 1, suite["filter"]
    source = candidates[0].read_text(encoding="utf-8")
    assert re.search(r"\bnamespace\s+" + re.escape(namespace) + r"\b", source)
    assert re.search(r"\bclass\s+" + re.escape(fixture) + r"\b", source)
    for required in [*suite["requiredTests"], *windows_only]:
        assert required.startswith(suite["filter"] + "."), required
        method = required.removeprefix(suite["filter"] + ".")
        assert method.isidentifier(), required
        declaration = re.search(
            r"\bpublic\s+(?:async\s+)?[\w.<>\[\],]+\s+" + re.escape(method) + r"\s*\(", source
        )
        assert declaration, required
        attributes = source[: declaration.start()].rsplit("\n\n", 1)[-1]
        platform_win = bool(re.search(r"\[\s*Platform\s*\([^\]]*\bWin\b", attributes))
        assert platform_win == (required in windows_only), required


@pytest.mark.parametrize("suite", OPTIONAL_SUITES, ids=lambda suite: suite["id"])
@pytest.mark.parametrize("state", ["passed", "omitted", "skipped"])
def test_optional_workflow_shell_enforces_every_required_native_test(tmp_path, suite, state):
    required = suite["requiredTests"]
    root = ET.Element("test-run", result="Skipped:Ignored")
    ET.SubElement(root, "test-case", fullname="Unrelated.Fixture.Passing", result="Passed")
    for index, name in enumerate(required):
        if index == 0 and state == "omitted":
            continue
        result = "Skipped" if index == 0 and state == "skipped" else "Passed"
        ET.SubElement(root, "test-case", fullname=name, result=result)
    cases = list(root)
    passed = sum(case.get("result") == "Passed" for case in cases)
    root.attrib.update(
        total=str(len(cases)),
        passed=str(passed),
        failed="0",
        inconclusive="0",
        skipped=str(len(cases) - passed),
    )
    xml = tmp_path / "optional-results.xml"
    ET.ElementTree(root).write(xml, encoding="utf-8")
    gate = named_step("optionalIntegrations", "Require optional tests to execute and pass")
    script = gate["run"]
    assert script.startswith("python3 - <<'PY'\n")
    # Select the already-running interpreter; execute the workflow's actual shell and Python body.
    script = script.replace("python3 -", shlex.quote(sys.executable.replace("\\", "/")) + " -", 1)
    result = subprocess.run(
        [*bash_command(), script],
        cwd=ROOT,
        capture_output=True,
        text=True,
        env={
            **os.environ,
            "RESULTS_XML": str(xml),
            "TEST_RUN_OUTCOME": "success",
            "REQUIRED_TESTS": json.dumps(required),
            "PYTHONIOENCODING": "utf-8",
        },
    )
    assert result.returncode == (0 if state == "passed" else 1), result.stdout + result.stderr
    if state != "passed":
        assert required[0] in result.stdout


@pytest.mark.parametrize("present", range(16))
def test_license_shell_requires_credentials_and_either_activation_method(tmp_path, present):
    step = named_step("license", "Detect Unity license secrets")
    keys = ("UNITY_EMAIL", "UNITY_PASSWORD", "UNITY_LICENSE", "UNITY_SERIAL")
    values = {key: "dummy" if present & (1 << index) else "" for index, key in enumerate(keys)}
    output = tmp_path / "license-output.txt"
    result = subprocess.run(
        [*bash_command(), step["run"]],
        capture_output=True,
        text=True,
        env={**os.environ, **values, "GITHUB_OUTPUT": str(output)},
    )
    expected = bool(
        values["UNITY_EMAIL"]
        and values["UNITY_PASSWORD"]
        and (values["UNITY_LICENSE"] or values["UNITY_SERIAL"])
    )
    assert result.returncode == 0, result.stdout + result.stderr
    assert output.read_text(encoding="utf-8").strip() == f"unity_ok={str(expected).lower()}"

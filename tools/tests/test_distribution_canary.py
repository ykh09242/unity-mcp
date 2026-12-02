"""Exercise the canary's source selection and installed probe environment."""

import json
import os
import runpy
import shutil
import sqlite3
import subprocess
import sys
from contextlib import closing
from pathlib import Path

import pytest
import yaml
from fork_release_tag import REMOTE, latest_stable_tag, resolve_stable_tag

from tests.test_check_source_pin_drift import commit, set_pin
from tests.test_check_source_pin_drift import history as history  # noqa: PLC0414 - pytest fixture
from tests.test_update_source_pins import git, put

ROOT = Path(__file__).resolve().parents[2]


def selection(
    repo: Path, temporary: Path, expected_sha: str | None = None, **environment: str
) -> subprocess.CompletedProcess[str]:
    config = yaml.safe_load(
        (ROOT / ".github/workflows/distribution-canary.yml").read_text(encoding="utf-8")
    )
    program = next(
        step["run"] for step in config["jobs"]["canary"]["steps"] if step.get("id") == "source"
    )
    return subprocess.run(
        [sys.executable, "-B", "-c", program],
        cwd=repo,
        env={
            **os.environ,
            "PYTHONPATH": str(ROOT / "tools"),
            "GITHUB_OUTPUT": str(temporary / "output"),
            "GITHUB_STEP_SUMMARY": str(temporary / "summary"),
            "CANARY_LANE": "candidate",
            "EXPECTED_SHA": expected_sha
            or subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=repo, text=True).strip(),
            **environment,
        },
        capture_output=True,
        text=True,
        check=False,
    )


def test_canary_selects_committed_launcher_pin_and_ignores_dirty_metadata(history, tmp_path):
    repo, pin, checked = history
    put(repo, "MCPForUnity/package.json", '{"mcpServerSource": "https://invalid/beta.zip"}')
    result = selection(repo, tmp_path)
    assert result.returncode == 0, result.stderr
    report = json.loads((repo / ".tmp/distribution-canary/source.json").read_text())
    assert report["checked_commit"] == checked
    assert report["server_commit"] == pin
    assert report["server_source"].endswith(f"/archive/{pin}.zip#subdirectory=Server")
    assert f"server_commit={pin}\n" in (tmp_path / "output").read_text()
    assert report["server_source"] in (tmp_path / "summary").read_text()


def test_canary_rejects_mutable_committed_source_before_install(history, tmp_path):
    repo, _, _ = history
    set_pin(repo, "beta")
    commit(repo)
    result = selection(repo, tmp_path)
    assert result.returncode != 0
    assert not (tmp_path / "output").exists()
    assert not (repo / ".tmp/distribution-canary/source.json").exists()


@pytest.mark.parametrize("legacy_stable", [False, True])
def test_weekly_lanes_use_distinct_committed_launcher_pins(history, tmp_path, legacy_stable):
    repo, stable_pin, stable = history
    if legacy_stable:
        git(repo, "rm", "release-source-inputs.json")
        stable = commit(repo)
    tag = "ykh09242-v1.0.0"
    git(repo, "tag", "--no-sign", "-am", "stable fixture", tag, stable)
    put(repo, "Server/src/main.py", "# beta change\n")
    beta_pin = commit(repo)
    set_pin(repo, beta_pin)
    beta = commit(repo)
    source_file = repo / ".tmp/distribution-canary/source.json"

    stable_result = selection(
        repo,
        tmp_path,
        CANARY_LANE="stable",
        STABLE_RELEASE_TAG=tag,
        STABLE_RELEASE_SHA=resolve_stable_tag(tag, remote=repo.as_uri()),
        GIT_CONFIG_COUNT="1",
        GIT_CONFIG_KEY_0=f"url.{repo.as_uri()}.insteadOf",
        GIT_CONFIG_VALUE_0=REMOTE,
    )
    assert stable_result.returncode == 0, stable_result.stderr
    stable_source = json.loads(source_file.read_text())
    beta_result = selection(repo, tmp_path, CANARY_LANE="beta", GITHUB_REF="refs/heads/beta")
    assert beta_result.returncode == 0, beta_result.stderr
    beta_source = json.loads(source_file.read_text())

    for report, lane, ref, package, pin in (
        (stable_source, "stable", tag, stable, stable_pin),
        (beta_source, "beta", "refs/heads/beta", beta, beta_pin),
    ):
        assert report == {
            "lane": lane,
            "launcher_ref": ref,
            "checked_commit": package,
            "server_commit": pin,
            "server_source": f"{REMOTE.removesuffix('.git')}/archive/{pin}.zip#subdirectory=Server",
        }


def test_weekly_stable_and_beta_run_installed_server_tree_identity_checks():
    config = yaml.safe_load(
        (ROOT / ".github/workflows/distribution-canary.yml").read_text(encoding="utf-8")
    )
    jobs = config["jobs"]
    beta = jobs["server_tree_install"]
    stable = jobs["stable_server_tree_install"]
    assert stable["needs"] == "stable_source"
    assert stable["env"] == {
        "SERVER_TREE_LANE": "stable",
        "STABLE_RELEASE_SHA": "${{ needs.stable_source.outputs.sha }}",
    }
    assert "github.event_name == 'schedule'" in jobs["stable_source"]["if"]
    assert stable["steps"] == beta["steps"]
    script = next(step["run"] for step in beta["steps"] if "run" in step)
    assert "Missing public stable package commit" in script
    assert 'package_commit="$CHECKED_SHA"' in script
    assert "options=(--check-identity --require-tree-aware)" in script
    assert "options=(--check-identity)" in script
    assert "options+=(--repository)" in script
    assert '"${options[@]}" benchmark' in script


def test_weekly_stable_selection_ignores_newer_preview_draft_and_upstream_releases():
    def release(tag, day, **fields):
        return {
            "tag_name": tag,
            "published_at": f"2026-12-{day:02}T03:21:00Z",
            "prerelease": False,
            "draft": False,
            **fields,
        }

    releases = [
        [
            release("v10.0.0", 20),
            release("ykh09242-v2.8.0-beta.1", 21),
            release("ykh09242-v2.8.0", 22, draft=True),
            release("ykh09242-v2.9.0", 23, prerelease=True),
        ],
        [release("ykh09242-v2.7.0", 16), release("ykh09242-v2.6.0", 8)],
    ]
    assert latest_stable_tag(releases) == "ykh09242-v2.7.0"


@pytest.mark.parametrize("lane,pin", [("stable", "a" * 40), ("beta", "b" * 40)])
def test_cold_installer_attributes_rejected_archive_to_its_lane(tmp_path, lane, pin):
    uv = shutil.which("uv")
    pwsh = shutil.which("pwsh")
    if not uv or not pwsh:
        pytest.skip("uv and PowerShell are required to exercise the installer step")
    config = yaml.safe_load((ROOT / ".github/workflows/distribution-canary.yml").read_text())
    job = config["jobs"]["stable_canary" if lane == "stable" else "canary"]
    install = next(step["run"] for step in job["steps"] if step.get("id") == "archive_install")
    evidence = tmp_path / ".tmp/distribution-canary"
    evidence.mkdir(parents=True)
    script = tmp_path / "install.ps1"
    script.write_text(
        """
function uv {
    if ($args[0] -ne 'pip') {
        & $env:CANARY_TEST_REAL_UV @args
    } elseif ($args[1] -eq 'install' -and $args[-1] -like ('*/archive/' + ('a' * 40) + '.zip*')) {
        'fixture archive unavailable'
        $global:LASTEXITCODE = 13
    } else {
        'fixture archive resolves'
        $global:LASTEXITCODE = 0
    }
}
"""
        + install,
        encoding="utf-8",
    )

    result = subprocess.run(
        [pwsh, "-NoProfile", "-NonInteractive", "-File", str(script)],
        cwd=tmp_path,
        env={
            **os.environ,
            "CANARY_TEST_REAL_UV": uv,
            "CANARY_LANE": lane,
            "GITHUB_ENV": str(tmp_path / "github.env"),
            "PYTHON_VERSION": sys.executable,
            "RUNNER_TEMP": str(tmp_path),
            "SERVER_SOURCE": f"https://example.test/archive/{pin}.zip#subdirectory=Server",
            "UV_CACHE_DIR": str(tmp_path / "uv-cache"),
            "UV_OFFLINE": "1",
        },
        capture_output=True,
        text=True,
        check=False,
        timeout=60,
    )

    if lane == "stable":
        assert result.returncode != 0
        assert "Unlocked stable canary installation failed" in result.stderr
        assert "fixture archive unavailable" in (evidence / "install.log").read_text()
        assert not (tmp_path / "github.env").exists()
    else:
        assert result.returncode == 0, result.stderr
        assert "fixture archive resolves" in (evidence / "resolved.txt").read_text()
        assert "CANARY_PYTHON=" in (tmp_path / "github.env").read_text()


def test_canary_schedules_supported_platform_floor_and_separate_evidence():
    # Given the shipped archive's scheduled validation configuration.
    config = yaml.safe_load(
        (ROOT / ".github/workflows/distribution-canary.yml").read_text(encoding="utf-8")
    )
    job = config["jobs"]["canary"]
    stable = config["jobs"]["stable_canary"]
    assert stable["strategy"]["matrix"] == job["strategy"]["matrix"]
    assert stable["steps"] == job["steps"]

    # When GitHub expands the matrix, every supported platform must check Python 3.11.
    rows = job["strategy"]["matrix"]["include"]
    observed = {(row["os"], row["python-version"]) for row in rows}
    assert {
        ("ubuntu-26.04", "3.11"),
        ("windows-latest", "3.11"),
        ("macos-26-intel", "3.11"),
        ("ubuntu-26.04", "3.14"),
    } <= observed
    assert job["runs-on"] == "${{ matrix.os }}"
    setup = next(step for step in job["steps"] if step.get("name") == "Install uv")
    assert setup["with"]["python-version"] == "${{ matrix.python-version }}"
    upload = next(
        step for step in job["steps"] if step.get("uses", "").startswith("actions/upload-artifact@")
    )
    # Then every row retains distinct evidence instead of colliding in one artifact.
    names = {
        upload["with"]["name"]
        .replace("${{ matrix.os }}", os_name)
        .replace("${{ matrix.python-version }}", version)
        for os_name, version in observed
    }
    assert len(names) == len(observed)


@pytest.mark.parametrize(
    "path",
    [
        "MCPForUnity/package.json",
        "manifest.json",
        "release-source-inputs.json",
        "Server/src/core/sqlite_runtime.py",
    ],
)
def test_distribution_input_selects_full_platform_matrix(path):
    from tests.test_ci_trigger_policy import selected

    assert selected("distribution-canary.yml", "pull_request", "beta", path, "synchronize")
    assert selected("distribution-canary.yml", "push", "beta", path)
    assert not selected("distribution-canary.yml", "push", "main", path)
    config = yaml.safe_load((ROOT / ".github/workflows/distribution-canary.yml").read_text())
    matrix = config["jobs"]["canary"]["strategy"]["matrix"]
    rows = matrix["include"]
    assert {(row["os"], row["python-version"]) for row in rows} == {
        ("ubuntu-26.04", "3.11"),
        ("windows-latest", "3.11"),
        ("macos-26-intel", "3.11"),
        ("ubuntu-26.04", "3.14"),
        ("ubuntu-26.04", "3.15"),
    }
    assert len(rows) == 5
    steps = config["jobs"]["canary"]["steps"]
    behavior = next(step for step in steps if step.get("name", "").startswith("Exercise installed"))
    assert behavior["if"] == "${{ !cancelled() && steps.archive_install.outcome == 'success' }}"
    assert "tools/check_server_archive.py" in behavior["run"]
    assert "tools/check_server_startup.py" in behavior["run"]


def test_canary_rejects_another_checkout_before_install_or_evidence(history, tmp_path):
    repo, _, _ = history
    result = selection(repo, tmp_path, expected_sha="f" * 40)
    assert result.returncode != 0
    assert "exact requested SHA" in result.stderr
    assert not (tmp_path / "output").exists()
    assert not (repo / ".tmp/distribution-canary/source.json").exists()


@pytest.mark.parametrize(
    "python_version, storage_version, override",
    [
        ("3.15.0", "0.5.0", None),
        ("3.15.0", "0.4.5", "true"),
        ("3.14.2", "0.4.5", None),
    ],
)
def test_canary_probes_use_and_record_the_installed_storage_runtime_setting(
    tmp_path, monkeypatch, python_version, storage_version, override
):
    config = yaml.safe_load((ROOT / ".github/workflows/distribution-canary.yml").read_text())
    step = next(
        step
        for step in config["jobs"]["canary"]["steps"]
        if step.get("name", "").startswith("Exercise installed")
    )
    evidence = tmp_path / ".tmp/distribution-canary"
    evidence.mkdir(parents=True)
    probes = tmp_path / "tools"
    probes.mkdir()
    for probe in ("check_server_archive.py", "check_server_startup.py"):
        (probes / probe).write_text(
            'import json, os\nprint(json.dumps(os.getenv("PY_KEY_VALUE_DISABLE_BEARTYPE")))\n',
            encoding="utf-8",
        )
    summary = tmp_path / "summary"
    monkeypatch.chdir(tmp_path)
    for name, value in {
        "CANARY_PYTHON": sys.executable,
        "GITHUB_WORKSPACE": str(tmp_path),
        "SERVER_COMMIT": "1" * 40,
        "SERVER_SOURCE": "https://example.test/fixture.zip#subdirectory=Server",
        "GITHUB_STEP_SUMMARY": str(summary),
        "PY_KEY_VALUE_DISABLE_BEARTYPE": "true",
    }.items():
        monkeypatch.setenv(name, value)
    runtime_probe = Path("Server/src/core/sqlite_runtime.py")
    runtime_probe.parent.mkdir(parents=True)
    shutil.copyfile(ROOT / runtime_probe, runtime_probe)
    check_output = subprocess.check_output

    def observe(command, **kwargs):
        if "-c" in command:
            return json.dumps([python_version, storage_version])
        return check_output(command, **kwargs)

    monkeypatch.setattr(subprocess, "check_output", observe)

    program = tmp_path / "exercise_installed.py"
    program.write_text(step["run"], encoding="utf-8")
    runpy.run_path(str(program))

    assert json.loads((evidence / "behavior.json").read_text()) == override
    assert json.loads((evidence / "registration.jsonl").read_text()) == override
    runtime = json.loads((evidence / "runtime-type-checks.json").read_text())
    linked_sqlite = runtime.pop("sqlite")
    with closing(sqlite3.connect(":memory:")) as db:
        assert linked_sqlite["source_id"] == db.execute("SELECT sqlite_source_id()").fetchone()[0]
    assert linked_sqlite["version"] == sqlite3.sqlite_version
    assert linked_sqlite["wal_reset_fix"] in {"upstream_fixed", "verify_vendor_backport"}
    assert linked_sqlite["version"] in summary.read_text()
    assert runtime == {
        "python_version": python_version,
        "py_key_value_aio_version": storage_version,
        "PY_KEY_VALUE_DISABLE_BEARTYPE": override,
    }
    assert ("legacy override" if override else "enabled (default)") in summary.read_text()


@pytest.mark.parametrize(
    "reusable,event,ref,licensed,expected",
    [
        (False, "push", "refs/heads/beta", "false", True),
        (False, "push", "refs/heads/beta", "", True),
        (False, "push", "refs/heads/beta", "true", False),
        (True, "push", "refs/heads/beta", "true", True),
        (True, "push", "refs/heads/beta", "false", True),
        (True, "workflow_dispatch", "refs/heads/beta", "true", True),
        (False, "pull_request", "refs/pull/1/merge", "true", True),
        (False, "workflow_dispatch", "refs/heads/beta", "true", True),
        (False, "schedule", "refs/heads/beta", "true", True),
        (False, "push", "refs/heads/other", "true", True),
    ],
)
def test_canary_deduplicates_only_direct_licensed_beta_pushes(
    reusable, event, ref, licensed, expected
):
    from tests.test_ci_trigger_policy import workflow

    config = workflow("distribution-canary.yml")
    triggers = config.get("on", config.get(True))
    marker = triggers["workflow_call"]["inputs"]["qualification_run"]
    assert marker["type"] == "boolean" and marker["default"] is False
    expression = config["jobs"]["canary"]["if"]
    for key, value in {
        "inputs.qualification_run": reusable,
        "github.event_name": event,
        "github.ref": ref,
        "vars.UNITY_RUN_LICENSED_TESTS": licensed,
    }.items():
        expression = expression.replace(key, repr(value))
    assert eval(expression.replace("||", " or "), {"__builtins__": {}}, {}) is expected
    for event_name in ("pull_request", "workflow_dispatch", "schedule", "push"):
        assert event_name in triggers
    qualification = workflow("release-qualification.yml")["jobs"]["distribution"]
    assert qualification["with"]["qualification_run"] is True
    assert qualification["with"]["ref"] == "${{ github.sha }}"
    assert qualification["uses"] == "./.github/workflows/distribution-canary.yml"
    assert "vars.UNITY_RUN_LICENSED_TESTS == 'true'" in qualification["if"]
    assert "github.event_name == 'workflow_dispatch'" in qualification["if"]


def test_direct_canary_push_inputs_are_covered_by_qualification():
    from tests.test_ci_trigger_policy import selected, workflow

    config = workflow("distribution-canary.yml")
    for path in config.get("on", config.get(True))["push"]["paths"]:
        assert selected("release-qualification.yml", "push", "beta", path), path
    job = config["jobs"]["canary"]
    assert not job.get("continue-on-error")
    assert not job["strategy"]["fail-fast"]
    optional = {step.get("name") for step in job["steps"] if step.get("continue-on-error")}
    assert not optional
    report = config["jobs"]["archive_attempts"]
    assert report["needs"] == ["canary"]
    assert report["uses"] == "./.github/workflows/archive-attempts.yml"

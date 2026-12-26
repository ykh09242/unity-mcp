"""Candidate image validation contracts; no daemon or publication needed."""

import importlib.util
import json
from pathlib import Path
import subprocess

import pytest
import yaml

ROOT = Path(__file__).resolve().parents[2]


def load_helper():
    spec = importlib.util.spec_from_file_location(
        "check_container", ROOT / "tools/check_container.py"
    )
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


@pytest.mark.parametrize(
    "path",
    [
        "Server/Dockerfile",
        "Server/uv.lock",
        "Server/pyproject.toml",
        "Server/src/main.py",
        "Server/README.md",
        "Server/LICENSE",
        "MCPForUnity/package.json",
        ".dockerignore",
        "docker-compose.yml",
        "docker-compose.remote.yml",
        "Server/deploy/Caddyfile.remote",
        "tools/check_deployment_config.py",
        "tools/check_server_startup.py",
        "tools/check_container.py",
        ".github/workflows/python-tests.yml",
    ],
)
def test_actual_build_context_and_smoke_inputs_require_candidate(path):
    assert load_helper().relevant(path)


@pytest.mark.parametrize("path", ["website/docs/index.md", "Server/tests/test_example.py"])
def test_excluded_inputs_do_not_build_candidate(path):
    assert not load_helper().relevant(path)


@pytest.mark.parametrize("failure", [None, "build", "cli", "registration", "timeout"])
def test_build_and_installed_probes_are_bounded_fail_closed_and_nonpublishing(monkeypatch, failure):
    helper = load_helper()
    calls = []

    def run(command, **kwargs):
        calls.append((command, kwargs))
        assert 0 < kwargs["timeout"] <= 600
        phase = (
            "build"
            if command[1] == "build"
            else ("registration" if "--entrypoint" in command else "cli")
        )
        if command[1] != "rm" and (phase == failure or failure == "timeout" and phase == "cli"):
            if failure == "timeout":
                raise subprocess.TimeoutExpired(command, kwargs["timeout"])
            raise subprocess.CalledProcessError(1, command)
        return subprocess.CompletedProcess(command, 0, stdout="Unity MCP (ykh09242)\n")

    monkeypatch.setattr(helper.subprocess, "run", run)
    if failure is None:
        helper.validate(ROOT)
    else:
        with pytest.raises((subprocess.CalledProcessError, subprocess.TimeoutExpired)):
            helper.validate(ROOT)
    commands = [command for command, _ in calls]
    assert commands[0][1] == "build"
    assert "--push" not in sum(commands, [])
    assert not any(command[1] in {"push", "login"} for command in commands)
    for command in commands:
        if command[1] == "run":
            assert command[command.index("--network") + 1] == "none"
            name = command[command.index("--name") + 1]
            assert ["docker", "rm", "--force", name] in commands
    if failure in {None, "registration"}:
        registration = next(command for command in commands if "--entrypoint" in command)
        assert "/app/Server/.venv/bin/python" in registration
        assert "-I" in registration
        assert "/tmp/check_server_startup.py" in registration
        assert any("check_server_startup.py" in arg and "readonly" in arg for arg in registration)


def test_python_workflow_runs_candidate_with_no_credentials_or_publication():
    workflow = yaml.safe_load((ROOT / ".github/workflows/python-tests.yml").read_text())
    job = workflow["jobs"]["container"]
    assert job["permissions"] == {"contents": "read"}
    checkout = job["steps"][0]
    assert checkout["with"]["persist-credentials"] is False
    assert checkout["with"]["ref"] == "${{ inputs.ref || github.sha }}"
    text = str(job)
    assert "tools/check_container.py scope" in text
    assert "tools/check_container.py validate" in text
    config_step = next(
        step for step in job["steps"] if "check_deployment_config.py" in step.get("run", "")
    )
    assert config_step["if"] == "steps.scope.outputs.required == 'true'"
    assert config_step["run"].endswith("check_deployment_config.py --negative-controls")
    assert "secrets." not in text
    assert "upload-artifact" not in text
    assert "login-action" not in text


def test_default_help_preserves_image_environment_and_entrypoint(monkeypatch):
    helper = load_helper()
    calls = []

    def run(command, **kwargs):
        calls.append((command, kwargs))
        return subprocess.CompletedProcess(command, 0, stdout="Unity MCP (ykh09242)\n")

    monkeypatch.setattr(helper.subprocess, "run", run)
    helper.validate(ROOT)
    probes = [(command, options) for command, options in calls if command[1] == "run"]
    default, options = probes[0]
    assert default[-1] == "--help"
    assert "--env" not in default
    assert "--entrypoint" not in default
    assert default[default.index("--network") + 1] == "none"
    assert options["timeout"] == 60
    controlled, _ = probes[1]
    assert "UV_OFFLINE=true" in controlled
    assert "--entrypoint" in controlled


@pytest.mark.parametrize(
    "path,expected",
    [
        ("Server/src/main.py", True),
        ("docker-compose.yml", True),
        ("Server/tests/test_example.py", False),
    ],
)
def test_scope_inspects_complete_git_event_range(tmp_path, path, expected):
    helper = load_helper()

    def git(*args):
        return (
            subprocess.run(
                ["git", *args], cwd=tmp_path, capture_output=True, check=True, timeout=20
            )
            .stdout.decode()
            .strip()
        )

    git("init", "-q")
    git("config", "user.name", "Fixture")
    git("config", "user.email", "fixture@example.invalid")
    git("-c", "commit.gpgsign=false", "commit", "--allow-empty", "-qm", "base")
    base = git("rev-parse", "HEAD")
    target = tmp_path / path
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text("fixture\n", encoding="utf-8")
    git("add", path)
    git("-c", "commit.gpgsign=false", "commit", "-qm", "input")
    # A later unrelated commit must not hide earlier relevant inputs in one push.
    git("-c", "commit.gpgsign=false", "commit", "--allow-empty", "-qm", "latest")
    event = tmp_path / "event.json"
    for payload in ({"before": base}, {"pull_request": {"base": {"sha": base}}}):
        event.write_text(json.dumps(payload), encoding="utf-8")
        assert helper.selected(event, tmp_path) is expected
    event.write_text('{"before": "' + "1" * 40 + '"}', encoding="utf-8")
    assert helper.selected(event, tmp_path)


@pytest.mark.parametrize("outage", [None, "build", "run"])
def test_negative_controls_require_actual_rejection(tmp_path, monkeypatch, outage):
    helper = load_helper()
    calls = []

    def run(command, **kwargs):
        calls.append(command)
        if command[1] == "rm":
            return subprocess.CompletedProcess(command, 0)
        if command[1] == outage:
            return subprocess.CompletedProcess(command, 125, stderr=b"daemon unavailable")
        if command[1] == "build":
            missing = Path(command[3]).read_text(encoding="utf-8").split("COPY ")[1].split()[0]
        else:
            missing = command[command.index("--entrypoint") + 1]
        return subprocess.CompletedProcess(command, 1, stderr=f"not found: {missing}".encode())

    monkeypatch.setattr(helper.subprocess, "run", run)
    if outage:
        with pytest.raises(RuntimeError, match="daemon unavailable"):
            helper.negative_controls(tmp_path, "candidate:fixture")
        return
    helper.negative_controls(tmp_path, "candidate:fixture")
    assert calls[0][1] == "build"
    assert "--entrypoint" in calls[1]
    assert calls[2][:3] == ["docker", "rm", "--force"]
    monkeypatch.setattr(
        helper.subprocess, "run", lambda command, **kw: subprocess.CompletedProcess(command, 0)
    )
    with pytest.raises(RuntimeError, match="Invalid COPY"):
        helper.negative_controls(tmp_path, "candidate:fixture")


@pytest.mark.parametrize("phase", ["cli", "registration"])
@pytest.mark.parametrize("timeout", [False, True])
@pytest.mark.parametrize("byte_output", [False, True])
@pytest.mark.parametrize("cleanup_failure", [None, "timeout", "oserror"])
def test_failed_probe_retains_bounded_diagnostics_and_original_failure(
    monkeypatch, capsys, phase, timeout, byte_output, cleanup_failure
):
    helper = load_helper()
    stdout = "discarded-prefix-" + "x" * helper.PROBE_OUTPUT_LIMIT + "stdout-tail"
    stderr = "discarded-prefix-" + "x" * helper.PROBE_OUTPUT_LIMIT + "stderr-tail"
    if byte_output:
        stdout = stdout.encode() + b"\xff"
        stderr = stderr.encode() + b"\xff"
    error = (
        subprocess.TimeoutExpired(["docker", "run"], 60, output=stdout, stderr=stderr)
        if timeout
        else subprocess.CalledProcessError(7, ["docker", "run"], output=stdout, stderr=stderr)
    )
    calls = []
    injected = False

    def run(command, **kwargs):
        nonlocal injected
        calls.append(command)
        if command[1] == "rm" and injected:
            if cleanup_failure == "timeout":
                raise subprocess.TimeoutExpired(command, kwargs["timeout"])
            if cleanup_failure == "oserror":
                raise OSError("Synthetic cleanup failure")
        elif command[1] == "run" and ("--entrypoint" in command) == (phase == "registration"):
            injected = True
            raise error
        return subprocess.CompletedProcess(command, 0, stdout="Unity MCP (ykh09242)\n")

    monkeypatch.setattr(helper.subprocess, "run", run)
    with pytest.raises(type(error)) as raised:
        helper.validate(ROOT)
    assert raised.value is error
    diagnostic = capsys.readouterr().err
    assert "Container probe stdout (truncated to tail):" in diagnostic
    assert "Container probe stderr (truncated to tail):" in diagnostic
    assert "stdout-tail" in diagnostic and "stderr-tail" in diagnostic
    assert "discarded-prefix" not in diagnostic
    assert len(diagnostic) < 2 * helper.PROBE_OUTPUT_LIMIT + 1000
    if byte_output:
        assert "\ufffd" in diagnostic
    if cleanup_failure:
        assert "Container probe cleanup failed:" in diagnostic
    failed = next(
        command
        for command in calls
        if command[1] == "run" and ("--entrypoint" in command) == (phase == "registration")
    )
    name = failed[failed.index("--name") + 1]
    assert ["docker", "rm", "--force", name] in calls

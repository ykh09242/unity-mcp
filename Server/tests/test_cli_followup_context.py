"""Job hints retain the effective local target through shell parsing and dispatch."""

import ast
import json
import os
import shlex
import shutil
import subprocess
import sys
from collections import Counter
from pathlib import Path
from types import SimpleNamespace

import httpx
import pytest
from click.testing import CliRunner

from cli.main import cli
from cli.utils import connection, followup
from cli.utils.config import CLIConfig, get_config


@pytest.fixture
def wire(monkeypatch, tmp_path):
    for name in ("HOST", "HTTP_PORT", "TIMEOUT", "FORMAT", "INSTANCE"):
        monkeypatch.delenv("UNITY_MCP_" + name, raising=False)
    monkeypatch.chdir(tmp_path)
    requests = []
    real_client = httpx.AsyncClient

    def respond(request):
        if request.url.path == "/api/instances":
            assert request.method == "POST" and json.loads(request.content) == {}
            return httpx.Response(
                200,
                json={
                    "success": True,
                    "target_ready": True,
                    "selected_hash": "a" * 16,
                    "instances": [
                        {"project": "Other", "hash": "b" * 16},
                        {"project": "Owned", "hash": "a" * 16},
                    ],
                },
            )
        requests.append((str(request.url), json.loads(request.content)))
        if requests[-1][1]["type"] == "get_compile_job":
            from tests.test_source_freshness_contracts import current

            return httpx.Response(200, json={"success": True, "source_freshness": current()})
        params = requests[-1][1]["params"]
        issued = (
            params.get("build_id")
            or params.get("mutation_id")
            or params.get("job_id")
            or "owned-job"
        )
        return httpx.Response(
            200,
            json={
                "success": True,
                "data": {
                    "job_id": issued,
                    "status": "succeeded",
                    "native_control": {"released": False},
                },
            },
        )

    monkeypatch.setattr(
        connection.httpx,
        "AsyncClient",
        lambda **kwargs: real_client(transport=httpx.MockTransport(respond), **kwargs),
    )
    monkeypatch.setattr(connection, "_auth_headers", lambda config: {})
    return requests


def project(root):
    (root / "Assets").mkdir(parents=True)
    (root / "ProjectSettings").mkdir()
    (root / "ProjectSettings/ProjectVersion.txt").write_text("m_EditorVersion: 6000.0")
    return root


@pytest.mark.parametrize(
    "command",
    [
        ["packages", "add", "com.fixture"],
        ["packages", "remove", "com.fixture"],
        ["packages", "embed", "com.fixture"],
        ["packages", "resolve"],
        ["build", "run", "--profile", "Assets/Build Profiles/Owned.asset"],
        ["build", "batch", "--targets", "windows64,linux64"],
        ["editor", "tests", "--async"],
        ["editor", "poll-test", "owned-job", "--wait", "0"],
        ["asset-gen", "generate-image", "--prompt", "fixture"],
    ],
)
def test_printed_followup_keeps_endpoint_target_guard_and_timeout(wire, tmp_path, command):
    root = project(tmp_path / "Owned Project")
    start = CliRunner().invoke(
        cli,
        [
            "--no-project-context",
            "--host",
            "127.0.0.1",
            "--port",
            "18080",
            "--timeout",
            "41",
            "--instance",
            "Owned Project@aaaaaaaaaaaaaaaa",
            "--expect-project",
            str(root),
            *command,
        ],
    )
    assert start.exit_code == 0, (start.output, start.exception)
    hint = next(
        line.split("with: ", 1)[1] for line in start.output.splitlines() if "with: " in line
    )
    polled = CliRunner().invoke(cli, shlex.split(hint)[1:])
    assert polled.exit_code == 0, (polled.output, polled.exception)
    assert len(wire) == (3 if command == ["editor", "tests", "--async"] else 2)
    assert all(row[0] == "http://127.0.0.1:18080/api/context-command" for row in wire)
    for key in ("unity_instance", "expected_project"):
        assert all(row[1][key] == wire[0][1][key] for row in wire)
    start_params = wire[0][1]["params"]
    issued = start_params.get("build_id") or start_params.get("mutation_id") or "owned-job"
    assert wire[-1][1]["params"].get("job_id", wire[-1][1]["params"].get("jobId")) == issued
    assert get_config().timeout == 41


def test_test_start_followup_retains_automatically_resolved_exact_target(wire):
    start = CliRunner().invoke(cli, ["--no-project-context", "editor", "tests", "--async"])
    assert start.exit_code == 0, (start.output, start.exception)
    hint = next(
        line.split("with: ", 1)[1] for line in start.output.splitlines() if "with: " in line
    )
    args = shlex.split(hint)[1:]
    assert args[args.index("--instance") + 1] == "Owned@" + "a" * 16
    assert CliRunner().invoke(cli, args).exit_code == 0
    assert all(row[1]["unity_instance"] == "Owned@" + "a" * 16 for row in wire)


def test_context_defaults_are_frozen_before_context_file_changes(wire, tmp_path):
    root = project(tmp_path / "Profile Project")
    context = root / ".unity-mcp.json"
    context.write_text(
        json.dumps(
            {
                "schema_version": "unity-mcp/cli-context@1",
                "port": 18081,
                "instance": "aaaaaaaaaaaaaaaa",
                "timeout": 43,
                "format": "table",
            }
        )
    )
    start = CliRunner().invoke(cli, ["--project-context", str(context), "packages", "resolve"])
    assert start.exit_code == 0, start.output
    hint = start.output.split("Observe with: ", 1)[1].splitlines()[0]
    context.write_text("invalid context")
    polled = CliRunner().invoke(cli, shlex.split(hint)[1:])
    assert polled.exit_code == 0, polled.output
    assert wire[1][0] == wire[0][0]
    assert wire[1][1]["unity_instance"] == wire[0][1]["unity_instance"]
    assert wire[1][1]["expected_project"] == {"root": str(root.resolve())}
    assert get_config().timeout == 43
    assert get_config().format == "table"


def test_platform_shell_preserves_apostrophes_metacharacters_and_spaced_arguments(wire, tmp_path):
    root = project(tmp_path / "Owner's Project \u2018\u2019\u201a\u201b $HOME; & safe")
    instance = "Owner's Project $(throw 'injected')@aaaaaaaaaaaaaaaa"
    config = CLIConfig(
        port=18082, timeout=47, unity_instance=instance, expected_project_root=str(root)
    )
    hint = followup.followup_command(config, ["packages", "status", "job 'quoted'; $HOME"])
    capture = tmp_path / "capture arguments.py"
    capture.write_text("import json, sys\nprint(json.dumps(sys.argv[1:]))\n")
    if os.name == "nt":
        shell = shutil.which("pwsh") or shutil.which("powershell")
        assert shell, "Windows shell regression requires PowerShell"
        quote = lambda value: "'" + str(value).replace("'", "''") + "'"
        script = (
            f"function unity-mcp {{ & {quote(sys.executable)} {quote(capture)} @args }}\n{hint}"
        )
        invocation = [shell, "-NoProfile", "-NonInteractive", "-Command", script]
    else:
        executable = tmp_path / "unity-mcp"
        executable.write_text(
            "#!/bin/sh\nexec "
            + shlex.quote(sys.executable)
            + " "
            + shlex.quote(str(capture))
            + ' "$@"\n'
        )
        executable.chmod(0o755)
        invocation = ["/bin/sh", "-c", hint]
    environment = {**os.environ, "PATH": str(tmp_path) + os.pathsep + os.environ.get("PATH", "")}
    parsed = subprocess.run(
        invocation, env=environment, capture_output=True, text=True, check=True, timeout=20
    )
    polled = CliRunner().invoke(cli, json.loads(parsed.stdout))
    assert polled.exit_code == 0, polled.output
    assert wire[0] == (
        "http://127.0.0.1:18082/api/context-command",
        {
            "type": "manage_packages",
            "params": {"action": "status", "job_id": "job 'quoted'; $HOME"},
            "unity_instance": instance,
            "expected_project": {"root": str(root.resolve())},
        },
    )


def test_posix_rendering_round_trips_all_arguments(monkeypatch):
    monkeypatch.setattr(followup, "os", SimpleNamespace(name="posix"))
    config = CLIConfig(unity_instance="Owner's $Project", verbose=True)
    args = shlex.split(followup.followup_command(config, ["packages", "status", "job;&' spaced"]))
    assert args[-3:] == ["packages", "status", "job;&' spaced"]
    assert args[args.index("--instance") + 1] == config.unity_instance
    assert "--verbose" in args


@pytest.mark.parametrize(
    "arguments",
    [
        ["build", "run"],
        ["packages", "add", "com.fixture"],
        ["packages", "list"],
        ["asset-gen", "generate-model", "--prompt", "fixture"],
        ["editor", "poll-test", "owned", "--wait", "0"],
        ["scene", "validate"],
    ],
)
@pytest.mark.parametrize(
    "selector,header,owner",
    [
        (None, None, None),
        ("Same", None, None),
        ("a" * 16, None, None),
        ("Same@legacy", None, "Same@legacy"),
        ("Same@" + "a" * 16, None, "Same@" + "a" * 16),
        ("Same", "A" * 16, "a" * 16),
        ("Same", "a" * 8, None),
        ("Same", "a" * 16 + ", " + "b" * 16, None),
        ("Same@" + "a" * 16, "b" * 16, None),
        ("a" * 16, "b" * 16, None),
    ],
)
def test_only_dispatch_evidence_can_supply_a_followup(
    monkeypatch, arguments, selector, header, owner
):
    monkeypatch.delenv("UNITY_MCP_INSTANCE", raising=False)
    calls = []

    def respond(request):
        body = json.loads(request.content)
        calls.append(body)
        params = body["params"]
        data = {
            "job_id": params.get("build_id")
            or params.get("mutation_id")
            or params.get("query_id")
            or "owned",
        }
        if arguments[0] == "editor":
            data.update(status="succeeded", native_control={"released": False})
        if arguments[0] == "scene":
            data = {"scanComplete": False, "continuation": "e" * 32}
        result = {
            "success": True,
            "data": data,
            "unity_instance": "f" * 16,
            "next_command": "foreign",
        }
        if arguments[:2] == ["packages", "list"]:
            result["_mcp_status"] = "pending"
        headers = {"X-Unity-MCP-Accepting-Instance": header} if header is not None else {}
        return httpx.Response(200, json=result, headers=headers)

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    args = ["--no-project-context"]
    if selector:
        args += ["--instance", selector]
    for fmt in ("json", "text"):
        result = CliRunner().invoke(cli, [*args, "--format", fmt, *arguments])
        assert result.exit_code == 0, (result.output, result.exception)
        assert "foreign" not in result.stdout
        if fmt == "json":
            payload = json.loads(result.stdout)
            assert payload.get("unity_instance") == owner
            assert ("next_command" in payload) == bool(owner)
        if owner:
            assert (
                f"--instance {owner}" in result.stdout or f"--instance '{owner}'" in result.stdout
            )
        else:
            assert "original Editor" in result.stdout and "unity-mcp --" not in result.stdout
    assert len(calls) == 2


@pytest.mark.parametrize("arguments", [["build", "run"], ["packages", "resolve"]])
@pytest.mark.parametrize("failure", ["timeout", "unknown", "malformed", "http"])
@pytest.mark.parametrize("header", [None, "a" * 16])
def test_lost_job_reply_keeps_only_verified_status_addresses(
    monkeypatch, arguments, header, failure
):
    requests = []

    def respond(request):
        requests.append(json.loads(request.content)["params"])
        headers = {"X-Unity-MCP-Accepting-Instance": header} if header else {}
        if failure == "timeout":
            raise httpx.ReadTimeout("lost")
        if failure == "malformed":
            return httpx.Response(200, content=b"{", headers=headers)
        return httpx.Response(
            502 if failure == "http" else 200,
            json={"success": False, "data": {"reason": "outcome_unknown"}},
            headers=headers,
        )

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    result = CliRunner().invoke(
        cli, ["--no-project-context", "--format", "json", "--instance", "Same", *arguments]
    )
    assert result.exit_code == 1 and len(requests) == 1
    payload = json.loads(result.stdout)
    issued = requests[0].get("build_id") or requests[0]["mutation_id"]
    assert payload["data"]["job_id"] == issued
    if header and failure != "timeout":
        copied = shlex.split(payload["next_command"])
        assert copied[copied.index("--instance") + 1] == header
        assert copied[-3:] == [arguments[0], "status", issued]
        assert payload["data"]["next_action"]["unity_instance"] == header
        assert payload["data"]["next_action"]["arguments"]["unity_instance"] == header
    else:
        assert "next_command" not in payload and "next_action" not in payload["data"]
        assert "original Editor" in payload["hint"]


def test_copied_cli_commands_have_a_classified_target_source():
    root = Path(__file__).resolve().parents[1] / "src" / "cli"
    sites = Counter()
    for path in root.rglob("*.py"):
        tree = ast.parse(path.read_text(encoding="utf-8"))
        aliases = {
            alias.asname or alias.name: alias.name
            for node in ast.walk(tree)
            if isinstance(node, ast.ImportFrom)
            for alias in node.names
        }
        for node in ast.walk(tree):
            if not isinstance(node, ast.Call):
                continue
            name = getattr(node.func, "id", None) or getattr(node.func, "attr", None)
            name = aliases.get(name, name)
            if name in (
                "job_followup",
                "print_job_result",
                "recover_job_followup",
                "followup_command",
            ):
                sites[path.stem, name] += 1
    assert sites == {
        # Offline catalog and resource guidance do not address an Editor job.
        ("tool", "followup_command"): 1,
        ("resource_guidance", "followup_command"): 1,
        ("task_search_output", "followup_command"): 3,
        # An async test start already pins the owner before source admission.
        ("editor", "followup_command"): 1,
        ("editor", "job_followup"): 1,
        ("scene", "job_followup"): 1,
        ("packages", "job_followup"): 1,
        ("packages", "print_job_result"): 4,
        ("build", "print_job_result"): 2,
        ("asset_gen", "print_job_result"): 1,
        ("packages", "recover_job_followup"): 1,
        ("build", "recover_job_followup"): 1,
        ("followup", "job_followup"): 1,
        ("followup", "followup_command"): 2,
    }

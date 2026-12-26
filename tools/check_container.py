"""Build a local candidate and exercise its installed CLI and socket-free registration."""

import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import uuid

ROOT = Path(__file__).resolve().parents[1]
PROBE_OUTPUT_LIMIT = 4096
INPUTS = frozenset(
    {
        ".dockerignore",
        "Server/Dockerfile",
        "Server/pyproject.toml",
        "Server/uv.lock",
        "Server/README.md",
        "Server/LICENSE",
        "MCPForUnity/package.json",
        "docker-compose.yml",
        "docker-compose.remote.yml",
        "Server/deploy/Caddyfile.remote",
        "tools/check_deployment_config.py",
        "tools/check_container.py",
        "tools/check_server_startup.py",
        "tools/tests/test_container_validation.py",
        ".github/workflows/python-tests.yml",
        ".github/workflows/fork-beta-tools.yml",
    }
)


def relevant(path: str) -> bool:
    return path in INPUTS or path.startswith("Server/src/")


def selected(event: Path, root: Path = ROOT) -> bool:
    """Use the complete event range; missing/ambiguous evidence requires a build."""
    try:
        payload = json.loads(event.read_text(encoding="utf-8"))
        if "pull_request" in payload:
            base = payload["pull_request"]["base"]["sha"]
        else:
            base = payload["before"]
        if not isinstance(base, str) or not re.fullmatch(r"[a-f0-9]{40}", base) or base == "0" * 40:
            return True
        result = subprocess.run(
            ["git", "diff", "--name-only", "-z", "--no-renames", base, "HEAD", "--"],
            cwd=root,
            capture_output=True,
            check=True,
            timeout=30,
        )
        return any(relevant(path) for path in result.stdout.decode("utf-8").split("\0") if path)
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError):
        return True


def report_probe_failure(error: subprocess.CalledProcessError | subprocess.TimeoutExpired) -> None:
    """Expose bounded captured diagnostics, including byte output from timeouts."""
    for label, output in (("stdout", error.stdout), ("stderr", error.stderr)):
        if output:
            tail = output[-PROBE_OUTPUT_LIMIT:]
            if isinstance(tail, bytes):
                tail = tail.decode("utf-8", errors="replace")
            truncated = " (truncated to tail)" if len(output) > PROBE_OUTPUT_LIMIT else ""
            print(f"Container probe {label}{truncated}:\n{tail}", file=sys.stderr)


def probe(root: Path, image: str, arguments: list[str], *, registration: bool = False):
    name = f"unity-mcp-smoke-{uuid.uuid4().hex}"
    command = [
        "docker",
        "run",
        "--rm",
        "--name",
        name,
        "--network",
        "none",
    ]
    if registration:
        command += [
            "--env",
            "UV_OFFLINE=true",
            "--env",
            "UV_NO_SYNC=true",
            "--env",
            "DISABLE_TELEMETRY=true",
            "--env",
            "UNITY_MCP_TELEMETRY_ENABLED=false",
            "--mount",
            f"type=bind,source={root / 'tools/check_server_startup.py'},target=/tmp/check_server_startup.py,readonly",
            "--entrypoint",
            "/app/Server/.venv/bin/python",
        ]
    command += [image, *arguments]
    probe_succeeded = False
    try:
        result = subprocess.run(command, check=True, timeout=60, capture_output=True, text=True)
        probe_succeeded = True
        return result
    except (subprocess.CalledProcessError, subprocess.TimeoutExpired) as error:
        report_probe_failure(error)
        raise
    finally:
        # The exact unique name also covers a lost/timeout run reply. Never clean other containers.
        try:
            subprocess.run(
                ["docker", "rm", "--force", name], check=False, timeout=15, capture_output=True
            )
        except (OSError, subprocess.SubprocessError) as error:
            if probe_succeeded:
                raise
            print(f"Container probe cleanup failed: {error}", file=sys.stderr)


def require_rejection(result: subprocess.CompletedProcess, label: str, injected: str) -> None:
    stderr = (result.stderr or b"").decode("utf-8", errors="replace")
    if result.returncode == 0 or injected not in stderr:
        raise RuntimeError(
            f"Invalid {label} rejection not confirmed (exit {result.returncode}): {stderr[-PROBE_OUTPUT_LIMIT:]}"
        )


def negative_controls(root: Path, image: str):
    """Real CI controls: invalid COPY and image entrypoint must be rejected."""
    with tempfile.TemporaryDirectory(prefix="unity-mcp-invalid-copy-") as temporary:
        dockerfile = Path(temporary) / "Dockerfile"
        absent = f"absent-input-{uuid.uuid4().hex}"
        dockerfile.write_text(f"FROM {image}\nCOPY {absent} /invalid\n", encoding="utf-8")
        result = subprocess.run(
            ["docker", "build", "--file", str(dockerfile), str(root)],
            check=False,
            timeout=60,
            capture_output=True,
        )
        require_rejection(result, "COPY", absent)
    entrypoint = f"/absent-entrypoint-{uuid.uuid4().hex}"
    name = f"unity-mcp-invalid-entrypoint-{uuid.uuid4().hex}"
    try:
        result = subprocess.run(
            [
                "docker",
                "run",
                "--rm",
                "--name",
                name,
                "--network",
                "none",
                "--entrypoint",
                entrypoint,
                image,
            ],
            check=False,
            timeout=60,
            capture_output=True,
        )
        require_rejection(result, "entrypoint", entrypoint)
    finally:
        subprocess.run(
            ["docker", "rm", "--force", name], check=False, timeout=15, capture_output=True
        )


def validate(root: Path = ROOT, *, controls: bool = False):
    image = f"unity-mcp-candidate:{uuid.uuid4().hex}"
    subprocess.run(
        ["docker", "build", "--tag", image, "--file", str(root / "Server/Dockerfile"), str(root)],
        check=True,
        timeout=600,
    )
    # Exercise shipped startup unchanged, independently of controlled registration.
    cli = probe(root, image, ["--help"])
    if "Unity MCP (ykh09242)" not in cli.stdout:
        raise RuntimeError("Candidate entrypoint did not render installed CLI help")
    print(cli.stdout, end="")
    registration = probe(root, image, ["-I", "/tmp/check_server_startup.py"], registration=True)
    print(registration.stdout, end="")
    if controls:
        negative_controls(root, image)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    scope = commands.add_parser("scope")
    scope.add_argument("--event", type=Path, default=os.environ.get("GITHUB_EVENT_PATH"))
    scope.add_argument("--output", type=Path, default=os.environ.get("GITHUB_OUTPUT"))
    run = commands.add_parser("validate")
    run.add_argument("--negative-controls", action="store_true")
    args = parser.parse_args(argv)
    if args.command == "scope":
        required = args.event is None or selected(args.event)
        line = f"required={str(required).lower()}\n"
        print(line, end="")
        if args.output:
            with args.output.open("a", encoding="utf-8") as stream:
                stream.write(line)
    else:
        validate(controls=args.negative_controls)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

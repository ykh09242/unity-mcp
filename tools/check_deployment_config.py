"""Validate both standalone deployments and the remote proxy without starting services."""

import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory

ROOT = Path(__file__).resolve().parents[1]
COMPOSE_FILES = ("docker-compose.yml", "docker-compose.remote.yml")
CADDYFILE = "Server/deploy/Caddyfile.remote"
DOMAIN = "mcp.example.invalid"


def validate(root=ROOT, *, controls=False, compose=("docker", "compose"), caddy=None):
    with TemporaryDirectory(prefix="unity-mcp-config-") as directory:
        work = Path(directory).resolve()
        # Compose must never load a developer's implicit .env or service credentials.
        env = {
            key: os.environ[key]
            for key in ("PATH", "SYSTEMROOT", "WINDIR", "PATHEXT", "COMSPEC")
            if key in os.environ
        }
        env.update(
            HOME=str(work),
            USERPROFILE=str(work),
            APPDATA=str(work),
            LOCALAPPDATA=str(work),
            TMP=str(work),
            TEMP=str(work),
            DOCKER_CONFIG=str(work / "docker"),
            XDG_CONFIG_HOME=str(work),
            XDG_DATA_HOME=str(work),
            MCP_DOMAIN=DOMAIN,
            UNITY_MCP_API_KEY_VALIDATION_URL="https://auth.example.invalid/validate",
        )
        interpolation = work / "synthetic.env"
        interpolation.touch()
        for name in (*COMPOSE_FILES, CADDYFILE):
            target = work / name
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(root / name, target)

        def check(args, *, input_bytes=None, rejected=None):
            result = subprocess.run(
                args,
                input=input_bytes,
                capture_output=True,
                timeout=120,
                env=env,
                cwd=work,
            )
            if rejected is not None:
                if result.returncode == 0 or rejected.encode() not in result.stderr:
                    raise RuntimeError(f"Expected parser to reject {rejected}")
            elif result.returncode:
                raise RuntimeError(
                    f"Configuration validation failed: {result.stderr[-2048:].decode(errors='replace')}"
                )
            return result.stdout

        def config(filename, *, rejected=None):
            return check(
                [
                    *compose,
                    "--env-file",
                    str(interpolation),
                    "-f",
                    filename,
                    "config",
                    "--format",
                    "json",
                ],
                rejected=rejected,
            )

        config(COMPOSE_FILES[0])
        remote = json.loads(config(COMPOSE_FILES[1]))
        proxy = remote["services"]["proxy"]
        source = work / CADDYFILE
        if not any(
            mount.get("type") == "bind"
            and mount.get("target") == "/etc/caddy/Caddyfile"
            and mount.get("read_only") is True
            and Path(mount["source"]) == source
            for mount in proxy["volumes"]
        ):
            raise ValueError("Remote proxy must mount the verified Caddyfile read-only")
        if proxy["environment"].get("MCP_DOMAIN") != DOMAIN:
            raise ValueError("Remote proxy must pass the configured hostname to Caddy")
        command = (
            list(caddy)
            if caddy
            else [
                "docker",
                "run",
                "--rm",
                "--interactive",
                "--network",
                "none",
                "--env",
                f"MCP_DOMAIN={DOMAIN}",
                "--entrypoint",
                "caddy",
                proxy["image"],
            ]
        )
        command += ["validate", "--config", "-", "--adapter", "caddyfile"]
        check(command, input_bytes=source.read_bytes())
        if controls:
            bad_key = "unity_mcp_invalid_service_key"
            (work / "invalid.yml").write_text(
                f"services:\n  example:\n    image: scratch\n    {bad_key}: true\n",
                encoding="utf-8",
            )
            config("invalid.yml", rejected=bad_key)
            bad_directive = "unity_mcp_invalid_directive"
            check(
                command,
                input_bytes=f":80 {{\n  {bad_directive}\n}}\n".encode(),
                rejected=bad_directive,
            )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--negative-controls", action="store_true")
    validate(controls=parser.parse_args().negative_controls)
    print("Validated both standalone Compose files and the mounted remote Caddyfile.")

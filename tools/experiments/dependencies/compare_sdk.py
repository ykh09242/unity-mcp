"""Compare two SDK sets and a Slim-only override using the same installed server wheel."""

import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory


HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
PREVIOUS = {"fastmcp": "4.2.10", "fastmcp-slim": "4.2.10", "mcp": "2.4.0", "mcp-types": "2.4.0"}
REVIEWED = {"fastmcp": "4.2.11", "fastmcp-slim": "4.2.11", "mcp": "2.4.1", "mcp-types": "2.4.1"}
ARMS = {
    "previous": PREVIOUS,
    "reviewed": REVIEWED,
    "slim_override": {**REVIEWED, "fastmcp-slim": PREVIOUS["fastmcp-slim"]},
}


def run(*command, **kwargs):
    return subprocess.run(command, cwd=REPO, check=True, timeout=150, **kwargs)


def validate(results):
    """Guard the environment identity, adapter decisions and protocol results."""
    reviewed = results["reviewed"]
    for name, expected in ARMS.items():
        result = results[name]
        assert result["python"] == reviewed["python"]
        assert {pkg: v for pkg, v in result["packages"].items() if pkg not in REVIEWED} == {
            pkg: v for pkg, v in reviewed["packages"].items() if pkg not in REVIEWED
        }
        assert all(result["packages"].get(pkg) == v for pkg, v in expected.items())
        assert "authlib" not in result["packages"]
        adapters = result["adapters"]
        runtime = adapters["runtime"]
        assert runtime["sdk"]["reviewed"] == ARMS["reviewed"]
        assert runtime["sdk"]["resolved"] == ARMS[name]
        # The wrapper must not hide an independently overridden implementation.
        active = name == "reviewed"
        assert runtime["sdk"]["supported"] is active
        assert adapters["tasks_installed"] is active
        assert adapters["store_paths_present"] == [active, active]
        expected_receipt = "opened" if active else "execution_receipt_sdk_unsupported"
        assert adapters["receipt_admission"] == expected_receipt
        expected_state = "active" if active else "sdk_unsupported"
        for feature in ("execution_receipts", "wait_tasks"):
            assert runtime["features"][feature] == {"configured": True, "state": expected_state}
        assert runtime["features"]["skills"]["state"] == expected_state
        assert runtime["features"]["skills"]["installed"] is active
        assert result["modern_tools_changed"] is True
        assert result["results"] == reviewed["results"]
        assert json.dumps(result["dispatch"], sort_keys=True) == json.dumps(
            reviewed["dispatch"], sort_keys=True
        )

    for mode in ("legacy", "2026-07-28"):
        assert len(reviewed["dispatch"][mode]["calls"]) == 13
        new = reviewed["results"][mode]
        for case in ("complete", "short"):
            assert new[case]["hydrated"] == new[case]["wire"]


def compare(scratch: Path, output: Path):
    uv_version = run("uv", "--version", capture_output=True, text=True).stdout.strip()
    project = REPO / "Server"
    run(
        "uv",
        "build",
        "--wheel",
        "--project",
        project,
        "--out-dir",
        scratch,
        "--python",
        sys.executable,
    )
    (wheel,) = scratch.glob("*.whl")
    wheel_hash = hashlib.sha256(wheel.read_bytes()).hexdigest()
    # A loaded native extension locks all its hardlinks on Windows, including cache siblings.
    link_mode = ["--link-mode", "copy"] if sys.platform == "win32" else []
    results = {}
    previous_pins = HERE / "sdk-4.2.10-2.4.0.txt"
    for arm, packages in ARMS.items():
        environment = scratch / arm
        python = environment / ("Scripts/python.exe" if sys.platform == "win32" else "bin/python")
        requirements = scratch / f"{arm}.txt"
        replaced = [pkg for pkg, version in packages.items() if version != REVIEWED[pkg]]
        omit = [part for pkg in replaced for part in ("--no-emit-package", pkg)]
        inputs = [requirements]
        if replaced:
            pins = scratch / f"{arm}-overrides.txt"
            lines = previous_pins.read_text(encoding="utf-8").splitlines()
            selected = [line for line in lines if line.partition("==")[0] in replaced]
            assert len(selected) == len(replaced)
            pins.write_text("\n".join(selected) + "\n", encoding="utf-8")
            inputs.append(pins)
        run(
            "uv",
            "export",
            "--project",
            project,
            "--locked",
            "--no-dev",
            "--no-emit-project",
            "--output-file",
            requirements,
            *omit,
        )
        run("uv", "venv", "--no-config", "--python", sys.executable, environment)
        run(
            "uv",
            "pip",
            "sync",
            "--no-config",
            "--require-hashes",
            "--python",
            python,
            *link_mode,
            *inputs,
        )
        # Two arms deliberately override the wheel's reviewed SDK pins.
        run("uv", "pip", "install", "--no-config", "--no-deps", "--python", python, wheel)
        with (output / f"{arm}.json").open("w", encoding="utf-8") as stream:
            subprocess.run(
                [python, "-I", HERE / "sdk_probe.py"],
                cwd=scratch,
                check=True,
                stdout=stream,
                timeout=60,
            )
        results[arm] = json.loads((output / f"{arm}.json").read_text(encoding="utf-8"))
    validate(results)
    summary = {
        "application_commit": run(
            "git", "rev-parse", "HEAD", capture_output=True, text=True
        ).stdout.strip(),
        "same_server_wheel_sha256": wheel_hash,
        "uv": uv_version,
        "results": "All three installations hydrated both result shapes and delivered a native modern catalog notification. Only the reviewed SDK activated the optional adapters.",
    }
    (output / "comparison.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(summary, indent=2))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    output = parser.parse_args().output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    with TemporaryDirectory(prefix="unity-mcp-sdk-comparison-") as directory:
        compare(Path(directory).resolve(), output)


if __name__ == "__main__":
    main()

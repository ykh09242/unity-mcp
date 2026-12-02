"""Run the committed launcher pin using an archive containing only its Server Git tree."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory
from time import monotonic
from urllib.request import urlopen

from check_release_evidence import BASE, digest, git, require
from prepare_source_pin_history import prepare


def sources(repo, package_revision):
    history = prepare(repo, package_revision)
    pin = history.server_commit
    tree = git(repo, "rev-parse", "--verify", f"{pin}:Server").decode("ascii").strip()
    require(
        digest(tree, 40) and git(repo, "cat-file", "-t", tree).strip() == b"tree",
        "Expected the server Git tree",
    )
    return {
        "package_commit": history.checked_commit,
        "server_commit": pin,
        "server_tree": tree,
        "repository_url": f"{BASE}/archive/{pin}.zip#subdirectory=Server",
        "tree_url": f"{BASE}/archive/{tree}.zip",
    }


def transferred_archive(url, *, limit=128 * 1024**2, open_url=urlopen):
    """Count public source response body bytes independently of the cold uvx run."""
    size = 0
    checksum = hashlib.sha256()
    with open_url(url.partition("#")[0], timeout=45) as response:
        while chunk := response.read(1024 * 1024):
            size += len(chunk)
            require(size <= limit, "Source archive exceeds size limit")
            checksum.update(chunk)
    require(size > 0, "Empty source archive")
    return {"source_bytes": size, "sha256": checksum.hexdigest()}


def command(uvx, url, entry, arguments, *, cold=False):
    options = ["--no-cache"] if cold else []
    return [
        uvx,
        "--no-config",
        *options,
        "--python",
        sys.executable,
        "--from",
        url,
        entry,
        *arguments,
    ]


def benchmark(selected, uvx):
    result = {
        **selected,
        "python": sys.version.split()[0],
        "uvx": subprocess.check_output([uvx, "--version"], text=True).strip(),
        "method": "Independent HTTPS source body count, then fresh uvx through unity-mcp --help (seconds). Dependency transfers are excluded from source_bytes.",
        "installations": {},
    }
    for variant in ("repository", "tree"):
        url = selected[variant + "_url"]
        report = transferred_archive(url)
        with TemporaryDirectory() as temporary:
            root = Path(temporary).resolve()
            env = {
                name: os.environ[name]
                for name in ("PATH", "SYSTEMROOT", "WINDIR", "COMSPEC", "PATHEXT", "LANG", "LC_ALL")
                if name in os.environ
            }
            env.update(
                HOME=str(root),
                USERPROFILE=str(root),
                TMPDIR=str(root),
                TEMP=str(root),
                TMP=str(root),
                UV_TOOL_DIR=str(root / "tools"),
                UV_CACHE_DIR=str(root / "cache"),
                UV_PYTHON_DOWNLOADS="never",
                PYTHONNOUSERSITE="1",
                PYTHONUTF8="1",
            )
            started = monotonic()
            completed = subprocess.run(
                command(uvx, url, "unity-mcp", ["--help"], cold=True),
                env=env,
                cwd=root,
                timeout=420,
                check=True,
                stdout=subprocess.PIPE,
            )
            elapsed = monotonic() - started
            require(b"Usage:" in completed.stdout, "Installed CLI did not return help")
        result["installations"][variant] = {**report, "cold_uvx_seconds": round(elapsed, 3)}
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--package", default="HEAD", help="Package revision in this checkout")
    parser.add_argument("action", choices=("source", "cli", "server", "benchmark"))
    parser.add_argument("arguments", nargs=argparse.REMAINDER)
    args = parser.parse_args()
    selected = sources(Path(__file__).resolve().parents[1], args.package)
    if args.action == "source":
        print(selected["tree_url"])
        return 0
    uvx = shutil.which("uvx")
    require(bool(uvx), "Install uvx to run the server or CLI")
    if args.action == "benchmark":
        print(json.dumps(benchmark(selected, uvx), indent=2))
        return 0
    entry = "unity-mcp" if args.action == "cli" else "mcp-for-unity"
    return subprocess.call(command(uvx, selected["tree_url"], entry, args.arguments))


if __name__ == "__main__":
    raise SystemExit(main())

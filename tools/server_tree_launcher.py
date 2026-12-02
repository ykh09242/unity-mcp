"""Run or compare the committed launcher's repository and Server tree archives."""

import argparse
import hashlib
import json
import os
import shutil
import subprocess
import sys
from enum import StrEnum
from pathlib import Path
from tempfile import TemporaryDirectory
from time import monotonic
from typing import Final, NotRequired, TypedDict
from urllib.request import urlopen

from check_release_evidence import BASE, EvidenceError, digest, git, require
from check_source_pin_drift import resolve_commit, source_pin
from prepare_source_pin_history import ensure_pin

# The published 2.0.0–2.7.0 archives share this exact commit-only parser blob.
LEGACY_BUILD_PARSER: Final = b"556c10e0abe1e6c3f2658c7aac7e2ecf57d142f4"
BUILD_MODULE_PATH: Final = "Server/src/core/server_build.py"
INSTALLED_BUILD_PROBE: Final = """
from importlib.metadata import distribution
from importlib.util import find_spec
import json

package = distribution("ykh09242-unity-mcp-server")
build = None
if find_spec("core.server_build") is not None:
    from core.server_build import RUNNING_SERVER

    build = RUNNING_SERVER
print(json.dumps({
    "archive": json.loads(package.read_text("direct_url.json") or "{}"),
    "has_build_diagnostics": build is not None,
    "source_commit": build.source_commit if build else None,
    "version": build.version if build else package.version,
}))
"""


class BuildDiagnostics(StrEnum):
    TREE_AWARE = "tree_aware"
    LEGACY = "legacy"
    UNAVAILABLE = "unavailable"


class Sources(TypedDict):
    package_commit: str
    server_commit: str
    repository_url: str
    build_diagnostics: NotRequired[BuildDiagnostics]
    server_tree: NotRequired[str]
    tree_url: NotRequired[str]


class InstalledIdentity(TypedDict):
    version: str
    reported_source_commit: str | None
    identity: str


def sources(
    repo: Path,
    package_revision: str,
    *,
    repository_only: bool = False,
    check_identity: bool = False,
    require_tree_aware: bool = False,
) -> Sources:
    """Resolve the installed package pin and optionally the exact Server Git tree."""
    checked = resolve_commit(repo, package_revision)
    pin = source_pin(repo, checked, allow_missing_inputs=repository_only)
    selected: Sources = {
        "package_commit": checked,
        "server_commit": pin,
        "repository_url": f"{BASE}/archive/{pin}.zip#subdirectory=Server",
    }
    if repository_only and not check_identity:
        return selected
    ensure_pin(repo, pin)
    parser = git(repo, "ls-tree", pin, "--", BUILD_MODULE_PATH).strip()
    parser_object = b""
    if parser:
        mode, kind, parser_object = parser.partition(b"\t")[0].split()
        require(
            mode in {b"100644", b"100755"} and kind == b"blob",
            "Expected a regular build diagnostic module",
        )
    diagnostics = BuildDiagnostics.TREE_AWARE
    if parser_object == LEGACY_BUILD_PARSER:
        diagnostics = BuildDiagnostics.LEGACY
    if not parser and repository_only:
        inputs = git(repo, "ls-tree", "--name-only", checked, "--", "release-source-inputs.json")
        if not inputs.strip():
            diagnostics = BuildDiagnostics.UNAVAILABLE
    if require_tree_aware:
        require(
            diagnostics == BuildDiagnostics.TREE_AWARE and bool(parser),
            "This canary requires the tree-aware build parser",
        )
    selected["build_diagnostics"] = diagnostics
    if repository_only:
        return selected
    tree = git(repo, "rev-parse", "--verify", f"{pin}:Server").decode("ascii").strip()
    require(
        digest(tree, 40) and git(repo, "cat-file", "-t", tree).strip() == b"tree",
        "Expected the server Git tree",
    )
    selected.update(server_tree=tree, tree_url=f"{BASE}/archive/{tree}.zip")
    return selected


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


def command(uvx, url, entry, arguments):
    return [
        uvx,
        "--no-config",
        "--python",
        sys.executable,
        "--from",
        url,
        entry,
        *arguments,
    ]


def installed_build(
    selected: Sources, source: str, uv: str, root: Path, env: dict[str, str], *, tree: bool
) -> InstalledIdentity:
    """Validate actual installed diagnostics and PEP 610 URL against the selected input."""
    raw = subprocess.check_output(
        [
            uv,
            "run",
            "--no-config",
            "--no-project",
            "--isolated",
            "--offline",
            "--python",
            sys.executable,
            "--with",
            "ykh09242-unity-mcp-server @ " + source,
            "python",
            "-I",
            "-c",
            INSTALLED_BUILD_PROBE,
        ],
        cwd=root,
        env=env,
        timeout=90,
    )
    result = json.loads(raw)
    origin = result["archive"]
    require(
        "archive_info" in origin
        and "dir_info" not in origin
        and "vcs_info" not in origin
        and origin.get("url") == source.partition("#")[0]
        and origin.get("subdirectory") == (None if tree else "Server"),
        "Installed build originates from a different source archive",
    )
    diagnostics = selected["build_diagnostics"]
    has_diagnostics = diagnostics != BuildDiagnostics.UNAVAILABLE
    require(
        result["has_build_diagnostics"] is has_diagnostics,
        "Installed build diagnostics differ from the selected source capability",
    )
    expected = selected["server_commit"]
    identity = "commit"
    if not has_diagnostics:
        expected = None
        identity = "archive_origin_only"
    elif tree:
        expected = None
        identity = "tree_only"
        if diagnostics == BuildDiagnostics.LEGACY:
            expected = selected["server_tree"]
            identity = "legacy_tree_reported_as_commit"
    require(
        result["source_commit"] == expected,
        "Installed server reported unexpected source commit identity",
    )
    return {
        "version": result["version"],
        "reported_source_commit": result["source_commit"],
        "identity": identity,
    }


def benchmark(selected: Sources, uvx: str, uv: str | None = None):
    result = {
        **selected,
        "python": sys.version.split()[0],
        "uvx": subprocess.check_output([uvx, "--version"], text=True).strip(),
        "method": "Independent HTTPS source body count, then uvx with empty per-source caches through unity-mcp --help (seconds). Dependency transfers are excluded from source_bytes.",
        "installations": {},
    }
    variants = [("repository", selected["repository_url"])]
    if "tree_url" in selected:
        variants.append(("tree", selected["tree_url"]))
    for variant, url in variants:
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
                UNITY_MCP_DISABLE_TELEMETRY="1",
            )
            started = monotonic()
            completed = subprocess.run(
                command(uvx, url, "unity-mcp", ["--help"]),
                env=env,
                cwd=root,
                timeout=420,
                check=True,
                stdout=subprocess.PIPE,
            )
            elapsed = monotonic() - started
            require(b"Usage:" in completed.stdout, "Installed CLI did not return help")
            report["cold_uvx_seconds"] = round(elapsed, 3)
            if uv:
                report["installed_identity"] = installed_build(
                    selected, url, uv, root, env, tree=variant == "tree"
                )
        result["installations"][variant] = report
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--package", default="HEAD", help="Package revision in this checkout")
    parser.add_argument("--repository", action="store_true", help="Use the default full archive")
    parser.add_argument(
        "--check-identity", action="store_true", help="Probe actual benchmark installs"
    )
    parser.add_argument(
        "--require-tree-aware", action="store_true", help="Reject historical diagnostic behavior"
    )
    parser.add_argument("action", choices=("source", "cli", "server", "benchmark"))
    parser.add_argument("arguments", nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if args.require_tree_aware and (not args.check_identity or args.repository):
        parser.error("--require-tree-aware requires --check-identity and both archive variants")
    try:
        selected = sources(
            Path(__file__).resolve().parents[1],
            args.package,
            repository_only=args.repository,
            check_identity=args.check_identity,
            require_tree_aware=args.require_tree_aware,
        )
    except (EvidenceError, OSError, subprocess.TimeoutExpired) as error:
        parser.exit(
            2,
            f"Server source unavailable: {error}. "
            "See the installed mcpServerSource or use --repository for historical package metadata.\n",
        )
    source = selected["repository_url"] if args.repository else selected["tree_url"]
    if not args.repository and selected.get("build_diagnostics") == BuildDiagnostics.LEGACY:
        print(
            "This historical server reports the tree ID as a commit. Use --repository for commit diagnostics.",
            file=sys.stderr,
        )
    if args.action == "source":
        print(source)
        return 0
    uvx = shutil.which("uvx")
    require(bool(uvx), "Install uvx to run the server or CLI")
    if args.action == "benchmark":
        uv = shutil.which("uv") if args.check_identity else None
        require(not args.check_identity or bool(uv), "Install uv to check installed build identity")
        print(json.dumps(benchmark(selected, uvx, uv), indent=2))
        return 0
    entry = "unity-mcp" if args.action == "cli" else "mcp-for-unity"
    return subprocess.call(command(uvx, source, entry, args.arguments))


if __name__ == "__main__":
    raise SystemExit(main())

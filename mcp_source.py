#!/usr/bin/env python3
"""
Generic helper to switch the MCP for Unity package source in a Unity project's
Packages/manifest.json.  This is useful for switching between upstream and local repos while working on the MCP.

Usage:
  python mcp_source.py [--manifest /abs/path/to/manifest.json] [--repo /abs/path/to/unity-mcp] [--choice 1|2|3|4]

Choices:
  1) Upstream main (CoplayDev/unity-mcp)
  2) Upstream beta (CoplayDev/unity-mcp#beta)
  3) Your remote current branch (derived from `origin` and current branch)
  4) Local repo workspace (file: URL to MCPForUnity in your checkout)
"""

from __future__ import annotations

import argparse
import json
import os
import pathlib
import subprocess
import sys
import tempfile

PKG_NAME = "com.ykh09242.unity-mcp"
UPSTREAM_PKG_NAME = "com.coplaydev.unity-mcp"
BRIDGE_SUBPATH = "MCPForUnity"


def git_program() -> str:
    # A bare name lets Windows start a git.exe in the current directory, which can be the
    # target Unity project, before PATH. A relative PATH entry does the same on any platform.
    name = "git.exe" if os.name == "nt" else "git"
    search_path = os.environ.get("PATH", os.defpath if os.name == "posix" else "")
    for entry in search_path.split(os.pathsep):
        program = pathlib.Path(entry, name)
        if pathlib.Path(entry).is_absolute() and program.is_file() and os.access(program, os.X_OK):
            return str(program)
    raise FileNotFoundError("Git was not found on a fully qualified PATH entry.")


def run_git(repo: pathlib.Path, *args: str, env: dict[str, str] | None = None) -> str:
    result = subprocess.run(
        [git_program(), "-C", str(repo), *args], capture_output=True, encoding="utf-8", env=env
    )
    if result.returncode != 0:
        raise RuntimeError(result.stderr.strip() or f"git {' '.join(args)} failed")
    return result.stdout.strip()


def normalize_origin_to_https(url: str) -> str:
    """Map common SSH origin forms to https for Unity's git URL scheme."""
    if url.startswith("git@github.com:"):
        owner_repo = url.split(":", 1)[1]
        if owner_repo.endswith(".git"):
            owner_repo = owner_repo[:-4]
        return f"https://github.com/{owner_repo}.git"
    # already https or file: etc.
    return url


def detect_repo_root(explicit: str | None) -> pathlib.Path:
    if explicit:
        return pathlib.Path(explicit).resolve()
    # Prefer the git toplevel from the script's directory
    here = pathlib.Path(__file__).resolve().parent
    try:
        top = run_git(here, "rev-parse", "--show-toplevel")
        return pathlib.Path(top)
    except Exception:
        return here


def detect_revision(repo: pathlib.Path) -> tuple[str, bool]:
    branch = run_git(repo, "rev-parse", "--abbrev-ref", "HEAD")
    # Detached HEAD must pin the checkout, not the remote's default HEAD.
    if branch == "HEAD":
        return run_git(repo, "rev-parse", "--verify", "HEAD"), True
    return branch, False


def detect_origin(repo: pathlib.Path) -> str:
    # Keep the configured origin in the Unity manifest. Git applies any local
    # transport rewrites itself while resolving the published revision.
    url = run_git(repo, "config", "--get", "remote.origin.url")
    return normalize_origin_to_https(url)


def find_manifest(explicit: str | None) -> pathlib.Path:
    if explicit:
        return pathlib.Path(explicit).resolve()
    # Walk up from CWD looking for Packages/manifest.json
    cur = pathlib.Path.cwd().resolve()
    for parent in [cur, *cur.parents]:
        candidate = parent / "Packages" / "manifest.json"
        if candidate.exists():
            return candidate
    raise FileNotFoundError(
        "Could not find Packages/manifest.json from current directory. Use --manifest to specify a path."
    )


def write_json(path: pathlib.Path, data: dict, original: bytes) -> None:
    # Replace the manifest in one step so an interrupted write never leaves partial JSON.
    fd, temporary = tempfile.mkstemp(prefix=".manifest-", suffix=".json", dir=path.parent)
    try:
        # Keep the manifest's UTF-8 byte order mark, or its absence.
        bom = original.startswith(b"\xef\xbb\xbf")
        with os.fdopen(fd, "w", encoding="utf-8-sig" if bom else "utf-8", newline="\n") as f:
            json.dump(data, f, indent=2)
            f.write("\n")
        # Preserve the mode, but never restore or overwrite a manifest edited during lookup.
        os.chmod(temporary, path.stat().st_mode & 0o7777)
        if path.read_bytes() != original:
            raise ValueError(
                "The manifest changed during package selection. Retry with the current file."
            )
        os.replace(temporary, path)
    finally:
        pathlib.Path(temporary).unlink(missing_ok=True)


def is_local_origin(origin: str) -> bool:
    if origin.lower().startswith("file:") or pathlib.PureWindowsPath(origin).is_absolute():
        return True
    # Git recognizes host:path syntax only when the colon precedes the first separator.
    prefix, colon, _ = origin.partition(":")
    return not colon or "/" in prefix or "\\" in prefix or bool(pathlib.Path(origin).drive)


def build_options(repo_root: pathlib.Path, branch: str | None, origin_https: str | None):
    upstream_main = "https://github.com/CoplayDev/unity-mcp.git?path=/MCPForUnity#main"
    upstream_beta = "https://github.com/CoplayDev/unity-mcp.git?path=/MCPForUnity#beta"
    if origin_https and is_local_origin(origin_https):
        # The upstream fallback already includes its path and revision.
        remote_label = "[3] Upstream main (local origin)"
        remote_source = upstream_main
    elif origin_https and branch:
        remote_label = f"[3] Remote {branch}"
        remote_source = f"{origin_https}?path=/{BRIDGE_SUBPATH}#{branch}"
    else:
        remote_label = "[3] Remote (unavailable: origin or revision missing)"
        remote_source = None
    return [
        ("[1] Upstream main", upstream_main),
        ("[2] Upstream beta", upstream_beta),
        (remote_label, remote_source),
        (f"[4] Local {branch or 'workspace'}", f"file:{(repo_root / BRIDGE_SUBPATH).as_posix()}"),
    ]


def parse_args() -> argparse.Namespace:
    p = argparse.ArgumentParser(description="Switch MCP for Unity package source")
    p.add_argument("--manifest", help="Path to Packages/manifest.json")
    p.add_argument("--repo", help="Path to unity-mcp repo root (for local file option)")
    p.add_argument("--choice", choices=["1", "2", "3", "4"], help="Pick option non-interactively")
    return p.parse_args()


def inspection_environment(
    repo: pathlib.Path, scratch: pathlib.Path, expected: str
) -> tuple[pathlib.Path, dict[str, str]]:
    """Keep Git's transport context while isolating fetched objects and common metadata."""
    env = {
        **os.environ,
        "GIT_DIR": str(scratch),
        "GIT_COMMON_DIR": str(scratch),
        "GIT_OBJECT_DIRECTORY": str(scratch / "objects"),
    }
    env.pop("GIT_WORK_TREE", None)
    try:
        git_dir = run_git(repo, "rev-parse", "--absolute-git-dir")
    except RuntimeError:
        # Upstream choices also work when the caller has no Git repository.
        object_format = "sha256" if len(expected) == 64 else "sha1"
        run_git(scratch, "init", "--bare", "--quiet", f"--object-format={object_format}", env=env)
        return scratch, env

    object_format = run_git(repo, "rev-parse", "--show-object-format")
    run_git(scratch, "init", "--bare", "--quiet", f"--object-format={object_format}", env=env)
    # Git reads the original config by reference, including conditional files.
    # The worktree extension is resolved before Git expands include.path.
    config_path = run_git(repo, "rev-parse", "--path-format=absolute", "--git-path", "config")
    config_args = ("config", "--file", str(scratch / "config"))
    run_git(scratch, *config_args, "--add", "include.path", config_path, env=env)
    worktree_config = run_git(
        repo, "config", "--type=bool", "--default=false", "--get", "extensions.worktreeConfig"
    )
    if worktree_config == "true":
        run_git(scratch, *config_args, "extensions.worktreeConfig", "true", env=env)
    objects = run_git(repo, "rev-parse", "--path-format=absolute", "--git-path", "objects")
    (scratch / "objects/info/alternates").write_bytes((objects + "\n").encode("utf-8"))
    env["GIT_DIR"] = git_dir
    return repo, env


def remote_declaration(repo: pathlib.Path, source: str, package_path: str, detached: bool) -> str:
    remote, revision = source.rsplit(f"?path=/{BRIDGE_SUBPATH}#", 1)
    ref = revision if detached else f"refs/heads/{revision}"
    expected = revision
    if not detached:
        try:
            advertised = run_git(repo, "ls-remote", "--exit-code", "--refs", "--", remote, ref)
        except RuntimeError:
            raise ValueError("Git could not read the selected remote branch.") from None
        expected, _, advertised_ref = advertised.partition("\t")
        if advertised_ref != ref:
            raise ValueError(f"The remote did not advertise the selected branch {revision}.")
        try:
            return run_git(
                repo,
                "show",
                f"{expected}:{package_path}",
                env={**os.environ, "GIT_NO_LAZY_FETCH": "1"},
            )
        except RuntimeError:
            pass  # An untracked remote tip may be absent from the local object store.

    # Keep Git in the original checkout so transport configuration (including
    # worktree and conditional includes) is evaluated just as for ls-remote.
    with tempfile.TemporaryDirectory(prefix="mcp-source-") as directory:
        scratch = pathlib.Path(directory)
        repo, env = inspection_environment(repo, scratch, expected)
        # A temporary remote.<name>.url could activate includeIf.hasconfig
        # rewrites absent from ls-remote. Fetch with the original operand.
        try:
            run_git(
                repo,
                "fetch",
                "--quiet",
                "--no-tags",
                "--no-prune",
                "--refmap=",
                "--no-write-fetch-head",
                "--no-auto-maintenance",
                "--no-write-commit-graph",
                "--no-recurse-submodules",
                "--depth=1",
                "--filter=blob:none",
                # A local detached SHA must actually be served by the remote.
                *(["--refetch"] if detached else []),
                "--",
                remote,
                ref,
                env=env,
            )
            if (
                not detached
                and run_git(repo, "ls-remote", "--exit-code", "--refs", "--", remote, ref)
                != advertised
            ):
                raise ValueError(
                    "The selected remote revision changed during inspection. Retry the switch."
                )
            return run_git(repo, "show", f"{expected}:{package_path}", env=env)
        except RuntimeError:
            # Remote helper diagnostics can contain rewritten transport URLs.
            raise ValueError("Git could not fetch or read the selected remote revision.") from None


def selected_package_name(repo: pathlib.Path, source: str, detached: bool) -> str:
    package_path = f"{BRIDGE_SUBPATH}/package.json"
    if source.startswith("file:"):
        declaration = (repo / package_path).read_text(encoding="utf-8-sig")
    else:
        declaration = remote_declaration(repo, source, package_path, detached)
    metadata = json.loads(declaration.removeprefix("\ufeff"))
    name = metadata.get("name") if isinstance(metadata, dict) else None
    if name not in (PKG_NAME, UPSTREAM_PKG_NAME):
        raise ValueError(f"{package_path} does not declare a supported MCP package name.")
    return name


def main() -> None:
    args = parse_args()
    try:
        repo_root = detect_repo_root(args.repo)
    except Exception as e:
        print(f"Error: {e}", file=sys.stderr)
        sys.exit(1)

    # Only the current remote choice requires Git metadata.
    try:
        branch, detached = detect_revision(repo_root)
    except (RuntimeError, OSError):
        branch, detached = None, False
    try:
        origin = detect_origin(repo_root)
    except (RuntimeError, OSError):
        origin = None

    options = build_options(repo_root, branch, origin)

    try:
        manifest_path = find_manifest(args.manifest)
    except Exception as e:
        print(f"Error: {e}", file=sys.stderr)
        sys.exit(1)

    print("Select MCP package source by number:")
    for label, _ in options:
        print(label)

    if args.choice:
        choice = args.choice
    else:
        choice = input("Enter 1-4: ").strip()

    if choice not in {"1", "2", "3", "4"}:
        print("Invalid selection.", file=sys.stderr)
        sys.exit(1)

    idx = int(choice) - 1
    _, chosen = options[idx]
    if chosen is None:
        print(
            "Error: Remote source requires an origin and a checked-out revision.", file=sys.stderr
        )
        sys.exit(1)

    try:
        original = manifest_path.read_bytes()
        data = json.loads(original.decode("utf-8-sig"))
        if not isinstance(data, dict) or not isinstance(data.get("dependencies"), dict):
            raise ValueError("Expected an object with a dependencies object.")
        testables = data.get("testables", [])
        if not isinstance(testables, list) or not all(isinstance(name, str) for name in testables):
            raise ValueError("Expected testables to be an array of package names.")
    except (OSError, ValueError) as error:
        print(f"Invalid manifest: {error}", file=sys.stderr)
        sys.exit(1)
    deps = data["dependencies"]
    package_names = {PKG_NAME, UPSTREAM_PKG_NAME}
    if not package_names.intersection(deps):
        print(f"Error: '{PKG_NAME}' not found in manifest dependencies.", file=sys.stderr)
        sys.exit(1)

    try:
        remote_detached = (
            choice == "3" and detached and origin is not None and not is_local_origin(origin)
        )
        selected_name = selected_package_name(repo_root, chosen, remote_detached)
    except (OSError, RuntimeError, ValueError) as error:
        print(f"Error: cannot determine the selected package identity: {error}", file=sys.stderr)
        sys.exit(1)
    print(f"\nUpdating {selected_name} → {chosen}")
    for name in package_names:
        deps.pop(name, None)
    deps[selected_name] = chosen
    data["dependencies"] = deps
    if "testables" in data:
        data["testables"] = list(
            dict.fromkeys(
                selected_name if name in package_names else name for name in data["testables"]
            )
        )
    try:
        write_json(manifest_path, data, original)
    except (OSError, ValueError) as error:
        print(f"Error: cannot update manifest: {error}", file=sys.stderr)
        sys.exit(1)
    print(f"Done. Wrote to: {manifest_path}")
    print("Tip: In Unity, open Package Manager and Refresh to re-resolve packages.")


if __name__ == "__main__":
    main()

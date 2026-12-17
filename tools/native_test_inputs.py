"""Versioned native test selections and receipts for owned, reusable QA inputs."""

from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import tempfile

_EXCLUDED = {"obj", ".git", "__pycache__"}


def checked_path(path):
    path = Path(path).absolute()
    for part in (path, *path.parents):
        if part.is_symlink() or (hasattr(part, "is_junction") and part.is_junction()):
            raise ValueError("Linked QA inputs are prohibited")
    return path.resolve()


def digest(path):
    checked_path(path)
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def tree_files(root, *, excluded_roots=()):
    root = checked_path(root)
    if not root.is_dir():
        raise ValueError("QA input directory is missing")
    result = {}

    def fail(error):
        raise error

    for directory, names, files in os.walk(root, onerror=fail):
        names[:] = sorted(
            name
            for name in names
            if name not in _EXCLUDED
            and not (name == "bin" and Path(directory).name == "ScriptDiagnosticsHost~")
            and not name.startswith(".env")
            and (Path(directory) / name).relative_to(root).as_posix() not in excluded_roots
        )
        for name in names:
            checked_path(Path(directory) / name)
        for name in sorted(files):
            if name.startswith(".env") or Path(name).suffix.lower() in {
                ".key",
                ".pem",
                ".pfx",
                ".p12",
            }:
                continue
            path = Path(directory) / name
            result[path.relative_to(root).as_posix()] = digest(path)
    return result


def _execution_filter(methods: list[str]) -> str:
    """Factor validated literal methods into one exact NUnit name expression."""

    def factor(names: list[str]) -> str:
        # Branches preserve sorted order, so their extremes share the full prefix.
        first, last = names[0], names[-1]
        prefix_length = 0
        for left, right in zip(first, last):
            if left != right:
                break
            prefix_length += 1
        prefix = first[:prefix_length]
        branches: dict[str, list[str]] = {}
        terminal = False
        for name in names:
            tail = name[len(prefix) :]
            if tail:
                branches.setdefault(tail[0], []).append(tail)
            else:
                terminal = True
        alternatives = [factor(branch) for branch in branches.values()]
        if terminal:
            alternatives.append("")
        suffix = "|".join(alternatives)
        if len(alternatives) > 1:
            suffix = "(?:" + suffix + ")"
        return re.escape(prefix) + suffix

    # NUnit constructs a Regex for each name match. One factored expression avoids
    # repeating both the common prefixes and the traversal for each method filter.
    return r"\A" + factor(sorted(methods)) + r"(?:\([\s\S]*\))?\z"


def load_selection(path, groups, platform):
    raw = checked_path(path).read_bytes()
    manifest = json.loads(raw)
    if manifest.get("schema_version") != 1 or not isinstance(manifest.get("groups"), dict):
        raise ValueError("Unsupported native group manifest")
    if not groups or len(groups) != len(set(groups)):
        raise ValueError("Choose nonempty, distinct native groups")
    required = []
    exclusions = {}
    requires_graphics = False
    for name in groups:
        group = manifest["groups"].get(name)
        if not isinstance(group, dict):
            raise ValueError("Unknown native group: " + name)
        if type(group.get("disruptive")) is not bool:
            raise ValueError("Group must declare whether it is disruptive")
        if group["disruptive"] and len(groups) != 1:
            raise ValueError("A disruptive group requires a separate launch")
        graphics = group.get("requires_graphics", False)
        if type(graphics) is not bool:
            raise ValueError("Graphics requirement must be a boolean")
        requires_graphics |= graphics
        excluded = group.get("platform_exclusions")
        if not isinstance(excluded, dict) or any(
            not isinstance(v, str) or not v for v in excluded.values()
        ):
            raise ValueError("Platform exclusions require explicit reasons")
        exclusions[name] = excluded
        if platform in excluded:
            raise ValueError("Excluded native group " + name + ": " + excluded[platform])
        methods = group.get("methods")
        if (
            not isinstance(methods, list)
            or not methods
            or any(not isinstance(method, str) for method in methods)
            or len(methods) != len(set(methods))
        ):
            raise ValueError("Group requires a nonempty distinct method inventory")
        for method in methods:
            if (
                not isinstance(method, str)
                or "." not in method
                or not all(p.isidentifier() for p in method.split("."))
            ):
                raise ValueError("Expected a fully qualified native test method")
            if method not in required:
                required.append(method)
    return {
        "groups": list(groups),
        "required": required,
        "filter": ";".join(required),
        "executionFilter": _execution_filter(required),
        "requiresGraphics": requires_graphics,
        "manifestSha256": hashlib.sha256(raw).hexdigest(),
        "platform": platform,
        "platformExclusions": exclusions,
    }


def capture_inputs(output, prep, editor):
    output = checked_path(output)
    project = checked_path(prep["projectAbsolute"])
    if not project.is_relative_to(output) or project == output:
        raise ValueError("Project must belong to its QA output")
    return {
        "schema_version": 1,
        "source": json.loads((output / "source.json").read_text(encoding="utf-8")),
        "editor": {
            "path": str(checked_path(editor)),
            "sha256": digest(editor),
            "version": prep["unityVersion"],
        },
        "files": tree_files(
            output / "snapshot",
            excluded_roots={
                (project / name).relative_to(output / "snapshot").as_posix()
                for name in ("Library", "Temp", "Logs", "ProjectSettings", "UserSettings")
            },
        ),
    }


def verify_inputs(output, prep, editor, expected):
    actual = capture_inputs(output, prep, editor)
    # Unity may create absent metadata/lock files on first import. Existing ones remain guarded.
    actual["files"] = {
        k: v
        for k, v in actual["files"].items()
        if k in expected["files"]
        or (not k.endswith(".meta") and not k.endswith("/packages-lock.json"))
    }
    if actual != expected:
        raise ValueError(
            "QA source, prepared inputs, packages or Editor changed; refresh before launching"
        )


def refresh_plan(old, new, target, *, exclude=(), update_snapshot=False):
    old, new, target = (checked_path(p) for p in (old, new, target))
    previous, incoming = tree_files(old), tree_files(new)
    plan = []

    # A private stage supplies both destinations. Share inventories only within
    # this preflight, never across the independent before and after receipts.
    def check_destination(root, relative, changed):
        destination = checked_path(root / relative)
        if not destination.is_relative_to(root):
            raise ValueError("Refresh target escaped owned root")
        if not destination.is_file():
            ancestor = destination.parent
            while ancestor != root and not ancestor.exists():
                ancestor = ancestor.parent
            if destination.exists() or not ancestor.is_dir():
                raise ValueError("Refresh conflicts with a file or directory: " + relative)
            current = None
        else:
            current = digest(destination)
        if current != previous.get(relative):
            raise ValueError("Refresh conflicts with a changed or unowned file: " + relative)
        if changed:
            plan.append(
                (
                    new / relative if relative in incoming else None,
                    destination,
                    incoming.get(relative),
                    current,
                )
            )

    for relative in sorted(previous.keys() | incoming.keys()):
        changed = previous.get(relative) != incoming.get(relative)
        if relative not in exclude:
            check_destination(target, relative, changed)
        if update_snapshot and changed:
            check_destination(old, relative, True)
    return plan


def verify_destination(destination, previous):
    checked_path(destination)
    if previous is None:
        if not destination.exists():
            return
    elif destination.is_file() and digest(destination) == previous:
        return
    raise ValueError(f"Refresh conflict at publication: {destination.name}")


def apply_refresh(plan):
    for source, destination, checksum, previous in plan:
        if source is None:
            verify_destination(destination, previous)
            destination.unlink()
            continue
        destination.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.NamedTemporaryFile(
            dir=destination.parent, prefix=".qa-", delete=False
        ) as stream:
            temporary = Path(stream.name)
            try:
                with source.open("rb") as incoming:
                    while chunk := incoming.read(65536):
                        stream.write(chunk)
            except BaseException:
                stream.close()
                temporary.unlink(missing_ok=True)
                raise
        try:
            if digest(temporary) != checksum:
                raise ValueError("Staged source changed during refresh")
            verify_destination(destination, previous)
            temporary.replace(destination)
        finally:
            temporary.unlink(missing_ok=True)


def refresh_tree(old, new, target):
    apply_refresh(refresh_plan(old, new, target))


@contextmanager
def operation_lock(output):
    path = checked_path(output / ".qa-operation.lock")
    with path.open("xb") as stream:
        stream.write(str(os.getpid()).encode("ascii"))
    try:
        yield
    finally:
        path.unlink()

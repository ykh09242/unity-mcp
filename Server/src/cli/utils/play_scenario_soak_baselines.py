"""Immutable references to explicitly selected successful saved Player soaks."""

from contextlib import contextmanager, suppress
from dataclasses import dataclass
from datetime import datetime, timezone
from hashlib import sha256
import os
from pathlib import Path
import stat
import tempfile
import time
from typing import Final, Iterator, Literal, assert_never

from pydantic import JsonValue

from cli.utils.play_scenario_soak import JOURNAL_LIMIT, parse_soak_json, read_soak_bytes
from cli.utils.play_scenario_soak_baseline_models import (
    BaselineEntry,
    BaselineEvent,
    BaselineFile,
    BaselinePin,
    BaselineRegistry,
)
from cli.utils.play_scenario_soak_compare_evidence import (
    SavedSoak,
    read_saved_soak,
    require_compatible,
)

REGISTRY_LIMIT: Final = 2 * 1024 * 1024
REQUIRED_FILES: Final = (
    "request.json",
    "definition.json",
    "process.json",
    "run.json",
    "soak.json",
    "client-soak.json",
    "iterations.jsonl",
)


class BaselineError(ValueError):
    """A registry or referenced evidence cannot safely establish a baseline."""


def registry_path(selected: Path) -> Path:
    """An explicitly selected existing directory uses its baselines.json file."""
    _unlinked(selected)
    path = (selected / "baselines.json" if selected.is_dir() else selected).absolute()
    _unlinked(path)
    if path.exists() and not path.is_file():
        raise BaselineError("Select a regular baseline registry file")
    return path


def _unlinked(path: Path) -> None:
    for ancestor in (path, *path.parents):
        if ancestor.exists() or ancestor.is_symlink():
            metadata = ancestor.lstat()
            if ancestor.is_symlink() or getattr(metadata, "st_file_attributes", 0) & getattr(
                stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400
            ):
                raise BaselineError("Registry and evidence paths must have unlinked ancestors")


@dataclass(frozen=True)
class _RegistrySnapshot:
    path: Path
    encoded: bytes | None
    registry: BaselineRegistry


def _snapshot(selected: Path, *, allow_missing: bool = False) -> _RegistrySnapshot:
    """Bind the parsed event history to one file selection and the bytes it came from."""
    path = registry_path(selected)
    try:
        if allow_missing and not path.exists():
            return _RegistrySnapshot(path, None, BaselineRegistry())
        encoded = read_soak_bytes(path, REGISTRY_LIMIT)
        raw = parse_soak_json(encoded)
        if set(raw) != set(BaselineRegistry.model_fields):
            raise BaselineError("Registry fields disagree with schema version 1")
        if type(raw["schema_version"]) is not int or raw["schema_version"] != 1:
            raise BaselineError("Registry schema version must be integer 1")
        _require_depth(raw)
        return _RegistrySnapshot(path, encoded, BaselineRegistry.model_validate(raw))
    except (OSError, ValueError, RecursionError) as exc:
        raise BaselineError(f"Invalid baseline registry: {str(exc)[:512]}") from exc


def read_registry(selected: Path) -> BaselineRegistry:
    return _snapshot(selected).registry


def _require_depth(raw: JsonValue) -> None:
    """Keep the JSON nesting bound identical to the Editor registry reader."""
    pending = [(raw, 0)]
    while pending:
        value, depth = pending.pop()
        if depth >= 16 and isinstance(value, (dict, list)):
            raise BaselineError("Registry JSON nesting exceeds its bound")
        match value:
            case dict():
                pending.extend((child, depth + 1) for child in value.values())
            case list():
                pending.extend((child, depth + 1) for child in value)
            case str() | int() | float() | bool() | None:
                pass
            case unreachable:
                assert_never(unreachable)


def _known(history: SavedSoak) -> None:
    environment = history.environment.environment
    if environment is None:
        raise BaselineError("Baseline selection requires a recorded schema-1 environment")
    environment.require_budget_support()
    if require_compatible(history, history):
        raise BaselineError("Baseline selection requires all environment fields to be known")


def _capture(directory: Path, name: str) -> tuple[BaselineEntry, SavedSoak]:
    _unlinked(directory)
    # The Editor reader requires this text to equal .NET Path.GetFullPath, which collapses
    # '..' and drops a trailing Windows dot. Path.absolute() keeps both.
    root = Path(os.path.abspath(directory))
    captured = {}
    saved = read_saved_soak(root, file_digests=captured)
    _known(saved)
    retained = saved.report["soak"]["retained_report_files"]
    names = sorted((*REQUIRED_FILES, *retained))
    if sorted(captured) != names:
        raise BaselineError("Admitted files do not match the required baseline manifest")
    files = [BaselineFile(name=filename, sha256=captured[filename]) for filename in names]
    digest = sha256(
        "".join(item.name + ":" + item.sha256 + "\n" for item in files).encode()
    ).hexdigest()
    return BaselineEntry(
        name=name,
        directory=str(root),
        snapshot_file=str(root / "soak.json"),
        registered_utc=datetime.now(timezone.utc).isoformat(),
        evidence_sha256=digest,
        files=files,
        provenance=saved.provenance(),
    ), saved


def validate_entry(entry: BaselineEntry) -> SavedSoak:
    """Re-admit evidence and compare its immutable manifest before every use."""
    current, saved = _capture(Path(entry.directory), entry.name)
    if (
        current.evidence_sha256 != entry.evidence_sha256
        or current.files != entry.files
        or current.provenance != entry.provenance
        # An entry written before the root was collapsed keeps its spelling.
        or current.snapshot_file != os.path.abspath(entry.snapshot_file)
    ):
        raise BaselineError(f"Registered baseline evidence changed: {entry.name}")
    return saved


@contextmanager
def _locked(path: Path) -> Iterator[None]:
    """Serialize cooperating writers; never recover or remove another writer's lock."""
    lock = path.with_name(path.name + ".lock")
    deadline = time.monotonic() + 5
    while True:
        try:
            descriptor = os.open(lock, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
            break
        except FileExistsError as exc:
            if time.monotonic() >= deadline:
                raise BaselineError(
                    "Registry is locked; inspect the explicit sidecar lock before retrying"
                ) from exc
            time.sleep(0.02)
    try:
        with os.fdopen(descriptor, "w") as stream:
            stream.write(str(os.getpid()))
        yield
    finally:
        lock.unlink()


def _persist(path: Path, registry: BaselineRegistry, before: bytes | None) -> None:
    encoded = registry.model_dump_json(indent=2).encode() + b"\n"
    if len(encoded) > REGISTRY_LIMIT:
        raise BaselineError("Baseline registry exceeds its byte bound")
    stream = tempfile.NamedTemporaryFile(dir=path.parent, prefix=path.name + ".", delete=False)
    temporary = Path(stream.name)
    try:
        stream.write(encoded)
        stream.flush()
        os.fsync(stream.fileno())
        stream.close()
        _unlinked(path)
        observed = read_soak_bytes(path, REGISTRY_LIMIT) if path.exists() else None
        if observed != before:
            raise BaselineError("Registry changed outside its writer lock; refusing a lost update")
        os.replace(temporary, path)
    except BaseException:
        with suppress(OSError):
            stream.close()
        with suppress(OSError):
            temporary.unlink(missing_ok=True)
        raise


def update_registry(
    snapshot: _RegistrySnapshot, event: BaselineEvent, entry: BaselineEntry | None = None
) -> BaselineRegistry:
    """Never rebase a user's decision onto different bytes with the same revision."""
    path, registry = snapshot.path, snapshot.registry
    _unlinked(path)
    if not path.parent.is_dir():
        raise BaselineError("Select an existing registry parent directory")
    with _locked(path):
        _unlinked(path)
        before = read_soak_bytes(path, REGISTRY_LIMIT) if path.exists() else None
        if before != snapshot.encoded or event.revision != registry.revision + 1:
            raise BaselineError(
                "Registry revision changed; reload and retry the explicit operation"
            )
        entries = registry.entries + ([entry] if entry is not None else [])
        updated = BaselineRegistry(
            revision=event.revision,
            entries=entries,
            pins=[BaselinePin(name=name) for name in event.pins],
            history=[*registry.history, event],
        )
        referenced = next(item for item in updated.entries if item.name == event.name)
        validate_entry(referenced)
        _persist(path, updated, before)
        return updated


def register_baseline(selected: Path, name: str, directory: Path) -> BaselineRegistry:
    """Register a unique name without copying, changing or replacing evidence."""
    entry, _ = _capture(directory, name)
    snapshot = _snapshot(selected, allow_missing=True)
    registry = snapshot.registry
    pins = [pin.name for pin in registry.pins]
    event = BaselineEvent(
        revision=registry.revision + 1,
        action="register",
        name=name,
        previous_pins=pins,
        pins=pins,
        at_utc=entry.registered_utc,
        reason="Explicit saved soak registration",
    )
    return update_registry(snapshot, event, entry)


def set_baseline_pin(selected: Path, name: str, change: tuple[bool, str]) -> BaselineRegistry:
    """Pin or unpin one immutable name, retaining the supplied reason and prior pins."""
    snapshot = _snapshot(selected)
    registry = snapshot.registry
    entry = next((entry for entry in registry.entries if entry.name == name), None)
    if entry is None:
        raise BaselineError(f"Unknown baseline: {name}")
    validate_entry(entry)
    previous = [pin.name for pin in registry.pins]
    pinned, reason = change
    # The Editor reader bounds this text in UTF-16 units and refuses the whole file. The
    # model keeps its code-point bound so that a registry written before this check loads.
    if len(reason.encode("utf-16-le", errors="surrogatepass")) // 2 > 512:
        raise BaselineError("Reason must be at most 512 UTF-16 units")
    if (name in previous) == pinned:
        raise BaselineError("Pin state is already the requested value")
    pins = sorted([*previous, name]) if pinned else [item for item in previous if item != name]
    action: Literal["pin", "unpin"] = "pin" if pinned else "unpin"
    event = BaselineEvent(
        revision=registry.revision + 1,
        action=action,
        name=name,
        previous_pins=previous,
        pins=pins,
        at_utc=datetime.now(timezone.utc).isoformat(),
        reason=reason,
    )
    return update_registry(snapshot, event)


def select_baseline(selected: Path, candidate: Path, name: str | None = None) -> BaselineEntry:
    return select_baseline_evidence(selected, candidate, name)[0]


def select_baseline_evidence(
    selected: Path, candidate: Path, name: str | None = None
) -> tuple[BaselineEntry, SavedSoak, SavedSoak]:
    """Choose one compatible pinned reference; ambiguous or unknown conditions fail."""
    registry = read_registry(selected)
    right = read_saved_soak(candidate)
    _known(right)
    pinned = {pin.name for pin in registry.pins}
    choices = [
        entry
        for entry in registry.entries
        if entry.name in pinned and (name is None or entry.name == name)
    ]
    compatible = []
    for entry in choices:
        left = validate_entry(entry)
        try:
            unknown = require_compatible(left, right)
        except ValueError:
            continue
        if not unknown:
            compatible.append((entry, left, right))
    if len(compatible) != 1:
        raise BaselineError("Select exactly one compatible pinned baseline by name")
    return compatible[0]

"""Guarded publication of a report pair with rollback and crash-safe ownership."""

from contextlib import suppress
import hashlib
import json
import os
from pathlib import Path
import stat
import tempfile
from uuid import uuid4

from cli.utils.play_scenario_analysis_io import read_bytes, safe_local_path
from models.play_scenario_limits import DEFINITION_BYTES
from core.file_lock import file_lock

COMPLETION_MANIFEST = "report.complete.json"
REPORT_EXPORT_GUARD = ".mcp-report-export.guard"
_EXPORT_MARKER = ".mcp-report-export.lock"
_RESERVED_NAMES = {COMPLETION_MANIFEST, REPORT_EXPORT_GUARD, _EXPORT_MARKER}


def read_player_definition(path: Path, reader=read_bytes) -> bytes:
    # The launcher hashes the UTF-8 bytes before appending its one platform newline.
    data = reader(path, DEFINITION_BYTES + 2)
    if data.endswith(b"\r\n"):
        data = data[:-2]
    elif data.endswith(b"\n"):
        data = data[:-1]
    if len(data) > DEFINITION_BYTES:
        raise ValueError("Frozen scenario definition exceeds its byte bound")
    return data


def _valid_report_name(name: str) -> bool:
    return (
        Path(name).name == name
        and name not in ("", ".", "..")
        and name.rstrip(" .").casefold() not in _RESERVED_NAMES
    )


def _identity(path: Path) -> tuple[int, int, int, int] | None:
    safe_local_path(path)
    try:
        info = path.stat(follow_symlinks=False)
    except FileNotFoundError:
        return None
    if not stat.S_ISREG(info.st_mode):
        raise ValueError(f"Report target is not a regular file: {path.name}")
    return info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns


def _publication_marker(path: Path) -> os.stat_result | None:
    try:
        info = safe_local_path(path).lstat()
    except FileNotFoundError:
        return None
    if not stat.S_ISDIR(info.st_mode):
        raise OSError(
            f"Legacy report publication lock at {path}. "
            "Verify that older exporters have stopped before recovering this directory."
        )
    return info


def _check_publication(directory: Path) -> None:
    marker = directory / _EXPORT_MARKER
    if _publication_marker(marker) is None:
        return
    # A crashed writer can leave the marker, while the OS releases its guard.
    try:
        with file_lock(
            safe_local_path(directory / REPORT_EXPORT_GUARD), wait=False, read_only=True
        ):
            pass
    except BlockingIOError as error:
        raise OSError("Report publication is in progress") from error
    except FileNotFoundError as error:
        raise OSError(f"Report publication guard is missing for {marker}") from error


def preflight_report_output(directory: Path, names: tuple[str, ...]) -> Path:
    """Check final entries and writability before starting expensive native work."""
    directory = safe_local_path(directory)
    _check_publication(directory)
    for name in names:
        if not _valid_report_name(name):
            raise ValueError("Report names must be plain, unreserved filenames")
        _identity(directory / name)
    _identity(directory / COMPLETION_MANIFEST)
    directory.mkdir(parents=True, exist_ok=True)
    safe_local_path(directory)
    descriptor, probe = tempfile.mkstemp(prefix=".mcp-write-check-", dir=directory)
    try:
        os.close(descriptor)
    except BaseException:
        with suppress(OSError, ValueError):
            safe_local_path(Path(probe)).unlink(missing_ok=True)
        raise
    safe_local_path(Path(probe)).unlink()
    return directory


def publish_reports(
    directory: Path,
    reports: dict[str, bytes],
    *,
    preserved: dict[str, bytes] | None = None,
    require_absent: tuple[str, ...] = (),
) -> None:
    """Serialize writers and restore the previous pair if staging or publication fails.

    A recovery failure retains the unique stage, including any original files. The
    completion manifest is published last. Concurrent readers must use
    read_completed_reports, which rejects incomplete or changed generations.
    """
    preserved = preserved or {}
    if reports.keys() & preserved.keys():
        raise ValueError("Duplicate report name")
    directory = preflight_report_output(directory, tuple(reports) + tuple(preserved))
    manifest = {
        "schema_version": 1,
        "generation": uuid4().hex,
        "files": {
            name: hashlib.sha256(data).hexdigest()
            for name, data in {**reports, **preserved}.items()
        },
    }
    reports = {
        **reports,
        COMPLETION_MANIFEST: (json.dumps(manifest, sort_keys=True) + "\n").encode("utf-8"),
    }
    marker = safe_local_path(directory / _EXPORT_MARKER)
    guard = safe_local_path(directory / REPORT_EXPORT_GUARD)
    # Leave the guard in place so all processes lock the same inode. The
    # marker directory keeps older clients out until this transaction ends.
    with file_lock(guard, wait=False):
        try:
            marker.mkdir()
        except FileExistsError:
            _publication_marker(marker)
            with os.scandir(marker) as entries:
                if next(entries, None) is not None:
                    raise OSError(f"Report publication marker is not empty: {marker}")
        marker_info = safe_local_path(marker).lstat()
        stage = None
        keep_recovery = False
        try:
            stage = Path(tempfile.mkdtemp(prefix=".mcp-report-", dir=directory))
            before = {name: _identity(directory / name) for name in reports}
            if any(before[name] is not None for name in require_absent):
                raise OSError("Native report appeared while preparing export")
            for name, content in reports.items():
                if safe_local_path(stage / name).write_bytes(content) != len(content):
                    raise OSError("Incomplete staged report write")
            for name in reports:
                if _identity(directory / name) != before[name]:
                    raise OSError("Report changed while preparing export")
            moved: list[str] = []
            published: dict[str, tuple[int, int, int, int] | None] = {}
            try:
                # Withdraw completion first and all old members before any new member.
                # Fixed filenames can temporarily be absent, but never form a mixed pair.
                for name in (
                    COMPLETION_MANIFEST,
                    *(key for key in reports if key != COMPLETION_MANIFEST),
                ):
                    target = safe_local_path(directory / name)
                    if _identity(target) != before[name]:
                        raise OSError("Report changed before publication")
                    if before[name] is not None:
                        os.replace(target, safe_local_path(stage / (name + ".previous")))
                        moved.append(name)
                for name in reports:
                    target = safe_local_path(directory / name)
                    if _identity(target) is not None:
                        raise OSError("Report target was recreated during publication")
                    if name == COMPLETION_MANIFEST:
                        for retained, content in preserved.items():
                            with safe_local_path(directory / retained).open("rb") as native:
                                if native.read(len(content) + 1) != content:
                                    raise OSError("Native report changed during publication")
                    os.replace(safe_local_path(stage / name), target)
                    published[name] = _identity(target)
            except BaseException:
                try:
                    for name in reversed(tuple(reports)):
                        target = safe_local_path(directory / name)
                        if name in published:
                            if _identity(target) != published[name]:
                                raise OSError("Published report was changed by another writer")
                            target.unlink()
                    for name in (
                        *[key for key in reports if key != COMPLETION_MANIFEST],
                        COMPLETION_MANIFEST,
                    ):
                        target = safe_local_path(directory / name)
                        if name in moved:
                            if _identity(target) is not None:
                                raise OSError("Report target was recreated during rollback")
                            os.replace(safe_local_path(stage / (name + ".previous")), target)
                except (OSError, ValueError) as recovery_error:
                    keep_recovery = True
                    raise OSError(
                        f"Report rollback failed; original files retained at {stage}"
                    ) from recovery_error
                raise
        finally:
            if stage is not None and not keep_recovery:
                # Delete only exact entries this transaction created, never recurse.
                for name in reports:
                    for owned in (stage / name, stage / (name + ".previous")):
                        safe_local_path(owned).unlink(missing_ok=True)
                safe_local_path(stage).rmdir()
            current = _publication_marker(marker)
            if current is not None and os.path.samestat(marker_info, current):
                marker.rmdir()


def read_completed_reports(directory: Path) -> dict[str, bytes]:
    """Read one verified generation, raising OSError while publication is incomplete."""
    directory = safe_local_path(directory)
    marker = safe_local_path(directory / COMPLETION_MANIFEST)
    _check_publication(directory)
    _identity(marker)
    content = marker.read_bytes()
    try:
        manifest = json.loads(content)
        if manifest.get("schema_version") != 1 or not manifest.get("generation"):
            raise ValueError("Invalid report completion manifest")
        files = manifest["files"]
        if not isinstance(files, dict) or not files:
            raise ValueError("Empty report completion manifest")
        result = {}
        for name, digest in files.items():
            if not _valid_report_name(name):
                raise ValueError("Invalid report name")
            path = safe_local_path(directory / name)
            _identity(path)
            data = path.read_bytes()
            if hashlib.sha256(data).hexdigest() != digest:
                raise OSError("Report content differs from the completed generation")
            result[name] = data
    except (KeyError, TypeError, AttributeError, ValueError) as exc:
        raise OSError("Invalid report completion manifest") from exc
    _check_publication(directory)
    if marker.read_bytes() != content:
        raise OSError("Report generation changed while reading; retry")
    return result

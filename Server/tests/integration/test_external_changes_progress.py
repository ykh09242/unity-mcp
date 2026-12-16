"""Budgeted scans eventually cover all files and detect identity/content changes."""

from tests.timing import watchdog_timeout

import os
import pytest
from services.state import external_changes_scanner as module


@pytest.fixture
def scanner(tmp_path, monkeypatch):
    monkeypatch.setattr(module, "_in_pytest", lambda: False)
    monkeypatch.setattr(module.config, "http_remote_hosted", False)
    scanner = module.ExternalChangesScanner(scan_interval_ms=0, max_entries=5, max_scan_seconds=10)
    scanner.set_project_root("owned", str(tmp_path))
    yield scanner
    scanner.close()


def write(path, content="old", stamp=1000000000):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(content, encoding="utf-8")
    os.utime(path, ns=(stamp, stamp))


def advance(scanner, count=60):
    results = [scanner.update_and_get("owned") for _ in range(count)]
    return any(result["external_changes_dirty"] for result in results)


def test_budget_exhaustion_does_not_restart_at_the_same_directory(scanner, tmp_path):
    for directory in ("Assets", "ProjectSettings", "Packages"):
        for index in range(20):
            write(tmp_path / directory / f"{index}.txt")
    assert not advance(scanner)
    write(tmp_path / "Assets/19.txt", "changed", 2000000000)
    assert advance(scanner), "A finite tree must be covered across bounded calls"


@pytest.mark.parametrize(
    "operation", ["delete", "rename", "same-stamp-content", "older-than-future"]
)
def test_path_and_content_changes_do_not_depend_on_global_max_mtime(scanner, tmp_path, operation):
    target = tmp_path / "Assets/selected.txt"
    write(target)
    if operation == "older-than-future":
        write(tmp_path / "Assets/future.txt", stamp=9000000000)
    assert not advance(scanner)
    if operation == "delete":
        target.unlink()
    elif operation == "rename":
        target.rename(target.with_name("renamed.txt"))
    else:
        write(target, "new", 2000000000 if operation == "older-than-future" else 1000000000)
    assert advance(scanner)


def test_clear_cannot_acknowledge_a_newer_same_timestamp_change(scanner, tmp_path):
    target = tmp_path / "Assets/selected.txt"
    write(target)
    advance(scanner)
    write(target, "one", 2000000000)
    advance(scanner)
    snapshot = scanner.capture_dirty_state("owned")
    write(target, "two", 2000000000)
    advance(scanner)
    assert not scanner.clear_dirty("owned", expected=snapshot)
    assert scanner.update_and_get("owned")["external_changes_dirty"]


def test_partial_scan_exposes_incomplete_coverage_and_close_releases_handles(scanner, tmp_path):
    write(tmp_path / "Assets/large.bin", "x" * 262144)
    scanner._max_scan_bytes = 65536
    result = scanner.update_and_get("owned")
    assert result["external_changes_scan_complete"] is False
    cursor = scanner._states["owned"].cursor
    assert cursor.bytes_read <= 65536
    scanner.close()
    assert cursor.iterator.gi_frame is None


def test_finite_large_file_completes_across_byte_budgets(scanner, tmp_path):
    write(tmp_path / "Assets/large.bin", "x" * 262144)
    scanner._max_scan_bytes = 65536
    results = [scanner.update_and_get("owned") for _ in range(10)]
    assert any(result["external_changes_scan_complete"] for result in results)
    assert all(not result["external_changes_dirty"] for result in results)


def test_same_timestamp_manifest_edit_retargets_local_dependency(scanner, tmp_path):
    import json

    write(tmp_path / "LocalA/file.cs")
    write(tmp_path / "LocalB/file.cs")
    manifest = tmp_path / "Packages/manifest.json"
    write(manifest, json.dumps({"dependencies": {"local": "file:../LocalA"}}))
    advance(scanner)
    write(manifest, json.dumps({"dependencies": {"local": "file:../LocalB"}}))
    assert advance(scanner)
    scanner.clear_dirty("owned")
    write(tmp_path / "LocalB/file.cs", "new", 3000000000)
    assert advance(scanner)


def test_project_switch_during_manifest_read_releases_retired_cursor(
    scanner, tmp_path, monkeypatch
):
    from concurrent.futures import ThreadPoolExecutor
    from threading import Event

    write(tmp_path / "Assets/large.bin", "x" * 262144)
    old = scanner._states["owned"]
    entered, release = Event(), Event()

    def manifest(*args):
        entered.set()
        assert release.wait(watchdog_timeout())
        return []

    monkeypatch.setattr(scanner, "_resolve_manifest_extra_roots", manifest)
    with ThreadPoolExecutor(max_workers=1) as executor:
        future = executor.submit(scanner.update_and_get, "owned")
        assert entered.wait(watchdog_timeout())
        scanner.set_project_root("owned", str(tmp_path / "Other"))
        release.set()
        future.result(timeout=watchdog_timeout())
    assert old.cursor is None or old.cursor.iterator.gi_frame is None


def test_walk_releases_handles_between_every_slice(tmp_path):
    from services.state.external_changes_walk import ScanCursor

    folder = tmp_path / "Assets"
    path = folder / "large"
    write(path, "a" * 256)
    cursor = ScanCursor([folder])
    for _ in range(50):
        cursor.advance(1, 16, lambda: False)
        if cursor.complete:
            break
        renamed = folder.with_name("moved")
        folder.rename(renamed)
        renamed.rename(folder)
        # Check that the suspended generator retained no open file.
        frame = cursor.iterator
        while getattr(frame, "gi_frame", None):
            stream = frame.gi_frame.f_locals.get("stream")
            assert stream is None or stream.closed
            frame = frame.gi_yieldfrom
    assert cursor.complete and cursor.count == 2 and not cursor.limited


def test_directory_exhaustion_is_distinct(scanner, tmp_path, monkeypatch):
    from services.state import external_changes_walk as walk

    assert walk.MAX_DIRECTORIES > 20000
    monkeypatch.setattr(walk, "MAX_DIRECTORIES", 2)
    write(tmp_path / "Assets/a/b/file")
    advance(scanner, 5)
    state = scanner._states["owned"]
    assert state.scan_limited_reason == "directory_count_limit"
    assert not state.scan_complete


@pytest.mark.asyncio
async def test_routine_delay_yields_to_admission_and_cancel_keeps_coverage(
    scanner, tmp_path, monkeypatch
):
    import threading
    from services.state import external_changes_walk as walk

    write(tmp_path / "Assets/file")
    advance(scanner, 3)
    st = scanner._states["owned"]
    assert st.scan_complete
    st.routine_delay_ms = 60000
    write(tmp_path / "Assets/file", "new")
    assert not (await scanner.update_and_get_async("owned"))["external_changes_dirty"]
    stop = threading.Event()
    previous = walk.ScanCursor.advance

    def cancel(cursor, *args):
        stop.set()
        previous(cursor, *args)

    with monkeypatch.context() as patch:
        patch.setattr(walk.ScanCursor, "advance", cancel)
        assert scanner._scan_lock.acquire(blocking=False)
        scanner._run_update_locked("owned", stop, True)
    assert st.scan_complete and st.cursor is None and st.last_scan_unix_ms is None
    st.last_scan_unix_ms = module._now_unix_ms()
    with module.force_external_scan():
        result = await scanner.update_and_get_async("owned")
    assert result["external_changes_dirty"]


@pytest.mark.parametrize("interrupt", ["manifest", "publication"])
def test_cancellation_does_not_revoke_or_invent_completed_coverage(
    scanner, tmp_path, monkeypatch, interrupt
):
    import threading
    from services.state import external_changes_walk as walk

    write(tmp_path / "Assets/file")
    stop = threading.Event()
    if interrupt == "manifest":
        advance(scanner, 3)
        stop.set()
    else:
        original = walk.ScanCursor.advance

        def cancel_after(cursor, *args):
            original(cursor, *args)
            assert cursor.complete
            stop.set()

        monkeypatch.setattr(walk.ScanCursor, "advance", cancel_after)
    state = scanner._states["owned"]
    fingerprint = state.fingerprint
    assert scanner._scan_lock.acquire(blocking=False)
    scanner._run_update_locked("owned", stop, True)
    assert state.fingerprint == fingerprint
    assert bool(state.scan_complete) == (interrupt == "manifest")
    assert state.last_scan_unix_ms is None


@pytest.mark.asyncio
async def test_admission_survives_an_unavailable_observation_and_a_busy_scan_lock(
    scanner, tmp_path
):
    import asyncio

    write(tmp_path / "Assets/file")
    advance(scanner, 3)
    state = scanner._states["owned"]
    state.routine_delay_ms = 60_000
    request = module.ScanRequest()
    with module.force_external_scan(request):
        pass
    assert request.pending
    write(tmp_path / "Assets/file", "new")
    scanner._scan_lock.acquire()
    try:
        with module.force_external_scan(request):
            task = asyncio.create_task(scanner.update_and_get_async("owned"))
        await asyncio.sleep(0)
        assert not task.done()
    finally:
        scanner._scan_lock.release()
    assert (await task)["external_changes_dirty"] and not request.pending


def test_resuming_a_replaced_parent_does_not_merge_trees(tmp_path):
    from services.state.external_changes_walk import ScanCursor

    path = tmp_path / "Assets" / "file"
    write(path)
    scan = ScanCursor([path.parent])
    scan.advance(1, 100, lambda: False)
    path.parent.rename(tmp_path / "old")
    write(path, "new")
    scan.advance(10, 100, lambda: False)
    assert scan.complete and scan.limited and scan.limit_reason == "directory_changed"


def test_directory_slice_expiry_resumes_without_revoking_coverage(tmp_path):
    from services.state.external_changes_walk import ScanCursor

    folder = tmp_path / "Assets"
    for index in range(141):
        write(folder / str(index))
    cursor = ScanCursor([folder])
    checks = iter([False, True])
    cursor.advance(1, 100, lambda: next(checks, True))
    assert not cursor.limited and not cursor.complete
    cursor.advance(1000, 10000, lambda: False)
    assert cursor.complete and not cursor.limited and cursor.count == 142


@pytest.mark.parametrize("directory", [True, False])
def test_exact_case_is_part_of_file_and_directory_identity(scanner, tmp_path, directory):
    path = tmp_path / "Assets" / "Case"
    if directory:
        path.mkdir(parents=True)
    else:
        write(path)
    assert not advance(scanner, 5)
    path.rename(path.with_name("hop")).rename(path.with_name("case"))
    assert advance(scanner, 5)

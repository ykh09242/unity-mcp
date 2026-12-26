"""Offline scope archival preserves history and makes interruption recoverable."""

from contextlib import closing
import gc
import importlib.util
import json
from pathlib import Path
import sqlite3
import os
import subprocess
import sys

import pytest

from services.reference_graph.queries import GraphQueries
from services.reference_graph.restart import open_workspace
from services.reference_graph.store import Edge, GraphScope, GraphStore
from services.reference_graph.storage_budget import StorageBudgetError
from tests.timing import ChildWatchdog


def _maintenance():
    assert importlib.util.find_spec("services.reference_graph.maintenance"), (
        "Reference graph scopes need an explicit inspect/archive maintenance entry point"
    )
    from services.reference_graph import maintenance

    return maintenance


def _seed(root, editor):
    scope = GraphScope("owner", editor, "project")
    workspace = open_workspace(root, scope)
    workspace.set_policy(
        {"exclude": ["Assets/Private/**"]}, expected_version=workspace.policy()["version"]
    )
    workspace.store.put_declaration("saved", "owner", Edge("target", "manual"), expected_version=0)
    with workspace.store._connect(write=True) as db:
        db.execute("UPDATE graph_admission SET ready=1 WHERE id=1")
    snapshot = GraphQueries(workspace.store).snapshot()["snapshot"]["id"]
    del workspace
    gc.collect()
    return scope, snapshot


def _count(root):
    with closing(sqlite3.connect(root / ".storage.sqlite")) as db:
        return db.execute("SELECT count(*) FROM scopes").fetchone()[0]


def test_turnover_archival_recovers_quota_and_preserves_policies_and_history(tmp_path, monkeypatch):
    maintenance = _maintenance()
    root = tmp_path / "state"
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_STORAGE_MAX_USER_SCOPES", "2")
    old, snapshot = _seed(root, "old")
    retained, retained_snapshot = _seed(root, "retained")
    with pytest.raises(StorageBudgetError):
        GraphStore.open(root, GraphScope("owner", "new", "project"))
    gc.collect()
    unknown = root / "operator-notes.txt"
    unknown.write_text("preserve", encoding="utf-8")
    before = (root / (old.key + ".sqlite")).read_bytes()
    destination = tmp_path / "archive"
    report = maintenance.archive_scope(root, old.key, destination, all_servers_stopped=True)
    assert report["outcome"] == "dry_run"
    assert report["scope"] == old.key
    assert report["evidence"]["graph_snapshots"] == 1
    assert report["policy"]["exclusion_count"] == 1
    assert report["policy"]["dependent_scopes"] == 1
    assert not destination.exists()
    assert _count(root) == 2
    result = maintenance.archive_scope(
        root, old.key, destination, all_servers_stopped=True, apply=True
    )
    assert result["outcome"] == "archived"
    assert _count(root) == 1
    assert (destination / (old.key + ".sqlite")).read_bytes() == before
    assert unknown.read_text(encoding="utf-8") == "preserve"
    with closing(sqlite3.connect(destination / (old.key + ".sqlite"))) as db:
        assert db.execute("SELECT id FROM graph_snapshots").fetchone()[0] == snapshot
        assert (
            "Assets/Private/**"
            in db.execute("SELECT value FROM graph_state WHERE key='policy'").fetchone()[0]
        )
    current = open_workspace(root, GraphScope("owner", "new", "project"))
    assert current.restart_policy_pending
    keep = GraphStore.open(root, retained)
    assert GraphQueries(keep).diff(retained_snapshot, retained_snapshot)["changes"] == []
    assert keep.query("owner")["edges"][0]["target"] == "target"
    assert open_workspace(root, retained).policy()["exclude"] == ["Assets/Private/**"]


def test_live_store_refused_and_last_handle_releases_ownership(tmp_path):
    maintenance = _maintenance()
    scope, _ = _seed(tmp_path / "state", "one")
    first = GraphStore.open(tmp_path / "state", scope)
    second = GraphStore.open(tmp_path / "state", scope)
    del first
    gc.collect()
    with pytest.raises(ValueError, match="live"):
        maintenance.archive_scope(
            tmp_path / "state",
            scope.key,
            tmp_path / "archive",
            all_servers_stopped=True,
            apply=True,
        )
    assert second.query("owner")["edges"][0]["target"] == "target"
    del second
    gc.collect()
    assert (
        maintenance.archive_scope(
            tmp_path / "state",
            scope.key,
            tmp_path / "archive",
            all_servers_stopped=True,
            apply=True,
        )["outcome"]
        == "archived"
    )


def test_last_policy_archive_requires_explicit_recovery_in_new_scope(tmp_path):
    maintenance = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "one")
    maintenance.archive_scope(
        root, scope.key, tmp_path / "archive", all_servers_stopped=True, apply=True
    )
    workspace = open_workspace(root, GraphScope("owner", "new", "project"))
    assert workspace.restart_policy_pending
    with pytest.raises(StorageBudgetError, match="archived"):
        GraphStore.open(root, scope)


@pytest.mark.parametrize("scope", ["../escape", "A" * 64, "a" * 64 + ".sqlite"])
def test_ambiguous_scope_input_is_rejected_without_changes(tmp_path, scope):
    maintenance = _maintenance()
    root = tmp_path / "state"
    _seed(root, "one")
    with pytest.raises(ValueError):
        maintenance.archive_scope(
            root, scope, tmp_path / "archive", all_servers_stopped=True, apply=True
        )
    assert _count(root) == 1
    assert not (tmp_path / "archive").exists()


@pytest.mark.parametrize(
    "manifest_written,kind",
    [
        (False, "foreign"),
        (False, "prefix"),
        (False, "with_final"),
        (True, "foreign"),
        (True, "prefix"),
    ],
)
def test_pending_partial_requires_manifest_and_matching_bytes(
    tmp_path, monkeypatch, manifest_written, kind
):
    m = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "pending")
    source = root / (scope.key + ".sqlite")
    original = source.read_bytes()
    destination = tmp_path / "archive"

    def run():
        return m.archive_scope(root, scope.key, destination, all_servers_stopped=True, apply=True)

    write = m._write_new

    def interrupted(*args):
        raise OSError("interrupted")

    def stop(path, value, **kwargs):
        if path == destination / m.MANIFEST:
            interrupted()
        return write(path, value, **kwargs)

    with monkeypatch.context() as injected:
        if manifest_written:
            injected.setattr(m, "_copy_file", interrupted)
        else:
            injected.setattr(m, "_write_new", stop)
        with pytest.raises(OSError, match="interrupted"):
            run()
    partial = destination / (source.name + ".partial")
    content = original[:120] if kind == "prefix" else b"operator file"
    partial.write_bytes(content)
    if kind == "with_final":
        (destination / source.name).write_bytes(original)
    if not manifest_written or kind == "foreign":
        with pytest.raises(ValueError, match="partial"):
            run()
        assert partial.read_bytes() == content and source.read_bytes() == original
        assert (root / m.ARCHIVE_PENDING).exists()
        with closing(sqlite3.connect(root / ".storage.sqlite")) as db:
            assert db.execute("SELECT count(*) FROM scopes").fetchone()[0] == 1
        partial.unlink()
    assert run()["outcome"] == "archived"
    assert (destination / source.name).read_bytes() == original


def test_archive_requires_explicit_offline_assertion_and_outside_destination(tmp_path):
    maintenance = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "one")
    with pytest.raises(ValueError, match="stopped"):
        maintenance.archive_scope(root, scope.key, tmp_path / "archive", apply=True)
    with pytest.raises(ValueError, match="outside"):
        maintenance.archive_scope(
            root, scope.key, root / "archive", all_servers_stopped=True, apply=True
        )
    assert _count(root) == 1


@pytest.mark.parametrize("failure", ["copy", "remove", "ledger", "receipt"])
def test_interrupted_archive_blocks_open_then_retry_preserves_exact_bytes(
    tmp_path, monkeypatch, failure
):
    maintenance = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "one")
    source = root / (scope.key + ".sqlite")
    original = source.read_bytes()
    archive = tmp_path / "archive"
    original_unlink = Path.unlink
    original_release = maintenance._release_reservation
    with monkeypatch.context() as injected:
        if failure == "copy":

            def copy_failure(*_args):
                with closing(sqlite3.connect(root / ".storage.sqlite")) as db:
                    assert db.execute("SELECT count(*) FROM scopes").fetchone()[0] == 1
                    assert db.execute("SELECT count(*) FROM archived_scopes").fetchone()[0] == 0
                raise OSError("injected full volume")

            injected.setattr(maintenance, "_copy_file", copy_failure)
        elif failure == "remove":

            def remove_failure(path, *args, **kwargs):
                original_unlink(path, *args, **kwargs)
                if path == source:
                    raise OSError("injected interruption after source removal")

            injected.setattr(Path, "unlink", remove_failure)
        elif failure == "ledger":

            def ledger_failure(*_args):
                raise sqlite3.OperationalError("injected ledger failure")

            injected.setattr(maintenance, "_release_reservation", ledger_failure)
        else:

            def receipt_failure(*args):
                original_release(*args)
                raise OSError("injected interruption after ledger commit")

            injected.setattr(maintenance, "_release_reservation", receipt_failure)
        with pytest.raises((OSError, sqlite3.DatabaseError)):
            maintenance.archive_scope(
                root, scope.key, archive, all_servers_stopped=True, apply=True
            )
    assert _count(root) == (0 if failure == "receipt" else 1)
    with pytest.raises(StorageBudgetError, match="incomplete"):
        GraphStore.open(root, GraphScope("owner", "new", "project"))
    gc.collect()
    report = maintenance.archive_scope(root, scope.key, archive, all_servers_stopped=True)
    assert report["outcome"] == "recovery_required"
    assert (
        maintenance.archive_scope(root, scope.key, archive, all_servers_stopped=True, apply=True)[
            "outcome"
        ]
        == "archived"
    )
    assert (archive / source.name).read_bytes() == original
    assert _count(root) == 0
    assert (
        maintenance.archive_scope(root, scope.key, archive, all_servers_stopped=True, apply=True)[
            "outcome"
        ]
        == "already_archived"
    )
    assert _count(root) == 0


def test_hardlinked_scope_and_destination_are_rejected(tmp_path):
    maintenance = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "one")
    source = root / (scope.key + ".sqlite")
    alias = tmp_path / "alias.sqlite"
    os.link(source, alias)
    with pytest.raises(ValueError, match="regular"):
        maintenance.archive_scope(
            root, scope.key, tmp_path / "archive", all_servers_stopped=True, apply=True
        )
    assert source.exists() and alias.exists()
    assert _count(root) == 1


def test_current_worker_lease_is_refused_without_a_process_marker(tmp_path):
    maintenance = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "one")
    with closing(sqlite3.connect(root / (scope.key + ".sqlite"))) as db, db:
        db.execute("INSERT INTO graph_worker VALUES (1,'legacy-worker',9999999999)")
    with pytest.raises(ValueError, match="live worker"):
        maintenance.archive_scope(
            root, scope.key, tmp_path / "archive", all_servers_stopped=True, apply=True
        )
    assert _count(root) == 1


def test_cli_inspection_is_bounded_json_and_does_not_emit_stored_payloads(tmp_path, capsys):
    maintenance = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "one")
    args = [
        "inspect",
        "--directory",
        str(root),
        "--scope",
        scope.key,
        "--destination",
        str(tmp_path / "archive"),
        "--all-servers-stopped",
    ]
    assert maintenance.main(args) == 0
    output = capsys.readouterr().out
    assert json.loads(output)["outcome"] == "dry_run"
    assert "Assets/Private" not in output
    assert len(output) < 8192
    assert maintenance.main([*args, "--apply"]) == 1
    assert json.loads(capsys.readouterr().out)["success"] is False


def test_real_process_crash_releases_live_lock_and_incomplete_copy_resumes(tmp_path):
    maintenance = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "one")
    code = """
import os, sys
from pathlib import Path
from services.reference_graph import maintenance
original = maintenance._copy_file
def interrupted(*args):
    original(*args)
    os._exit(23)
maintenance._copy_file = interrupted
maintenance.archive_scope(Path(sys.argv[1]), sys.argv[2], Path(sys.argv[3]),
                          all_servers_stopped=True, apply=True)
"""
    archive = tmp_path / "archive"
    environment = {**os.environ, "PYTHONPATH": str(Path(__file__).parents[1] / "src")}
    result = subprocess.run(
        [sys.executable, "-c", code, str(root), scope.key, str(archive)],
        env=environment,
        capture_output=True,
        text=True,
        check=False,
        timeout=30,
    )
    assert result.returncode == 23, result.stderr
    assert (root / (scope.key + ".sqlite")).exists()
    assert (
        maintenance.archive_scope(root, scope.key, archive, all_servers_stopped=True, apply=True)[
            "outcome"
        ]
        == "archived"
    )


def _environment():
    return {**os.environ, "PYTHONPATH": str(Path(__file__).parents[1] / "src")}


def test_other_process_live_ownership_refuses_archive_until_process_exit(tmp_path):
    maintenance = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "one")
    ready = tmp_path / "ready"
    code = """
import os, sys
from pathlib import Path
from services.reference_graph.store import GraphStore, GraphScope
store = GraphStore.open(Path(sys.argv[1]), GraphScope('owner','one','project'))
Path(sys.argv[2]).write_text('ready')
sys.stdin.readline()
os._exit(23)
"""
    watchdog = ChildWatchdog()
    child = subprocess.Popen(
        [sys.executable, "-c", code, str(root), str(ready)],
        env=_environment(),
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    try:
        watchdog.wait_for_marker(ready, child, "live graph ownership")
        with pytest.raises(ValueError, match="live"):
            maintenance.archive_scope(
                root, scope.key, tmp_path / "archive", all_servers_stopped=True, apply=True
            )
        assert _count(root) == 1
    finally:
        watchdog.finish(child, "stop\n")
    assert child.returncode == 23
    assert (
        maintenance.archive_scope(
            root, scope.key, tmp_path / "archive", all_servers_stopped=True, apply=True
        )["outcome"]
        == "archived"
    )


def test_new_opener_waits_for_maintenance_gate_then_uses_reclaimed_quota(tmp_path, monkeypatch):
    maintenance = _maintenance()
    root = tmp_path / "state"
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_STORAGE_MAX_USER_SCOPES", "1")
    scope, _ = _seed(root, "one")
    ready = tmp_path / "attempting"
    code = """
import sys
from pathlib import Path
from services.reference_graph.store import GraphStore, GraphScope
Path(sys.argv[2]).write_text('attempting')
store = GraphStore.open(Path(sys.argv[1]), GraphScope('owner','new','project'))
print(store.status()['backend'])
"""
    watchdog = ChildWatchdog()
    original = maintenance._copy_file
    children = []

    def raced_copy(*args):
        if not children:
            child = subprocess.Popen(
                [sys.executable, "-c", code, str(root), str(ready)],
                env=_environment(),
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                text=True,
            )
            children.append(child)
            watchdog.wait_for_marker(ready, child, "concurrent graph opener")
            assert child.poll() is None
        original(*args)

    monkeypatch.setattr(maintenance, "_copy_file", raced_copy)
    result = None
    try:
        maintenance.archive_scope(
            root, scope.key, tmp_path / "archive", all_servers_stopped=True, apply=True
        )
    finally:
        if children:
            result = watchdog.finish(children[0])
    assert result is not None, "The archive never reached its first copy"
    output, errors = result
    assert children[0].returncode == 0, errors
    assert output.strip() == "sqlite"
    assert _count(root) == 1
    assert not (root / (scope.key + ".sqlite")).exists()


def test_unknown_files_and_lock_inodes_are_preserved(tmp_path):
    maintenance = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "one")
    extra = root / (scope.key + ".sqlite.user-backup")
    extra.write_bytes(b"history")
    locks = [
        root / ".storage.lock",
        root / (scope.key + ".sqlite.lock"),
        root / (scope.key + ".policy.lock"),
    ]
    before = {path: path.stat().st_ino for path in locks}
    maintenance.archive_scope(
        root, scope.key, tmp_path / "archive", all_servers_stopped=True, apply=True
    )
    assert {path: path.stat().st_ino for path in locks} == before
    assert extra.read_bytes() == b"history"


def test_tampered_recovery_path_never_removes_external_file(tmp_path, monkeypatch):
    maintenance = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "one")
    with monkeypatch.context() as injected:

        def fail_copy(*_args):
            raise OSError("injected")

        injected.setattr(maintenance, "_copy_file", fail_copy)
        with pytest.raises(OSError):
            maintenance.archive_scope(
                root, scope.key, tmp_path / "archive", all_servers_stopped=True, apply=True
            )
    pending = root / ".archive-pending.json"
    manifest = json.loads(pending.read_text(encoding="utf-8"))
    manifest["files"][0]["name"] = "../victim"
    pending.write_text(json.dumps(manifest), encoding="utf-8")
    victim = tmp_path / "victim"
    victim.write_bytes(b"history")
    with pytest.raises(ValueError, match="filenames"):
        maintenance.archive_scope(
            root, scope.key, tmp_path / "archive", all_servers_stopped=True, apply=True
        )
    assert victim.read_bytes() == b"history"
    assert _count(root) == 1


def test_source_changed_after_copy_is_never_removed(tmp_path, monkeypatch):
    maintenance = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "one")
    original = maintenance._copy_file

    def changed_copy(source, destination, record):
        original(source, destination, record)
        with source.open("ab") as stream:
            stream.write(b"changed")

    monkeypatch.setattr(maintenance, "_copy_file", changed_copy)
    with pytest.raises(ValueError, match="does not match"):
        maintenance.archive_scope(
            root, scope.key, tmp_path / "archive", all_servers_stopped=True, apply=True
        )
    assert (root / (scope.key + ".sqlite")).read_bytes().endswith(b"changed")
    assert _count(root) == 1


def test_list_paging_excludes_unknown_reservations_and_cli_parser_errors_are_json(tmp_path, capsys):
    maintenance = _maintenance()
    root = tmp_path / "state"
    first, _ = _seed(root, "one")
    second, _ = _seed(root, "two")
    with closing(sqlite3.connect(root / ".storage.sqlite")) as db, db:
        db.execute("INSERT INTO scopes VALUES ('notes.sqlite','',1,1,NULL)")
    result = maintenance.list_scopes(root, all_servers_stopped=True, limit=1)
    following = maintenance.list_scopes(
        root, all_servers_stopped=True, limit=1, after=result["next_after"]
    )
    assert {result["scopes"][0]["scope"], following["scopes"][0]["scope"]} == {
        first.key,
        second.key,
    }
    assert following["next_after"] is None
    assert maintenance.main(["list", "--directory", str(root), "--limit", "invalid"]) == 1
    assert json.loads(capsys.readouterr().out)["success"] is False


@pytest.mark.parametrize("interrupted", [False, True])
def test_crashed_sqlite_wal_and_shm_are_archived_without_losing_committed_rows(
    tmp_path, monkeypatch, interrupted
):
    maintenance = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "one")
    code = """
import os, sqlite3, sys
db = sqlite3.connect(sys.argv[1])
db.execute('PRAGMA journal_mode=WAL')
db.execute('PRAGMA wal_autocheckpoint=0')
db.execute('CREATE TABLE committed_history(value TEXT)')
db.execute("INSERT INTO committed_history VALUES ('retained')")
db.commit()
os._exit(23)
"""
    source = root / (scope.key + ".sqlite")
    child = subprocess.run(
        [sys.executable, "-c", code, str(source)],
        env=_environment(),
        capture_output=True,
        text=True,
        check=False,
        timeout=15,
    )
    assert child.returncode == 23, child.stderr
    assert Path(str(source) + "-wal").exists()
    assert Path(str(source) + "-shm").exists()
    if interrupted:
        destination = tmp_path / "archive"

        def run():
            return maintenance.archive_scope(
                root, scope.key, destination, all_servers_stopped=True, apply=True
            )

        def stop(*args):
            raise OSError("receipt interrupted")

        with monkeypatch.context() as patch:
            patch.setattr(maintenance, "_release_reservation", stop)
            with pytest.raises(OSError, match="receipt interrupted"):
                run()
        assert not source.exists()
        _crash_before_recovery_rename(root, scope, destination, source.name + "-wal", full=True)
        (scratch,) = root.glob(".archive-restore-*.partial")
        assert (
            source.exists()
            and scratch.read_bytes() == (destination / (source.name + "-wal")).read_bytes()
        )
        unlink = Path.unlink

        def stop_after_main(path, *args, **kwargs):
            unlink(path, *args, **kwargs)
            if path == source:
                raise OSError("interrupted after main")

        with monkeypatch.context() as patch:
            patch.setattr(Path, "unlink", stop_after_main)
            with pytest.raises(OSError, match="interrupted after main"):
                run()
        assert not source.exists() and not scratch.exists()
    result = maintenance.archive_scope(
        root, scope.key, tmp_path / "archive", all_servers_stopped=True, apply=True
    )
    assert {item["name"] for item in result["files"]} == {
        source.name,
        source.name + "-wal",
        source.name + "-shm",
    }
    archived = tmp_path / "archive" / source.name
    with closing(sqlite3.connect(archived.as_uri() + "?mode=ro", uri=True)) as db:
        assert db.execute("SELECT value FROM committed_history").fetchone()[0] == "retained"
    assert not source.exists()
    assert not Path(str(source) + "-wal").exists()


def test_linked_destination_parent_is_refused(tmp_path):
    maintenance = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "one")
    target = tmp_path / "target"
    target.mkdir()
    linked = tmp_path / "linked"
    try:
        linked.symlink_to(target, target_is_directory=True)
    except OSError:
        pytest.skip("OS account cannot create directory symlinks")
    with pytest.raises(ValueError, match="linked"):
        maintenance.archive_scope(
            root, scope.key, linked / "archive", all_servers_stopped=True, apply=True
        )
    assert not (target / "archive").exists()
    assert _count(root) == 1


@pytest.mark.parametrize("kind", ["writer", "policy"])
def test_legacy_scope_lock_refuses_archival_without_waiting(tmp_path, kind):
    maintenance = _maintenance()
    from services.reference_graph.storage_budget import file_lock

    root = tmp_path / "state"
    scope, _ = _seed(root, "one")
    lock = root / (scope.key + (".sqlite.lock" if kind == "writer" else ".policy.lock"))
    with file_lock(lock):
        with pytest.raises(ValueError, match="live writer or policy reader"):
            maintenance.archive_scope(
                root, scope.key, tmp_path / "archive", all_servers_stopped=True, apply=True
            )
    assert _count(root) == 1
    assert not (tmp_path / "archive").exists()


def test_corrupt_manifest_types_fail_as_one_json_error(tmp_path, monkeypatch, capsys):
    maintenance = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "one")
    archive = tmp_path / "archive"
    with monkeypatch.context() as injected:

        def fail_copy(*_args):
            raise OSError("injected")

        injected.setattr(maintenance, "_copy_file", fail_copy)
        with pytest.raises(OSError):
            maintenance.archive_scope(
                root, scope.key, archive, all_servers_stopped=True, apply=True
            )
    pending = root / ".archive-pending.json"
    manifest = json.loads(pending.read_text(encoding="utf-8"))
    manifest["files"][0]["name"] = ["invalid"]
    pending.write_text(json.dumps(manifest), encoding="utf-8")
    assert (
        maintenance.main(
            [
                "archive",
                "--directory",
                str(root),
                "--scope",
                scope.key,
                "--destination",
                str(archive),
                "--all-servers-stopped",
                "--apply",
            ]
        )
        == 1
    )
    assert json.loads(capsys.readouterr().out)["success"] is False
    assert _count(root) == 1


def test_directory_aliases_share_lifetime_owner_without_locking_out_same_process(tmp_path):
    code = """
import gc, sys
from pathlib import Path
from services.reference_graph.store import GraphStore, GraphScope
root = Path(sys.argv[1])
first = GraphStore.open(root, GraphScope('owner','one','project'))
(root / 'child').mkdir()
second = GraphStore.open(root / 'child' / '..', first.scope)
del first
gc.collect()
print(second.status()['backend'])
"""
    result = subprocess.run(
        [sys.executable, "-c", code, str(tmp_path / "state")],
        env=_environment(),
        capture_output=True,
        text=True,
        check=False,
        timeout=5,
    )
    assert result.returncode == 0, result.stderr
    assert result.stdout.strip() == "sqlite"


def test_copy_promotion_failure_preserves_partial_and_original_for_retry(tmp_path, monkeypatch):
    maintenance = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "one")
    source = root / (scope.key + ".sqlite")
    original = source.read_bytes()
    archive = tmp_path / "archive"
    rename = os.rename
    with monkeypatch.context() as injected:

        def fail_promotion(before, after):
            if Path(before).name == source.name + ".partial":
                raise PermissionError("injected archive rename denial")
            return rename(before, after)

        injected.setattr(os, "rename", fail_promotion)
        with pytest.raises(PermissionError):
            maintenance.archive_scope(
                root, scope.key, archive, all_servers_stopped=True, apply=True
            )
    assert source.read_bytes() == original
    assert (archive / (source.name + ".partial")).read_bytes() == original
    assert _count(root) == 1
    maintenance.archive_scope(root, scope.key, archive, all_servers_stopped=True, apply=True)
    assert (archive / source.name).read_bytes() == original
    assert _count(root) == 0


def test_ledger_transaction_failure_rolls_back_receipt_and_reservation_together(tmp_path):
    maintenance = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "one")
    with closing(sqlite3.connect(root / ".storage.sqlite")) as db, db:
        db.execute(
            "CREATE TRIGGER fail_archive BEFORE DELETE ON scopes BEGIN "
            "SELECT RAISE(ABORT,'injected ledger failure'); END"
        )
    with pytest.raises(sqlite3.DatabaseError, match="injected ledger"):
        maintenance.archive_scope(
            root, scope.key, tmp_path / "archive", all_servers_stopped=True, apply=True
        )
    assert (root / (scope.key + ".sqlite")).exists()
    assert not (tmp_path / "archive").exists()
    assert not (root / maintenance.ARCHIVE_PENDING).exists()
    with closing(sqlite3.connect(root / ".storage.sqlite")) as db, db:
        assert db.execute("SELECT count(*) FROM scopes").fetchone()[0] == 1
        assert db.execute("SELECT count(*) FROM archived_scopes").fetchone()[0] == 0
        db.execute("DROP TRIGGER fail_archive")
    assert (
        maintenance.archive_scope(
            root, scope.key, tmp_path / "archive", all_servers_stopped=True, apply=True
        )["outcome"]
        == "archived"
    )
    assert _count(root) == 0


def _crash_before_recovery_rename(root, scope, destination, filename, *, full=False):
    code = """
import os, sys
from pathlib import Path
from services.reference_graph import maintenance
if sys.argv[5]=="True":
    import sqlite3
    def full(*args):
        error=sqlite3.OperationalError("injected full ledger")
        error.sqlite_errorcode=sqlite3.SQLITE_FULL
        raise error
    maintenance._stage_receipt=full
rename = os.rename
def stop(before, after):
    if Path(after).name == sys.argv[4]:
        os._exit(43)
    rename(before, after)
os.rename = stop
maintenance.archive_scope(Path(sys.argv[1]), sys.argv[2], Path(sys.argv[3]), all_servers_stopped=True, apply=True)
"""
    result = subprocess.run(
        [
            sys.executable,
            "-B",
            "-c",
            code,
            str(root),
            scope.key,
            str(destination),
            filename,
            str(full),
        ],
        env=_environment(),
        capture_output=True,
        text=True,
        timeout=30,
        check=False,
    )
    assert result.returncode == 43, result.stderr


def test_legacy_unbound_recovery_after_original_removal(tmp_path, monkeypatch):
    from services.reference_graph.store import GraphStore

    m = _maintenance()
    root = tmp_path / "root"
    scope, _ = _seed(root, "mine")
    peer, _ = _seed(root, "peer")
    dest = tmp_path / "archive"

    def archive():
        return m.archive_scope(root, scope.key, dest, all_servers_stopped=True, apply=True)

    original = (root / (scope.key + ".sqlite")).read_bytes()

    def interrupted(*args):
        raise OSError("after removal")

    with monkeypatch.context() as patch:
        patch.setattr(m, "_release_reservation", interrupted)
        with pytest.raises(OSError, match="after removal"):
            archive()
    manifest = m._load(root / m.ARCHIVE_PENDING)
    # Reconstruct the old gate as well as the old recovery note.
    manifest.pop("directory")
    (root / m.ARCHIVE_PENDING).write_text(json.dumps(manifest), encoding="utf-8")
    note = root / (".archive-recovery-" + scope.key + ".json")
    m._write_new(note, {"manifest": manifest, "scratch": "a" * 32, "directory": None})
    assert archive()["outcome"] == "archived"
    assert (dest / (scope.key + ".sqlite")).read_bytes() == original
    assert not note.exists()
    GraphStore.open(root, peer).status()


def test_full_ledger_before_mkdir_can_resume_after_another_interruption(tmp_path, monkeypatch):
    import sqlite3
    from pathlib import Path

    m = _maintenance()
    root = tmp_path / "state"
    destination = tmp_path / "archive"
    scope, _ = _seed(root, "mine")
    peer, _ = _seed(root, "peer")

    def archive():
        return m.archive_scope(root, scope.key, destination, all_servers_stopped=True, apply=True)

    def stop(*args, **kwargs):
        raise OSError("interrupted")

    mkdir = Path.mkdir
    with monkeypatch.context() as patch:
        patch.setattr(
            Path,
            "mkdir",
            lambda self, *a, **kw: stop() if self == destination else mkdir(self, *a, **kw),
        )
        with pytest.raises(OSError, match="interrupted"):
            archive()

    def full(*args):
        error = sqlite3.OperationalError("full")
        error.sqlite_errorcode = sqlite3.SQLITE_FULL
        raise error

    with monkeypatch.context() as patch:
        patch.setattr(m, "_stage_receipt", full)
        with pytest.raises(ValueError, match="ledger"):
            archive()
    with monkeypatch.context() as patch:
        patch.setattr(m, "_copy_file", stop)
        with pytest.raises(OSError, match="interrupted"):
            archive()
    archive()
    assert not (root / m.ARCHIVE_PENDING).exists()
    from services.reference_graph.store import GraphStore

    GraphStore.open(root, peer).status()


@pytest.mark.parametrize("legacy_pending", [None, "before_manifest", "partial_copy", "removed"])
def test_full_receipt_ledger_keeps_scope_and_other_scopes_available(
    tmp_path, monkeypatch, legacy_pending
):
    maintenance = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "to-archive")
    peer, _ = _seed(root, "other")
    source = root / (scope.key + ".sqlite")
    original = source.read_bytes()
    destination = tmp_path / "archive"
    ledger = root / ".storage.sqlite"
    if legacy_pending:

        def interrupted(*args, **kwargs):
            raise OSError("receipt interrupted")

        with monkeypatch.context() as injected:
            if legacy_pending == "removed":
                injected.setattr(maintenance, "_release_reservation", interrupted)
            elif legacy_pending == "before_manifest":
                write_new = maintenance._write_new

                def stop_manifest(path, value, **kwargs):
                    if path == destination / maintenance.MANIFEST:
                        interrupted()
                    write_new(path, value, **kwargs)

                injected.setattr(maintenance, "_write_new", stop_manifest)
            else:

                def stop_copy(before, after, _record):
                    after.with_name(after.name + ".partial").write_bytes(before.read_bytes()[:120])
                    interrupted()

                injected.setattr(maintenance, "_copy_file", stop_copy)
            with pytest.raises(OSError, match="receipt interrupted"):
                maintenance.archive_scope(
                    root, scope.key, destination, all_servers_stopped=True, apply=True
                )
        assert source.exists() == (legacy_pending != "removed")
        if legacy_pending == "removed":
            assert (destination / source.name).read_bytes() == original
        (destination / "operator.txt").write_bytes(b"keep")
        assert (root / maintenance.ARCHIVE_PENDING).exists()

    cap = maintenance.LEDGER_BYTES
    with closing(sqlite3.connect(ledger, isolation_level=None)) as db:
        page_size = db.execute("PRAGMA page_size").fetchone()[0]
        # Only the synthetic filler uses a memory journal and relaxed sync.
        db.execute("PRAGMA journal_mode=MEMORY")
        db.execute("PRAGMA synchronous=OFF")
        db.execute(f"PRAGMA max_page_count={cap // page_size}")
        with pytest.raises(sqlite3.OperationalError) as full:
            for index in range(cap // 3400 + 1):
                db.execute(
                    "INSERT INTO archived_scopes VALUES (?,?,NULL,zeroblob(3400))",
                    (f"{index:064x}.sqlite", "1" * 64),
                )
        assert full.value.sqlite_errorcode == sqlite3.SQLITE_FULL

    if legacy_pending == "removed":
        # An orderly I/O failure releases its scratch. A killed process cannot
        # run finally; its persisted scratch identity must be reused every time.
        def fail_sync(_descriptor):
            raise OSError("restore write interrupted")

        with monkeypatch.context() as injected:
            injected.setattr(os, "fsync", fail_sync)
            with pytest.raises(OSError, match="restore write"):
                maintenance.archive_scope(
                    root, scope.key, destination, all_servers_stopped=True, apply=True
                )
        assert not list(root.glob(".archive-recovery-*.partial"))
        recovery_name = f".archive-recovery-{scope.key}.json"
        _crash_before_recovery_rename(root, scope, destination, recovery_name)
        (staged,) = root.glob(".archive-recovery-*.partial")
        complete = staged.read_bytes()
        staged.write_bytes(complete[:41])
        _crash_before_recovery_rename(root, scope, destination, recovery_name)
        assert list(root.glob(".archive-recovery-*.partial")) == [staged]
        assert staged.read_bytes() == complete
        staged.write_bytes(b"conflicting owner data")
        with pytest.raises(ValueError, match="metadata changed"):
            maintenance.archive_scope(
                root, scope.key, destination, all_servers_stopped=True, apply=True
            )
        assert staged.read_bytes() == b"conflicting owner data"
        staged.write_bytes(complete)

        def fail_promotion(before, after):
            if Path(after) == source:
                raise PermissionError("restore promotion interrupted")
            return rename(before, after)

        rename = os.rename
        with monkeypatch.context() as injected:
            injected.setattr(os, "rename", fail_promotion)
            with pytest.raises(PermissionError, match="restore promotion"):
                maintenance.archive_scope(
                    root, scope.key, destination, all_servers_stopped=True, apply=True
                )
        assert not list(root.glob(".archive-restore-*.partial"))
        verify = maintenance._verify

        def fail_verification(path, record):
            if path.name.startswith(".archive-restore-"):
                raise ValueError("restore verification interrupted")
            verify(path, record)

        for receiver, method, failure in [
            (maintenance, "_verify", fail_verification),
            (os, "fsync", fail_sync),
        ]:
            with monkeypatch.context() as injected:
                injected.setattr(receiver, method, failure)
                with pytest.raises((ValueError, OSError), match="restore .* interrupted"):
                    maintenance.archive_scope(
                        root, scope.key, destination, all_servers_stopped=True, apply=True
                    )
            assert not list(root.glob(".archive-restore-*.partial"))
        for _ in range(2):
            _crash_before_recovery_rename(root, scope, destination, source.name)
            assert len(list(root.glob(".archive-restore-*.partial"))) == 1
            assert (root / maintenance.ARCHIVE_PENDING).exists()
            assert not source.exists()
        scratch = next(root.glob(".archive-restore-*.partial"))
        owned = scratch.read_bytes()
        scratch.write_bytes(b"outside recovery data")
        with pytest.raises(ValueError, match="partial"):
            maintenance.archive_scope(
                root, scope.key, destination, all_servers_stopped=True, apply=True
            )
        assert scratch.read_bytes() == b"outside recovery data"
        assert (root / maintenance.ARCHIVE_PENDING).exists() and not source.exists()
        scratch.write_bytes(owned)
    with pytest.raises(ValueError, match="available ledger space"):
        maintenance.archive_scope(
            root, scope.key, destination, all_servers_stopped=True, apply=True
        )
    assert not (root / maintenance.ARCHIVE_PENDING).exists()
    assert not list(root.glob(".archive-restore-*.partial"))
    assert not list(root.glob(".archive-recovery-*.partial"))
    assert source.read_bytes() == original
    assert destination.exists() == bool(legacy_pending)
    with closing(sqlite3.connect(ledger)) as db:
        assert db.execute("SELECT count(*) FROM scopes").fetchone()[0] == 2
        assert not db.execute(
            "SELECT 1 FROM archived_scopes WHERE name=?", (source.name,)
        ).fetchone()
    keep = GraphStore.open(root, peer)
    assert keep.query("owner")["edges"][0]["target"] == "target"
    del keep
    gc.collect()
    with closing(sqlite3.connect(ledger)) as db, db:
        db.execute("DELETE FROM archived_scopes WHERE owner=?", ("1" * 64,))
    if legacy_pending == "before_manifest":
        moved = destination.rename(tmp_path / "held-original-destination")
        destination.mkdir()
        (destination / "private").write_bytes(b"owner")
        with pytest.raises(ValueError, match="existing destination"):
            maintenance.archive_scope(
                root, scope.key, destination, all_servers_stopped=True, apply=True
            )
        assert list(destination.iterdir()) == [destination / "private"]
        destination.rename(tmp_path / "operator-destination")
        moved.rename(destination)
        foreign = destination / (source.name + ".partial")
        foreign.write_bytes(b"operator file")
        with pytest.raises(ValueError, match="Unknown archive partial"):
            maintenance.archive_scope(
                root, scope.key, destination, all_servers_stopped=True, apply=True
            )
        assert not (root / maintenance.ARCHIVE_PENDING).exists()
        assert foreign.read_bytes() == b"operator file"
        foreign.unlink()
    for outcome in ("archived", "already_archived"):
        assert (
            maintenance.archive_scope(
                root, scope.key, destination, all_servers_stopped=True, apply=True
            )["outcome"]
            == outcome
        )
    assert (destination / source.name).read_bytes() == original
    if legacy_pending:
        assert (destination / "operator.txt").read_bytes() == b"keep"
    assert not list(root.glob(".archive-recovery-*"))


def test_pre_manifest_archive_never_adopts_replacement_directory(tmp_path, monkeypatch):
    m = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "mine")
    destination = tmp_path / "archive"
    source = root / (scope.key + ".sqlite")
    original = source.read_bytes()

    def run():
        return m.archive_scope(root, scope.key, destination, all_servers_stopped=True, apply=True)

    write = m._write_new

    def stop(path, value, **kwargs):
        if path == destination / m.MANIFEST:
            raise OSError("publication stopped")
        return write(path, value, **kwargs)

    with monkeypatch.context() as patch:
        patch.setattr(m, "_write_new", stop)
        with pytest.raises(OSError, match="publication stopped"):
            run()
    saved = tmp_path / "original"
    destination.rename(saved)
    destination.mkdir()
    foreign = destination / "foreign"
    foreign.write_bytes(b"keep")
    with pytest.raises(ValueError, match="destination"):
        run()
    assert source.read_bytes() == original and _count(root) == 1
    assert list(destination.iterdir()) == [foreign] and foreign.read_bytes() == b"keep"
    destination.rename(tmp_path / "replacement")
    saved.rename(destination)
    assert run()["outcome"] == "archived"
    assert (destination / source.name).read_bytes() == original


@pytest.mark.parametrize("markers", [8, 128, 600, 2048])
def test_offline_probe_releases_each_dormant_marker(tmp_path, monkeypatch, markers):
    from contextlib import contextmanager

    m = _maintenance()
    root = tmp_path / "state"
    scope, _ = _seed(root, "mine")
    for i in range(markers):
        (root / f".graph-live-{i + 10000}-{i:032x}.lock").touch()
    original = m.file_lock
    active = 0

    @contextmanager
    def counted(path, **kwargs):
        nonlocal active
        with original(path, **kwargs):
            marker = path.name.startswith(m.LIVE_PREFIX)
            active += marker
            try:
                assert active <= 1
                yield
            finally:
                active -= marker

    monkeypatch.setattr(m, "file_lock", counted)
    m.list_scopes(root, all_servers_stopped=True)
    m.archive_scope(root, scope.key, tmp_path / "archive", all_servers_stopped=True, apply=True)
    assert active == 0


def test_legacy_gate_rejects_a_manifest_without_its_verified_copy(tmp_path, monkeypatch):
    m = _maintenance()
    root, dest = tmp_path / "root", tmp_path / "out"
    scope, _ = _seed(root, "original")
    source = root / (scope.key + ".sqlite")
    original = source.read_bytes()

    def run():
        return m.archive_scope(root, scope.key, dest, all_servers_stopped=True, apply=True)

    def stop(*args):
        raise OSError("interrupted")

    with monkeypatch.context() as patch:
        patch.setattr(m, "_copy_file", stop)
        with pytest.raises(OSError, match="interrupted"):
            run()
    pending = root / m.ARCHIVE_PENDING
    manifest = m._load(pending)
    manifest.pop("directory")
    pending.write_text(json.dumps(manifest), encoding="utf-8")
    saved = tmp_path / "saved"
    dest.rename(saved)
    dest.mkdir()
    (dest / m.MANIFEST).write_bytes((saved / m.MANIFEST).read_bytes())
    with pytest.raises(ValueError, match="destination"):
        run()
    assert not (dest / source.name).exists()
    assert source.read_bytes() == original and _count(root) == 1 and pending.is_file()


def test_interrupt_between_mkdir_and_gate_preserves_originals(tmp_path, monkeypatch):
    m = _maintenance()
    root, dest = tmp_path / "root", tmp_path / "dest"
    scope, _ = _seed(root, "mine")
    source = root / (scope.key + ".sqlite")
    before = source.read_bytes()

    def run(path):
        return m.archive_scope(root, scope.key, path, all_servers_stopped=True, apply=True)

    def interrupt(*args, **kwargs):
        raise OSError("before gate")

    with monkeypatch.context() as mp:
        mp.setattr(m, "_write_new", interrupt)
        with pytest.raises(OSError, match="before gate"):
            run(dest)
    assert dest.is_dir() and not (root / m.ARCHIVE_PENDING).exists()
    with pytest.raises(ValueError, match="vacant path"):
        run(dest)
    assert source.read_bytes() == before and _count(root) == 1
    assert run(tmp_path / "retry")["outcome"] == "archived"


def test_reservation_without_database_archives_only_when_all_sidecars_absent(tmp_path):
    from services.reference_graph.storage_budget import StorageBudget

    maintenance = _maintenance()
    root, destination = tmp_path / "state", tmp_path / "archive"
    root.mkdir()
    scope = GraphScope("owner", "lost", "project")
    path = root / (scope.key + ".sqlite")
    StorageBudget(path, scope.user_id)

    def archive(apply=False):
        return maintenance.archive_scope(
            root, scope.key, destination, all_servers_stopped=True, apply=apply
        )

    assert archive()["reservation_only"]
    assert _count(root) == 1 and not destination.exists()
    for suffix in ("-wal", "-journal", "-shm"):
        orphan = Path(str(path) + suffix)
        orphan.write_bytes(b"keep")
        with pytest.raises(ValueError, match="sidecars"):
            archive(True)
        assert _count(root) == 1 and orphan.read_bytes() == b"keep"
        orphan.unlink()
    assert archive(True)["files"] == []
    assert _count(root) == 0
    assert archive(True)["outcome"] == "already_archived"
    with pytest.raises(StorageBudgetError, match="archived"):
        GraphStore.open(root, scope)

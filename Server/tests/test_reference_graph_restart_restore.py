"""Restart decisions must survive a whole-file rollback or loss of a scope."""

from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from pathlib import Path
import sqlite3
import subprocess
import sys
from threading import Barrier

import pytest

from services.reference_graph.restart import open_workspace
from services.reference_graph.storage_budget import StorageBudget
from services.reference_graph.store import GraphScope, GraphStore, RevisionConflict
from tests.timing import watchdog_timeout


def _open(root, instance, project="project"):
    return open_workspace(root, GraphScope("alice", instance, project))


def _backup(source, destination):
    with closing(sqlite3.connect(source)) as db, closing(sqlite3.connect(destination)) as copy:
        db.backup(copy)


@pytest.mark.parametrize("reverse", [False, True])
@pytest.mark.parametrize("change", ["restore", "intact", "same_policy", "legacy"])
def test_exact_policy_acknowledgement_across_scopes(tmp_path, reverse, change):
    # Two independently edited donors. One is later restored to its own v1.
    first, other = [_open(tmp_path, name) for name in ("a", "b")]
    if reverse:
        first, other = other, first
    first.set_policy({"exclude": ["Assets/Other/**"]}, expected_version=0)
    saved = tmp_path / "previous.backup"
    path, scope = first.store.path, first.store.scope
    _backup(path, saved)
    earlier = {"exclude": ["Assets/Earlier/**"]}
    first.set_policy(earlier, expected_version=1)
    other.set_policy({"exclude": ["Assets/Second/**"]}, expected_version=0)
    witness = _open(tmp_path, "clear")
    assert witness.policy()["exclude"] == ["Assets/Earlier/**", "Assets/Second/**"]
    witness.set_policy({"exclude": []}, expected_version=1)
    if change == "legacy":
        with witness.store._connect(write=True) as db:
            witness._set(db, "restart_policy_inputs", {scope.key: 2, other.store.scope.key: 1})
    if change != "intact":
        del first
        _backup(saved, path)
        restored = open_workspace(tmp_path, scope)
        replacement = earlier if change == "same_policy" else {"exclude": ["Assets/Private/**"]}
        restored.set_policy(replacement, expected_version=1)
        assert restored.policy()["version"] == 2
    current = _open(tmp_path, "current")
    current.require_restart_policy()
    expected = ["Assets/Private/**"] if change in ("restore", "legacy") else []
    # In reverse order the restored donor saw its peer before the peer's
    # edit. The independent witnesses disagree, so retain that restriction too.
    if change == "legacy" or (reverse and change == "restore"):
        expected.append("Assets/Second/**")
    assert current.policy()["exclude"] == expected
    assert current.admitted("Assets/Private/file.asset") == (not expected)
    if expected:
        current.set_policy({"exclude": []}, expected_version=1)
    next_scope = _open(tmp_path, "next")
    next_scope.require_restart_policy()
    assert next_scope.admitted("Assets/Private/file.asset")
    assert _open(tmp_path, "next").policy()["exclude"] == []


def test_oversized_history_never_publishes_partial_authority(tmp_path, monkeypatch):
    from services.reference_graph import response_budget

    first = _open(tmp_path, "first")
    first.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    second = _open(tmp_path, "second")
    second.set_policy({"exclude": []}, expected_version=1)
    # Each existing history fits. The new two-donor acknowledgement does not.
    with monkeypatch.context() as limited:
        limited.setattr(response_budget, "MAX_PAGE_BYTES", 820)
        pending = _open(tmp_path, "third")
        assert pending.state("restart_policy_inputs") is None
        with pytest.raises(RevisionConflict, match="set_policy"):
            pending.require_restart_policy()
        pending.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    assert not _open(tmp_path, "fourth").admitted("Assets/Private/file.asset")


def _two_openers(root, project):
    start = Barrier(2, timeout=watchdog_timeout())

    def open_one(_):
        start.wait()
        return _open(root, "same", project)

    with ThreadPoolExecutor(max_workers=2) as pool:
        return list(pool.map(open_one, range(2)))


@pytest.mark.parametrize("empty", [False, True])
@pytest.mark.parametrize("project", ["project", "default"])
def test_lost_database_requires_explicit_recovery_across_openers(tmp_path, project, empty):
    workspace = _open(tmp_path, "same", project)
    workspace.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    path = workspace.store.path
    del workspace
    original = path.read_bytes()
    saved = path.rename(path.with_suffix(".saved"))
    if empty:
        path.touch()
    first, second = _two_openers(tmp_path, project)
    for handle in (first, second, _open(tmp_path, "same", project)):
        assert handle.restart_policy_pending
        assert not handle.acquire("worker")
        with pytest.raises(RevisionConflict, match="set_policy"):
            handle.admitted("Assets/Private/file.asset")
    first.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    second.require_restart_policy()
    assert not second.admitted("Assets/Private/file.asset")
    assert saved.read_bytes() == original
    result = subprocess.run(
        [
            sys.executable,
            "-B",
            "-c",
            """
import sys
from pathlib import Path
from services.reference_graph.store import GraphScope
from services.reference_graph.restart import open_workspace
workspace = open_workspace(Path(sys.argv[1]), GraphScope("alice", "same", sys.argv[2]))
workspace.require_restart_policy()
assert workspace.policy()["exclude"] == ["Assets/Private/**"]
assert not workspace.admitted("Assets/Private/file.asset")
""",
            str(tmp_path),
            project,
        ],
        capture_output=True,
        text=True,
        timeout=watchdog_timeout(),
    )
    assert result.returncode == 0, result.stderr


@pytest.mark.parametrize("phase", ["fresh", "reserved", "empty", "schema"])
def test_interrupted_first_open_is_not_lost_policy(tmp_path, phase):
    scope = GraphScope("alice", "same", "project")
    path = tmp_path / (scope.key + ".sqlite")
    if phase != "fresh":
        StorageBudget(path, scope.user_id)
    if phase == "empty":
        path.touch()
    if phase == "schema":
        GraphStore.open(tmp_path, scope)
    for workspace in _two_openers(tmp_path, scope.project_id):
        workspace.require_restart_policy()
        assert workspace.policy()["version"] == 0
        assert workspace.admitted("Assets/Public/file.asset")


@pytest.mark.parametrize("project", ["project", "default"])
@pytest.mark.parametrize("next_project", ["project", "default"])
def test_interruption_after_recreating_main_cannot_erase_the_gate(tmp_path, project, next_project):
    old = _open(tmp_path, "same", project)
    old.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    path, scope = old.store.path, old.store.scope
    del old
    # A v3 ledger from before the bootstrap extension still owns this scope.
    with closing(sqlite3.connect(tmp_path / ".storage.sqlite")) as db, db:
        db.execute("DROP TABLE IF EXISTS workspace_generations")
    saved = path.rename(path.with_suffix(".saved"))
    GraphStore.open(tmp_path, scope)  # Exit before workspace initialization.
    with pytest.raises(RevisionConflict, match="set_policy"):
        open_workspace(tmp_path, scope).require_restart_policy()
    with pytest.raises(RevisionConflict, match="set_policy"):
        _open(tmp_path, "next", next_project).require_restart_policy()
    assert saved.stat().st_size > 0


def test_explicit_repair_of_replaced_workspace_can_clear_observed_donors(tmp_path):
    original = _open(tmp_path, "original")
    original.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    old = _open(tmp_path, "same")
    path = old.store.path
    del old
    path.rename(path.with_suffix(".saved"))
    replacement = _open(tmp_path, "same")
    with pytest.raises(RevisionConflict, match="set_policy"):
        replacement.require_restart_policy()
    replacement.set_policy({"exclude": []}, expected_version=0)
    assert _open(tmp_path, "next").admitted("Assets/Private/file.asset")


def test_interruption_between_ledger_and_policy_commit_retains_gate(tmp_path, monkeypatch):
    old = _open(tmp_path, "same")
    old.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    path = old.store.path
    del old
    path.rename(path.with_suffix(".saved"))
    pending = _open(tmp_path, "same")
    advance = pending.store._budget.advance_generation

    def interrupted():
        advance()
        raise OSError("interrupted after ledger commit")

    with monkeypatch.context() as fault:
        fault.setattr(pending.store._budget, "advance_generation", interrupted)
        with pytest.raises(OSError, match="after ledger commit"):
            pending.set_policy({"exclude": []}, expected_version=0)
    reopened = _open(tmp_path, "same")
    assert reopened.policy()["version"] == 0
    with pytest.raises(RevisionConflict, match="set_policy"):
        reopened.admitted("Assets/Private/file.asset")
    reopened.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    assert not _open(tmp_path, "same").admitted("Assets/Private/file.asset")


def test_earlier_empty_acknowledgement_cannot_clear_lost_workspace(tmp_path):
    old = _open(tmp_path, "same")
    _open(tmp_path, "witness").set_policy({"exclude": []}, expected_version=0)
    old.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    path = old.store.path
    del old
    path.rename(path.with_suffix(".saved"))
    with pytest.raises(RevisionConflict, match="set_policy"):
        _open(tmp_path, "same").require_restart_policy()
    with pytest.raises(RevisionConflict, match="set_policy"):
        _open(tmp_path, "next").require_restart_policy()


def test_empty_sqlite_header_is_not_an_initialized_workspace(tmp_path):
    original = _open(tmp_path, "same")
    original.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    path = original.store.path
    del original
    saved = path.rename(path.with_suffix(".saved"))
    with closing(sqlite3.connect(path)) as db:
        db.execute("VACUUM")
    assert path.stat().st_size > 0
    with pytest.raises(RevisionConflict, match="set_policy"):
        _open(tmp_path, "same").admitted("Assets/Private/file.asset")
    assert saved.stat().st_size > 0


@pytest.mark.parametrize("project", ["project", "default"])
@pytest.mark.parametrize("reopen", [False, True])
def test_each_loss_requires_its_own_recovery_decision(tmp_path, project, reopen):
    for generation in (1, 2):
        old = _open(tmp_path, "same", project)
        old.set_policy({"exclude": [f"Assets/Secret{generation}/**"]}, expected_version=0)
        path = old.store.path
        del old
        path.rename(path.with_suffix(f".saved{generation}"))
        if reopen:
            assert _open(tmp_path, "same", project).restart_policy_pending
        next_scope = _open(tmp_path, f"witness{generation}")
        with pytest.raises(RevisionConflict, match="set_policy"):
            next_scope.admitted(f"Assets/Secret{generation}/file.asset")
        next_scope.set_policy({"exclude": []}, expected_version=0)
        _open(tmp_path, f"cleared{generation}").require_restart_policy()


@pytest.mark.parametrize("project", ["project", "default"])
@pytest.mark.parametrize("repair", ["restored", "edited", "row"])
def test_restored_store_cannot_reuse_an_acknowledged_absence(tmp_path, project, repair):
    original = _open(tmp_path, "same", project)
    original.set_policy({"exclude": ["Assets/Earlier/**"]}, expected_version=0)
    path = original.store.path
    saved = path.with_suffix(".saved")

    def lose_policy():
        if repair == "row":
            with closing(sqlite3.connect(path)) as db, db:
                db.execute("DELETE FROM graph_state WHERE key='policy'")
        else:
            path.rename(saved)

    lose_policy()
    witness = _open(tmp_path, "witness")
    assert witness.restart_policy_pending
    witness.set_policy({"exclude": []}, expected_version=0)
    if repair == "row":
        original.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    else:
        saved.rename(path)
        restored = _open(tmp_path, "same", project)
        if repair == "edited":
            restored.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=1)
    lose_policy()
    with pytest.raises(RevisionConflict, match="set_policy"):
        _open(tmp_path, "next").admitted("Assets/Private/file.asset")


@pytest.mark.parametrize("empty", [False, True])
def test_orphaned_wal_is_preserved_after_loss(tmp_path, empty):
    workspace = _open(tmp_path, "same")
    path = workspace.store.path
    del workspace
    saved = path.rename(path.with_suffix(".saved"))
    if empty:
        path.touch()
    wal = Path(str(path) + "-wal")
    wal.write_bytes(b"orphaned WAL evidence")
    with pytest.raises(ValueError, match="Preserve orphaned"):
        _open(tmp_path, "same")
    assert wal.read_bytes() == b"orphaned WAL evidence"
    assert saved.stat().st_size > 0
    assert path.exists() == empty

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
from services.reference_graph.store import GraphScope, GraphStore, RevisionConflict, _hash
from tests.timing import watchdog_timeout


def _open(root, instance, project="project"):
    return open_workspace(root, GraphScope("alice", instance, project))


def _backup(source, destination):
    with closing(sqlite3.connect(source)) as db, closing(sqlite3.connect(destination)) as copy:
        db.backup(copy)


def _lose_row(path):
    with closing(sqlite3.connect(path)) as db, db:
        assert db.execute("DELETE FROM graph_state WHERE key='policy'").rowcount == 1


def test_policy_publication_sites_share_the_generation_fence():
    import ast

    from services.reference_graph import workspace

    sites = []
    for path in Path(workspace.__file__).parent.rglob("*.py"):
        tree = ast.parse(path.read_text(encoding="utf-8"))
        for function in ast.walk(tree):
            if not isinstance(function, (ast.FunctionDef, ast.AsyncFunctionDef)):
                continue
            for call in ast.walk(function):
                if not isinstance(call, ast.Call) or not isinstance(call.func, ast.Attribute):
                    continue
                name = call.func.attr
                if name == "advance_generation" or (
                    name == "_set"
                    and len(call.args) >= 2
                    and isinstance(call.args[1], ast.Constant)
                    and call.args[1].value == "policy"
                ):
                    sites.append((path.name, function.name, name))
    assert sorted(sites) == [
        ("workspace.py", "__init__", "advance_generation"),
        ("workspace.py", "_record_policy", "_set"),
        ("workspace.py", "_record_policy", "advance_generation"),
    ]


def _probe_in_child(root, instance, pending):
    result = subprocess.run(
        [
            sys.executable,
            "-B",
            "-c",
            """
import sys
from pathlib import Path
from services.reference_graph.restart import open_workspace
from services.reference_graph.store import GraphScope, RevisionConflict
scope = GraphScope("alice", sys.argv[2], "project")
workspace = open_workspace(Path(sys.argv[1]), scope)
if sys.argv[3] == "True":
    assert not workspace.acquire("collector")
    try:
        workspace.admitted("Assets/Private/file.asset")
    except RevisionConflict:
        pass
    else:
        raise AssertionError("Collection did not wait for an explicit choice")
else:
    workspace.require_restart_policy()
    assert not workspace.admitted("Assets/Private/file.asset")
""",
            str(root),
            instance,
            str(pending),
        ],
        capture_output=True,
        text=True,
        timeout=watchdog_timeout(),
    )
    assert result.returncode == 0, result.stderr


@pytest.mark.parametrize(
    ("when", "project", "loss"),
    [
        ("before", "project", "row"),
        ("between", "project", "row"),
        ("between", "default", "file"),
        ("after", "project", "file"),
    ],
)
def test_observer_cannot_acknowledge_the_next_loss(tmp_path, monkeypatch, when, project, loss):
    origin = _open(tmp_path, "origin", project)
    origin.set_policy({"exclude": ["Assets/Earlier/**"]}, expected_version=0)
    path = origin.store.path
    _lose_row(path)
    advance = origin.store._budget.advance_generation

    def publish():
        advance()
        if when == "between":
            # The peer must return even though our transaction is waiting for it.
            _probe_in_child(tmp_path, "observer", True)

    if when == "before":
        _probe_in_child(tmp_path, "observer", True)
    monkeypatch.setattr(origin.store._budget, "advance_generation", publish)
    origin.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    assert not origin.admitted("Assets/Private/file.asset")
    if when == "after":
        _probe_in_child(tmp_path, "observer", False)
    observer = _open(tmp_path, "observer")
    seen = observer.state("restart_policy_inputs")
    observer.set_policy({"exclude": []}, expected_version=int(when == "after"))
    assert _open(tmp_path, "observer").state("restart_policy_inputs") == seen
    if loss == "row":
        _lose_row(path)
    else:
        path.rename(path.with_suffix(".saved"))
    _probe_in_child(tmp_path, "next", True)
    assert (seen[origin.store.scope.key] == -1) == (when == "between")
    next_scope = _open(tmp_path, "next")
    next_scope.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    _probe_in_child(tmp_path, "verified", False)


@pytest.mark.parametrize("old_format", [True, False])
def test_unsafe_or_stale_ledger_observation_cannot_clear_a_loss(tmp_path, monkeypatch, old_format):
    origin = _open(tmp_path, "origin")
    origin.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    path = origin.store.path
    _lose_row(path)
    observer = _open(tmp_path, "observer")
    observer.set_policy({"exclude": []}, expected_version=0)
    inventory = StorageBudget.previous_files
    if old_format:
        candidates, _ = inventory(observer.store._budget)
        with observer.store._connect(write=True) as db:
            observer._set(
                db,
                "restart_policy_inputs",
                {origin.store.scope.key: _hash(("missing", candidates[path.name]))},
            )
    else:

        def stale(budget, project):
            result = inventory(budget, project)
            origin.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
            _lose_row(path)
            return result

        monkeypatch.setattr(StorageBudget, "previous_files", stale)
    with pytest.raises(RevisionConflict, match="set_policy"):
        _open(tmp_path, "next").require_restart_policy()


def test_repeated_busy_donor_is_not_a_shared_absence(tmp_path):
    origin = _open(tmp_path, "origin")
    origin.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    with origin.store._connect(write=True):
        healthy = _open(tmp_path, "healthy")
        assert not healthy.admitted("Assets/Private/file.asset")
    for version in (2, 3):
        _lose_row(origin.store.path)
        with origin.store._connect(write=True) as db:
            # The previous writer protocol updates both values under the
            # existing writer lock, with no additional publication marker.
            origin._set(db, "policy_expected", version)
            origin._set(db, "policy", {"version": version, "exclude": ["Assets/Private/**"]})
            origin.store._budget.advance_generation()
            reader = _open(tmp_path, f"observer{version}")
            assert reader.state("restart_policy_inputs")[origin.store.scope.key] == -1
            assert not reader.acquire("collector")
            reader.set_policy({"exclude": []}, expected_version=0)
    assert not _open(tmp_path, "fresh").admitted("Assets/Private/file.asset")


def test_busy_loss_does_not_acknowledge_a_later_archive(tmp_path, monkeypatch):
    import gc

    from services.reference_graph.maintenance import archive_scope

    root = tmp_path / "state"
    origin = _open(root, "origin")
    origin.set_policy({"exclude": ["Assets/Earlier/**"]}, expected_version=0)
    path, scope = origin.store.path, origin.store.scope
    _lose_row(path)
    advance = origin.store._budget.advance_generation

    def observe():
        advance()
        assert _open(root, "observer").restart_policy_pending

    with monkeypatch.context() as patch:
        patch.setattr(origin.store._budget, "advance_generation", observe)
        origin.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    observer = _open(root, "observer")
    assert observer.state("restart_policy_inputs")[scope.key] == -1
    observer.set_policy({"exclude": []}, expected_version=0)
    del origin, observer
    gc.collect()
    archived = tmp_path / "archive"
    before = path.read_bytes()
    report = archive_scope(root, scope.key, archived, all_servers_stopped=True, apply=True)
    assert report["outcome"] == "archived"
    current = _open(root, "current")
    assert not current.acquire("collector")
    assert current.state("restart_policy_inputs")[scope.key] != -1
    current.set_policy({"exclude": []}, expected_version=0)
    assert _open(root, "fresh").admitted("Assets/Private/file.asset")
    assert (archived / path.name).read_bytes() == before


@pytest.mark.parametrize("legacy_ledger", [False, True])
def test_older_writer_advancing_only_the_policy_revision_cannot_reuse_a_loss(
    tmp_path, legacy_ledger
):
    origin = _open(tmp_path, "origin")
    origin.set_policy({"exclude": ["Assets/Earlier/**"]}, expected_version=0)
    if legacy_ledger:
        with closing(sqlite3.connect(tmp_path / ".storage.sqlite")) as db, db:
            db.execute("DROP TABLE workspace_generations")
    _lose_row(origin.store.path)
    observer = _open(tmp_path, "observer")
    observer.set_policy({"exclude": []}, expected_version=0)
    _open(tmp_path, "cleared").require_restart_policy()
    # Writers predating workspace_generations only advanced policy_expected.
    with origin.store._connect(write=True) as db:
        origin._set(db, "policy_expected", 2)
        origin._set(db, "policy", {"version": 2, "exclude": ["Assets/Private/**"]})
    assert not origin.admitted("Assets/Private/file.asset")
    _lose_row(origin.store.path)
    assert not _open(tmp_path, "next").acquire("collector")


@pytest.mark.parametrize("phase", ["before", "after", "committed"])
def test_repair_preserves_recovery_across_process_exit(tmp_path, phase):
    origin = _open(tmp_path, "origin")
    origin.set_policy({"exclude": ["Assets/Earlier/**"]}, expected_version=0)
    _lose_row(origin.store.path)
    result = subprocess.run(
        [
            sys.executable,
            "-B",
            "-c",
            """
import os, sys
from pathlib import Path
from services.reference_graph.restart import open_workspace
from services.reference_graph.store import GraphScope
origin = open_workspace(Path(sys.argv[1]), GraphScope("alice", "origin", "project"))
advance = origin.store._budget.advance_generation
def interrupt():
    if sys.argv[2] == "before":
        os._exit(23)
    advance()
    if sys.argv[2] == "after":
        os._exit(23)
origin.store._budget.advance_generation = interrupt
origin.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
os._exit(23)
""",
            str(tmp_path),
            phase,
        ],
        capture_output=True,
        text=True,
        timeout=watchdog_timeout(),
    )
    assert result.returncode == 23, result.stderr
    _probe_in_child(tmp_path, "next", phase != "committed")
    if phase != "committed":
        assert not origin.acquire("collector")
        origin.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    _probe_in_child(tmp_path, "origin", False)


def test_interrupted_inheritance_retries_before_collection(tmp_path, monkeypatch):
    origin = _open(tmp_path, "origin")
    origin.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    advance = StorageBudget.advance_generation
    rotations = []

    def interrupt(budget):
        advance(budget)
        rotations.append(budget.path)
        if len(rotations) == 2:
            raise OSError("inherited policy interrupted before commit")

    with monkeypatch.context() as fault:
        fault.setattr(StorageBudget, "advance_generation", interrupt)
        with pytest.raises(OSError, match="inherited policy"):
            _open(tmp_path, "receiver")
    with closing(sqlite3.connect(rotations[-1])) as db:
        assert not db.execute(
            "SELECT 1 FROM graph_state WHERE key IN ('policy','editor_identity','restart_policy_inputs')"
        ).fetchall()
    _probe_in_child(tmp_path, "receiver", False)


@pytest.mark.parametrize("history", ["absent", "intact", "restart_policy_inputs", "restart_from"])
def test_acknowledging_absence_does_not_cover_a_restored_policy(tmp_path, history):
    origin = _open(tmp_path, "origin")
    origin.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    path = origin.store.path
    del origin
    saved = path.rename(path.with_suffix(".saved"))
    witness = _open(tmp_path, "witness")
    assert witness.restart_policy_pending
    witness.set_policy({"exclude": []}, expected_version=0)
    absent = witness.state("restart_policy_inputs")[path.stem]

    if history == "absent":
        assert _open(tmp_path, "next").admitted("Assets/Private/file.asset")
        return
    saved.rename(path)
    pending = history != "intact"
    if pending:
        with closing(sqlite3.connect(path)) as db, db:
            db.execute("INSERT OR REPLACE INTO graph_state(key,value) VALUES (?, '[]')", (history,))
    original = path.read_bytes()
    for instance in ("current", "current", "next"):
        _probe_in_child(tmp_path, instance, pending)
        assert _open(tmp_path, instance).state("restart_policy_inputs")[path.stem] != absent
    assert path.read_bytes() == original


def test_incomplete_history_acknowledgement_is_specific_to_the_observed_policy(tmp_path):
    origin = _open(tmp_path, "origin")
    origin.set_policy({"exclude": ["Assets/Old/**"]}, expected_version=0)
    path = origin.store.path
    del origin
    with closing(sqlite3.connect(path)) as db, db:
        db.execute("INSERT OR REPLACE INTO graph_state VALUES ('restart_policy_inputs', '[]')")
    witness = _open(tmp_path, "witness")
    assert witness.restart_policy_pending
    witness.set_policy({"exclude": []}, expected_version=0)
    assert _open(tmp_path, "unchanged").admitted("Assets/Old/file.asset")
    with closing(sqlite3.connect(path)) as db, db:
        db.execute("UPDATE graph_state SET value=replace(value,'Old','Private') WHERE key='policy'")
    _probe_in_child(tmp_path, "changed", True)


@pytest.mark.asyncio
async def test_service_rechecks_legacy_loss_after_a_partial_restore(tmp_path, monkeypatch):
    from services.reference_graph.service import ReferenceGraphService
    from tests.test_reference_graph_service import Context, Sender

    service = ReferenceGraphService(tmp_path, send=Sender())
    monkeypatch.setattr(service, "start", lambda *_args, **_kwargs: None)
    ctx = Context(service)
    try:
        # Use the service's actual scope owner for the earlier Editors.
        entry, _ = await service.resolve(ctx, "status")
        scope = entry.workspace.store.scope
        origin = entry.workspace
        origin.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    finally:
        await service.aclose()

    path = origin.store.path
    saved = path.rename(path.with_suffix(".saved"))
    witness = open_workspace(tmp_path, GraphScope(scope.user_id, "witness", scope.project_id))
    witness.set_policy({"exclude": []}, expected_version=0)
    candidates, _ = witness.store._budget.previous_files(scope.project_id)
    legacy = _hash(("observed-loss", candidates[path.name]))
    with witness.store._connect(write=True) as db:
        witness._set(db, "restart_policy_inputs", {scope.key: legacy})
    saved.rename(path)
    with closing(sqlite3.connect(path)) as db, db:
        db.execute("INSERT OR REPLACE INTO graph_state VALUES ('restart_policy_inputs', '[]')")

    service = ReferenceGraphService(tmp_path, send=Sender())
    monkeypatch.setattr(service, "start", lambda *_args, **_kwargs: None)
    ctx = Context(service, instance="next")
    try:
        for action in ("policy", "status"):
            response = await service.execute(ctx, action, {})
            assert response["data"]["graph_status"]["policy_choice_required"]
        with pytest.raises(RevisionConflict, match="set_policy"):
            await service.execute(ctx, "query", {"node": "asset:example"})
        await service.execute(
            ctx, "set_policy", {"expected_version": 0, "config": {"exclude": ["Assets/Private/**"]}}
        )
    finally:
        await service.aclose()
    reopened = open_workspace(tmp_path, GraphScope(scope.user_id, "later", scope.project_id))
    assert not reopened.admitted("Assets/Private/file.asset")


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


@pytest.mark.parametrize("damage", ["policy", "identity", "oversize"])
def test_unreadable_acknowledgement_is_bound_to_bounded_bytes(tmp_path, damage):
    from services.reference_graph.response_budget import PageBudget

    origin = _open(tmp_path, "origin")
    origin.set_policy({"exclude": ["Assets/Another/**"]}, expected_version=0)
    path = origin.store.path
    del origin
    with closing(sqlite3.connect(path)) as db, db:
        if damage == "policy":
            db.execute(
                "UPDATE graph_state SET value=json_set(value,'$.respect_gitignore',1) WHERE key='policy'"
            )
        elif damage == "identity":
            db.execute(
                "UPDATE graph_state SET value=json_set(value,'$.project_id',1) WHERE key='editor_identity'"
            )
        else:
            db.execute(
                "UPDATE graph_state SET value=value||? WHERE key='policy'",
                (" " * PageBudget().capacity,),
            )
    witness = _open(tmp_path, "witness")
    assert witness.restart_policy_pending
    witness.set_policy({"exclude": []}, expected_version=0)
    assert witness.admitted("Assets/Private/file.asset")
    stable = _open(tmp_path, "stable")
    assert stable.restart_policy_pending is (damage == "oversize")
    size = path.stat().st_size
    with closing(sqlite3.connect(path)) as db, db:
        db.execute(
            "UPDATE graph_state SET value=replace(value,'Another','Private') WHERE key='policy'"
        )
    assert path.stat().st_size == size
    original = path.read_bytes()
    _probe_in_child(tmp_path, "changed", True)
    assert _open(tmp_path, "changed").restart_policy_pending
    assert path.read_bytes() == original

"""Readable prior SQLite files still require valid ownership and policy metadata."""

from contextlib import closing
import json
import sqlite3

import pytest

from services.reference_graph.restart import open_workspace
from services.reference_graph.store import GraphScope, RevisionConflict


@pytest.mark.parametrize(
    "damage",
    [
        "application_id",
        "policy_table",
        "identity_row",
        "project_id",
        "instance_id",
        "empty_identity",
        "wrong_exclude",
        "wrong_entry",
        "bad_pattern",
        "version",
        "wrong_policy",
        "inputs",
        "seen",
        "pending",
        "donor",
    ],
)
def test_invalid_prior_metadata_cannot_silently_authorize_collection(tmp_path, damage):
    old = open_workspace(tmp_path, GraphScope("alice", "old", "project"))
    old.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    with closing(sqlite3.connect(old.store.path)) as db, db:
        if damage == "application_id":
            db.execute("PRAGMA application_id=0")
        elif damage == "policy_table":
            db.execute("DROP TABLE graph_state")
        elif damage == "identity_row":
            db.execute("DELETE FROM graph_meta")
        else:
            key, value = {
                "project_id": ("editor_identity", {"instance_id": "old", "project_id": "foreign"}),
                "instance_id": ("editor_identity", {"instance_id": 42, "project_id": "project"}),
                "empty_identity": ("editor_identity", {}),
                "wrong_exclude": ("policy", {"version": 1, "exclude": "Assets/Private/**"}),
                "wrong_entry": ("policy", {"version": 1, "exclude": [{}]}),
                "bad_pattern": ("policy", {"version": 1, "exclude": ["../invalid"]}),
                "version": ("policy", {"version": -1, "exclude": ["Assets/Private/**"]}),
                "wrong_policy": ("policy", []),
                "inputs": ("restart_policy_inputs", []),
                "seen": ("restart_policy_inputs", {"a" * 64: False}),
                "pending": ("restart_policy_pending", 0),
                "donor": ("restart_from", ["wrong"]),
            }[damage]
            db.execute(
                "INSERT OR REPLACE INTO graph_state(key,value) VALUES (?,?)",
                (key, json.dumps(value)),
            )
    current = open_workspace(tmp_path, GraphScope("alice", "new", "project"))
    with pytest.raises(RevisionConflict, match="set_policy"):
        current.require_restart_policy()
    assert current.state("restart_from") is None
    current.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    current.require_restart_policy()


def test_verified_legacy_foreign_identity_is_skipped_even_without_ledger_project(tmp_path):
    old = open_workspace(tmp_path, GraphScope("alice", "old", "foreign"))
    old.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    with closing(sqlite3.connect(tmp_path / ".storage.sqlite")) as db, db:
        db.execute("UPDATE scopes SET project=NULL WHERE name=?", (old.store.path.name,))
    new = open_workspace(tmp_path, GraphScope("alice", "new", "project"))
    new.require_restart_policy()
    assert new.policy()["exclude"] == []
    assert new.state("restart_from") is None


@pytest.mark.parametrize("lost", ["inherited_policy", "pending", "false_pending"])
def test_history_without_a_resolved_policy_cannot_supersede_prior_restrictions(tmp_path, lost):
    def scope(name):
        return open_workspace(tmp_path, GraphScope("alice", name, "project"))

    old = scope("old")
    old.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    if lost != "inherited_policy":
        old.store.path.write_bytes(b"invalid database")
    middle = scope("middle")
    assert middle.restart_policy_pending == (lost != "inherited_policy")
    with closing(sqlite3.connect(middle.store.path)) as db, db:
        if lost == "inherited_policy":
            db.execute("DELETE FROM graph_state WHERE key='policy'")
        elif lost == "pending":
            db.execute("DELETE FROM graph_state WHERE key='restart_policy_pending'")
        else:
            db.execute("UPDATE graph_state SET value='false' WHERE key='restart_policy_pending'")
    current = scope("current")
    with pytest.raises(RevisionConflict, match="set_policy"):
        current.require_restart_policy()
    current.set_policy({"exclude": []}, expected_version=current.policy()["version"])
    fresh = scope("fresh")
    fresh.require_restart_policy()
    assert fresh.policy()["exclude"] == []


@pytest.mark.parametrize("lost", ["pending", "false_pending", "inherited", "authored"])
def test_reopening_same_editor_does_not_erase_an_expected_policy(tmp_path, lost):
    old = open_workspace(tmp_path, GraphScope("alice", "old", "project"))
    old.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    scope = old.store.scope
    if lost != "authored":
        if lost != "inherited":
            old.store.path.write_bytes(b"damaged")
        scope = GraphScope("alice", "next", "project")
    target = open_workspace(tmp_path, scope)
    with closing(sqlite3.connect(target.store.path)) as db, db:
        if lost == "false_pending":
            db.execute("UPDATE graph_state SET value='false' WHERE key='restart_policy_pending'")
        else:
            key = "restart_policy_pending" if lost == "pending" else "policy"
            db.execute("DELETE FROM graph_state WHERE key=?", (key,))
    reopened = open_workspace(tmp_path, scope)
    with pytest.raises(RevisionConflict, match="set_policy"):
        reopened.require_restart_policy()
    with pytest.raises(RevisionConflict, match="set_policy"):
        target.require_restart_policy()
    with pytest.raises(RevisionConflict, match="set_policy"):
        target.admitted("Assets/Private/test.asset")
    with pytest.raises(RevisionConflict, match="pending"):
        target.admission(with_token=True)
    reopened.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    target.require_restart_policy()
    repaired = open_workspace(tmp_path, scope)
    repaired.require_restart_policy()
    assert not repaired.admitted("Assets/Private/test.asset")


@pytest.mark.parametrize("reordered", [False, True])
def test_only_active_exclusions_count_toward_restart_budget(tmp_path, monkeypatch, reordered):
    from services.reference_graph import response_budget

    def scope(name):
        return open_workspace(tmp_path, GraphScope("alice", name, "project"))

    monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 2048)
    first = scope("first")
    first.set_policy({"exclude": ["first"]}, expected_version=0)
    scope("second").set_policy({"exclude": ["b" * 1200]}, expected_version=1)
    scope("third").set_policy({"exclude": ["c" * 1200]}, expected_version=1)
    first.set_policy({"exclude": ["new"]}, expected_version=1)
    if reordered:
        with closing(sqlite3.connect(tmp_path / ".storage.sqlite")) as db, db:
            db.execute("UPDATE scopes SET rowid=100 WHERE name=?", (first.store.path.name,))
    latest = scope("latest")
    latest.require_restart_policy()
    assert latest.policy()["exclude"] == ["c" * 1200, "new"]


@pytest.mark.parametrize("edited", [False, True])
def test_edited_witness_stays_independent_after_repair(tmp_path, edited):
    def scope(name):
        return open_workspace(tmp_path, GraphScope("alice", name, "project"))

    old = scope("old")
    old.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    middle = scope("middle")
    old.store.path.rename(old.store.path.with_suffix(".archived"))
    repair = scope("repair")
    repair.set_policy({"exclude": []}, expected_version=0)
    if edited:
        middle.set_policy({"exclude": ["Assets/Another/**"]}, expected_version=1)
    current = scope("current")
    if edited:
        with pytest.raises(RevisionConflict, match="set_policy"):
            current.require_restart_policy()
        current.set_policy({"exclude": []}, expected_version=0)
    else:
        current.require_restart_policy()
    scope("next").require_restart_policy()


def test_authored_policy_loss_detected_without_reopening_prior_scope(tmp_path):
    old = open_workspace(tmp_path, GraphScope("alice", "old", "project"))
    old.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    with closing(sqlite3.connect(old.store.path)) as db, db:
        db.execute("DELETE FROM graph_state WHERE key='policy'")
    current = open_workspace(tmp_path, GraphScope("alice", "new", "project"))
    with pytest.raises(RevisionConflict, match="set_policy"):
        current.require_restart_policy()
    current.set_policy({"exclude": []}, expected_version=0)
    open_workspace(tmp_path, GraphScope("alice", "last", "project")).require_restart_policy()


@pytest.mark.parametrize("large_identity", [True, False])
def test_legacy_identity_budget_applies_only_to_projected_fields(
    tmp_path, monkeypatch, large_identity
):
    from services.reference_graph import response_budget

    instance = "x" * 4096 if large_identity else "previous"
    old = open_workspace(tmp_path, GraphScope("alice", instance, "project"))
    old.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    with old.store._connect(write=True) as db:
        db.execute("DELETE FROM graph_state WHERE key='editor_identity'")
        old._set(
            db,
            "progress",
            {"editor": {"instance_id": instance, "project_id": "project"}, "extra": "y" * 4096},
        )
    monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 1024)
    current = open_workspace(tmp_path, GraphScope("alice", "current", "project"))
    if large_identity:
        with pytest.raises(RevisionConflict, match="set_policy"):
            current.require_restart_policy()
        assert current.state("restart_from") is None
    else:
        current.require_restart_policy()
        assert current.state("restart_from") == instance
        assert current.policy()["exclude"] == ["Assets/Private/**"]


@pytest.mark.parametrize("earlier", [0, 1])
def test_recovery_does_not_reuse_an_already_acknowledged_revision(tmp_path, earlier):
    def scope(name):
        return open_workspace(tmp_path, GraphScope("alice", name, "project"))

    first = scope("first")
    if earlier:
        first.set_policy({"exclude": ["Assets/Old/**"]}, expected_version=0)
    witness = scope("witness")
    witness.set_policy({"exclude": []}, expected_version=earlier)
    if not earlier:
        first.set_policy({"exclude": ["Assets/Old/**"]}, expected_version=0)
    with closing(sqlite3.connect(first.store.path)) as db, db:
        db.execute("DELETE FROM graph_state WHERE key='policy'")
    if not earlier:
        with pytest.raises(RevisionConflict, match="set_policy"):
            scope("missing").require_restart_policy()
    else:
        repaired = scope("first")
        repaired.set_policy({"exclude": ["Assets/Replacement/**"]}, expected_version=0)
        assert scope("later").policy()["exclude"] == ["Assets/Replacement/**"]


@pytest.mark.parametrize("legacy", [False, True])
def test_intact_unmarked_policy_is_remembered_before_a_later_loss(tmp_path, legacy):
    scope = GraphScope("alice", "legacy", "project")
    old = open_workspace(tmp_path, scope)
    old.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    with closing(sqlite3.connect(old.store.path)) as db, db:
        db.execute("DELETE FROM graph_state WHERE key='policy_expected'")
        if legacy:
            db.execute("DELETE FROM graph_state WHERE key='editor_identity'")
            old._set(
                db,
                "progress",
                {"editor": {"instance_id": scope.instance_id, "project_id": scope.project_id}},
            )
    legacy = open_workspace(tmp_path, scope)
    assert legacy.policy()["version"] == 1
    with closing(sqlite3.connect(old.store.path)) as db, db:
        db.execute("DELETE FROM graph_state WHERE key='policy'")
    with pytest.raises(RevisionConflict, match="set_policy"):
        open_workspace(tmp_path, scope).require_restart_policy()


def test_large_repeated_policy_is_validated_once_per_exact_payload(tmp_path, monkeypatch):
    from services.reference_graph.workspace import GraphWorkspace

    def scope(instance):
        return open_workspace(tmp_path, GraphScope("alice", instance, "project"))

    first = scope("first")
    patterns = [f"Assets/Private/{i:04}/**" for i in range(500)]
    first.set_policy({"exclude": patterns}, expected_version=0)
    scope("second")
    scope("third")
    original = GraphWorkspace._policy_patterns
    calls = []

    def validate(policy):
        calls.append(len(policy["exclude"]))
        return original(policy)

    monkeypatch.setattr(GraphWorkspace, "_policy_patterns", staticmethod(validate))
    assert scope("fourth").policy()["exclude"] == patterns
    assert calls == [len(patterns)]
    first.set_policy({"exclude": ["Assets/Additional/**"]}, expected_version=1)
    assert scope("last").policy()["exclude"] == ["Assets/Additional/**", *patterns]


@pytest.mark.asyncio
async def test_existing_service_observes_gate_repaired_by_another_handle(tmp_path, monkeypatch):
    from services.reference_graph.service import ReferenceGraphService
    from tests.test_reference_graph_service import Context, Sender

    service = ReferenceGraphService(tmp_path, send=Sender())
    monkeypatch.setattr(service, "start", lambda *_args, **_kwargs: None)
    ctx = Context(service)
    try:
        entry, _ = await service.resolve(ctx, "status")
        store = entry.workspace.store
        entry.workspace.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
        with closing(sqlite3.connect(store.path)) as db, db:
            db.execute("DELETE FROM graph_state WHERE key='policy'")
        other = open_workspace(tmp_path, store.scope)
        assert not entry.workspace.restart_policy_pending
        for action in ("status", "policy"):
            response = await service.execute(ctx, action, {})
            assert response["data"]["graph_status"]["policy_choice_required"]
        with pytest.raises(RevisionConflict, match="set_policy"):
            await service.execute(ctx, "query", {"node": "asset:example"})
        response = await service.execute(
            ctx, "set_policy", {"expected_version": 0, "config": {"exclude": ["Assets/Private/**"]}}
        )
        assert response["data"]["version"] == 2
        other.require_restart_policy()
        assert not other.admitted("Assets/Private/hidden.asset")
    finally:
        await service.aclose()


@pytest.mark.parametrize("replacement", [[], ["Assets/Private/**"]])
def test_restored_older_policy_cannot_undo_acknowledged_constraints(tmp_path, replacement):
    scope = GraphScope("alice", "old", "project")
    old = open_workspace(tmp_path, scope)
    old.set_policy({"exclude": []}, expected_version=0)
    old.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=1)
    assert old.acquire("original")
    with closing(sqlite3.connect(old.store.path)) as db, db:
        old._set(db, "policy", {"exclude": [], "version": 1, "respect_gitignore": True})
    from services.reference_graph.service import _observe_saved_status

    status = _observe_saved_status(tmp_path, scope, {})
    assert not old.renew("original")
    with pytest.raises(RevisionConflict):
        old.set_progress("original", {"phase": "scan"})
    assert status["policy_choice_required"] and not status["current"]
    with pytest.raises(RevisionConflict, match="set_policy"):
        old.require_restart_policy()
    with pytest.raises(RevisionConflict):
        old.admitted("Assets/Private/test.asset")
    with pytest.raises(RevisionConflict):
        old.admission(with_token=True)
    with pytest.raises(RevisionConflict):
        old.rebuild()
    with pytest.raises(RevisionConflict):
        old.set_policy({"exclude": replacement}, expected_version=0)
    with pytest.raises(RevisionConflict, match="set_policy"):
        open_workspace(tmp_path, GraphScope("alice", "new", "project")).require_restart_policy()
    reopened = open_workspace(tmp_path, scope)
    assert not reopened.acquire("new")
    with pytest.raises(RevisionConflict, match="set_policy"):
        reopened.require_restart_policy()
    with pytest.raises(RevisionConflict):
        reopened.admitted("Assets/Private/test.asset")
    reopened.set_policy({"exclude": replacement}, expected_version=1)
    fixed = open_workspace(tmp_path, scope)
    fixed.require_restart_policy()
    assert fixed.policy()["version"] == 3
    assert fixed.acquire("new")
    assert fixed.admitted("Assets/Private/test.asset") is (not replacement)


def test_large_policy_header_checks_do_not_read_the_json_payload(tmp_path):
    workspace = open_workspace(tmp_path, GraphScope("alice", "here", "project"))
    assert workspace.acquire("owner")
    with workspace.store._connect(write=True) as db:
        workspace._record_policy(db, {"version": 23, "exclude": ["Assets/Private/**"] * 2000})
    with workspace.store._connect() as db:
        expected = workspace.admission_token(db)
        assert expected[0] == 23
        # Older SQLite versions may legitimately re-evaluate an indexed expression.
        if sqlite3.sqlite_version_info >= (3, 40) and hasattr(db, "setlimit"):
            old = db.setlimit(sqlite3.SQLITE_LIMIT_LENGTH, 4096)
            try:
                workspace._require_worker(db, "owner")
                assert not workspace._policy_pending(db)
                assert workspace.admission_token(db) == expected
            finally:
                db.setlimit(sqlite3.SQLITE_LIMIT_LENGTH, old)


@pytest.mark.parametrize("indexed", [True, False])
def test_policy_header_follows_the_transaction_and_peer_writes(tmp_path, indexed):
    workspace = open_workspace(tmp_path, GraphScope("alice", "here", "project"))
    assert workspace.acquire("owner")
    with workspace.store._connect(write=True) as db:
        if not indexed:
            db.execute("DROP INDEX IF EXISTS graph_policy_version")
        workspace._record_policy(db, {"version": 2, "exclude": ["Assets/Private/**"]})

    with closing(sqlite3.connect(workspace.store.path)) as peer:
        with workspace.store._connect() as snapshot:
            before = workspace.admission_token(snapshot)
            assert before[0] == 2
            assert not workspace._policy_pending(snapshot)
            with peer:
                workspace._set(peer, "policy", {"version": 1, "exclude": []})
            assert workspace.admission_token(snapshot) == before
            workspace._require_worker(snapshot, "owner")
        assert workspace.policy_pending()
        with pytest.raises(RevisionConflict, match="set_policy"):
            workspace.delivery_fence()
        with workspace.store._connect() as db:
            assert workspace.admission_token(db)[0] == 1
        with pytest.raises(RevisionConflict, match="set_policy"):
            workspace.set_progress("owner", {"phase": "complete"})
        for version in (True, 2.0, "2", None, [], {}):
            with peer:
                workspace._set(peer, "policy", {"version": version, "exclude": []})
            assert workspace.policy_pending()
        with peer:
            peer.execute("UPDATE graph_state SET value='{' WHERE key='policy'")
        assert workspace.policy_pending()
        with peer:
            peer.execute("DELETE FROM graph_state WHERE key='policy'")
        assert workspace.policy_pending()
        workspace._set(peer, "policy", {"version": 2, "exclude": ["Assets/Private/**"]})
        assert not workspace._policy_pending(peer)
        peer.rollback()
        assert workspace.policy_pending()
        with peer:
            peer.execute(
                "INSERT OR REPLACE INTO graph_state VALUES ('policy',?)",
                (json.dumps({"version": 2, "exclude": ["Assets/Private/**"]}),),
            )
        assert not workspace.policy_pending()
        with peer:
            peer.execute("UPDATE graph_state SET value='02' WHERE key='policy_expected'")
        assert workspace.policy_pending()
        with pytest.raises(RevisionConflict, match="Invalid stored policy revision"):
            workspace.set_policy({"exclude": []}, expected_version=2)
        assert workspace.policy_pending()
        with peer:
            workspace._set(peer, "policy_expected", 2)
            workspace._set(peer, "restart_policy_pending", True)
        assert workspace.policy_pending()
        with peer:
            workspace._set(peer, "restart_policy_pending", False)
        assert workspace.renew("owner")
        assert not workspace.admitted("Assets/Private/file.asset")


@pytest.mark.parametrize("malformed", ["prior_ack", "legacy_version"])
def test_invalid_version_cannot_reissue_an_acknowledged_policy(tmp_path, malformed):
    scope = GraphScope("alice", "legacy", "project")
    workspace = open_workspace(tmp_path, scope)
    with workspace.store._connect(write=True) as db:
        workspace._set(
            db, "policy", {"version": 1 if malformed == "prior_ack" else True, "exclude": []}
        )
        if malformed == "prior_ack":
            workspace._set(db, "policy_expected", "2")
    assert workspace.policy_pending()
    assert not workspace.acquire("worker")
    with pytest.raises(RevisionConflict):
        workspace.set_policy({"exclude": ["Assets/Secret/**"]}, expected_version=1)
    assert workspace.policy()["exclude"] == []
    assert open_workspace(tmp_path, scope).policy_pending()


@pytest.mark.parametrize(
    "fields",
    [
        {},
        {"exclude": "Assets"},
        {"exclude": [], "respect_gitignore": 0},
        {"exclude": [{}]},
        {"exclude": ["../secret"]},
    ],
)
def test_malformed_legacy_rules_never_authorize_collection(tmp_path, fields):
    scope = GraphScope("alice", "here", "project")
    workspace = open_workspace(tmp_path, scope)
    with workspace.store._connect(write=True) as db:
        workspace._set(db, "policy", {"version": 1, **fields})
    restored = open_workspace(tmp_path, scope)
    with pytest.raises(RevisionConflict):
        restored.admitted("Assets/Private/test.asset")
    assert restored.set_policy({"exclude": []}, expected_version=1) == 2
    reopened = open_workspace(tmp_path, scope)
    assert reopened.admitted("Assets/Private/test.asset")
    assert reopened.policy()["exclude"] == []
    assert reopened.set_policy({"exclude": []}, expected_version=2) == 2

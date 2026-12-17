"""Mutation outcomes are distinct from authoritative imported graph evidence."""

from tests.timing import watchdog_timeout

import asyncio
import json
import sqlite3
from types import SimpleNamespace

import pytest
import pytest_asyncio

from services.reference_graph.mutations import MutationReceipts
from services.reference_graph.store import Edge, GraphScope, GraphStore, RevisionConflict
from services.reference_graph.workspace import GraphWorkspace
from services.reference_graph.service import ReferenceGraphService
from services.reference_graph.mutation_tracking import tracked_mutation, target_paths
from core.config import config


GUID = "a" * 32
PATH = "Assets/Receipt.asset"


def test_shared_cleanup_limit_defers_interrupted_capture(graph):
    from services.reference_graph.operations import cleanup

    w, r = graph
    begin(r)
    with w.store._connect(write=True) as db:
        backing = db.execute("select before_snapshot from graph_mutations").fetchone()[0]
        db.execute("insert into graph_mutation_stage values ('interrupted')")
        db.execute(
            "insert into graph_mutation_append values (?,?,?)", ("interrupted", backing, "newedge")
        )
        db.execute("insert into graph_snapshot_edges values (?,?,?)", (backing, "newedge", "{}"))
        db.execute("insert into graph_staging values ('expired','x',0,'a','x','{}',0)")
    progress = cleanup(w, before=0, limit=1)
    assert progress["more"]
    with w.store._connect() as db:
        assert db.execute("SELECT count(*) FROM graph_mutation_append").fetchone()[0] == 1


def test_count_backfill_and_duplicate_appends_use_published_members(graph):
    w, r = graph
    native = {"epoch": "epoch", "revision": 3}
    items = [{**probe(present=False), "path": f"Assets/{k}.asset"} for k in range(260)]
    identity = r.begin(items[:130], native)["id"]
    r.add(identity, items[100:], native)
    r.add(identity, items[100:], native)
    assert r.read(identity)["targets"] == 260
    with w.store._connect(write=True) as db:
        db.execute("DROP TABLE graph_mutation_counts")
        db.execute("UPDATE graph_mutations_schema SET version=2")
    reopened = MutationReceipts(w)
    assert reopened.read(identity)["targets"] == 260
    with w.store._connect() as db:
        seen = []
        db.set_trace_callback(seen.append)
        assert reopened._read(db, identity)["targets"] == 260
        assert all("graph_mutation_targets" not in q for q in seen)


@pytest.fixture
def graph(tmp_path):
    workspace = GraphWorkspace(GraphStore.open(tmp_path, GraphScope("user", "editor", "project")))
    workspace.acquire("worker")
    workspace.record_page(
        "worker",
        [{"guid": GUID, "path": PATH, "kind": "asset", "source_format": "none"}],
        {},
        "seen",
    )
    return workspace, MutationReceipts(workspace)


def probe(stamp="original", present=True):
    return {
        "path": PATH,
        "guid": GUID if present else "",
        "present": present,
        "folder": False,
        "stamp": stamp if present else None,
        "dependency": "dependency" if present else None,
    }


def begin(receipts):
    return receipts.begin([probe()], {"epoch": "epoch", "revision": 3})["id"]


def test_receipt_survives_restart_and_separates_unknown_outcome(graph):
    workspace, receipts = graph
    identity = begin(receipts)
    receipts.finish(identity, "unknown", "tool_response")
    restored = MutationReceipts(GraphWorkspace(workspace.store))
    assert restored.read(identity)["outcome"] == "unknown"
    assert restored.read(identity)["state"] == "pending"
    assert restored.read(identity)["mutation_confirmed"] is False


def test_changed_file_needs_import_event_even_when_graph_versions_match(graph):
    workspace, receipts = graph
    identity = begin(receipts)
    receipts.finish(identity, "accepted", "tool_response")
    workspace.clean_asset("worker", GUID, version=probe("changed"))
    assert (
        receipts.check_targets(identity, [probe("changed")], replacement_epoch=False)
        == "awaiting_import"
    )
    receipts.events(identity, [{"path": PATH, "revision": 4, "file_stamp": "changed"}], "epoch", 4)
    assert receipts.check_targets(identity, [probe("changed")], replacement_epoch=False) is None


def test_noop_does_not_require_import_or_refresh(graph):
    workspace, receipts = graph
    identity = begin(receipts)
    receipts.finish(identity, "accepted", "tool_response")
    workspace.clean_asset("worker", GUID, version=probe())
    assert receipts.check_targets(identity, [probe()], replacement_epoch=False) is None


def test_recollection_skips_other_current_targets_in_the_same_page(graph):
    workspace, receipts = graph
    identity = begin(receipts)
    current = {**probe(), "guid": "b" * 32, "path": "Assets/Current.asset"}
    workspace.record_page(
        "worker", [{**current, "kind": "asset", "source_format": "none"}], {}, "seen"
    )
    workspace.clean_asset("worker", GUID, version=probe())
    workspace.clean_asset("worker", current["guid"], version=current)
    assert receipts.request_collection(identity, [probe("changed"), current])
    assert [row["guid"] for row in workspace.dirty_assets()] == [GUID]


def test_late_collection_stays_pending_and_delete_requires_journal(graph):
    workspace, receipts = graph
    identity = begin(receipts)
    receipts.finish(identity, "accepted", "tool_response")
    receipts.events(identity, [{"path": PATH, "revision": 4, "file_stamp": "changed"}], "epoch", 4)
    assert (
        receipts.check_targets(identity, [probe("changed")], replacement_epoch=False)
        == "awaiting_collection"
    )
    assert (
        receipts.check_targets(identity, [probe(present=False)], replacement_epoch=False)
        == "awaiting_collection"
    )
    workspace.remove_path("worker", PATH)
    assert receipts.check_targets(identity, [probe(present=False)], replacement_epoch=False) is None


def test_receipts_are_scope_owned_and_finish_is_immutable(graph, tmp_path):
    _, receipts = graph
    identity = begin(receipts)
    other = MutationReceipts(
        GraphWorkspace(GraphStore.open(tmp_path, GraphScope("other", "editor", "project")))
    )
    with pytest.raises(ValueError):
        other.read(identity)
    receipts.finish(identity, "accepted", "tool_response")
    assert receipts.finish(identity, "accepted", "tool_response")["outcome"] == "accepted"
    with pytest.raises(RevisionConflict):
        receipts.finish(identity, "failed", "tool_response")


def test_incident_delta_is_paged_and_keeps_authored_evidence(graph):
    workspace, receipts = graph
    store = workspace.store
    store.put_declaration(
        "manual", "asset:" + GUID, Edge("target-a", "declared"), expected_version=0
    )
    identity = begin(receipts)
    receipts.finish(identity, "accepted", "tool_response")
    store.put_declaration(
        "manual", "asset:" + GUID, Edge("target-b", "declared"), expected_version=1
    )
    receipts.complete(identity, {"epoch": "epoch", "revision": 3}, store.status()["revision"])
    page = receipts.diff(identity, limit=1)
    assert page["changes"][0]["change"] == "modified"
    assert page["historical"]
    assert store.declarations()[0]["version"] == 2
    assert receipts.release(identity)
    assert store.declarations()[0]["version"] == 2


def test_saved_snapshot_listing_migrates_receipt_ownership_and_skips_hidden_history(graph):
    from services.reference_graph.queries import GraphQueries
    from tests.test_reference_graph_sql_work import measure

    workspace, receipts = graph
    store, queries = workspace.store, workspace.queries()
    saved = sorted(
        queries.snapshot(name="Mutation incident evidence")["snapshot"]["id"] for _ in range(2)
    )
    abandoned = queries.snapshot(name="undelivered")["snapshot"]["id"]
    queries.abandon(abandoned)

    def first_page_steps():
        with store.read_snapshot(), store._connect() as db:
            page, steps, _ = measure(db, lambda: queries.snapshots(limit=1))
        assert [item["id"] for item in page["snapshots"]] == saved[:1]
        assert page["next_after"] == saved[0]
        return steps

    small = first_page_steps()
    # Reconstruct the v6 layout with before/after snapshots and pending receipts.
    with store._connect(write=True) as db:
        db.execute("DROP INDEX graph_saved_snapshots")
        db.execute("ALTER TABLE graph_snapshots DROP COLUMN visibility")
        db.execute("UPDATE graph_queries_schema SET version=6")
        for index in range(5000):
            receipt = f"000-{index}"
            before, after = receipt + "-before", receipt + "-after" if index % 2 else None
            for snapshot in (before, after):
                if snapshot:
                    db.execute(
                        "INSERT INTO graph_snapshots VALUES (?,'',1,'ready',0,'{}',0)", (snapshot,)
                    )
            db.execute(
                "INSERT INTO graph_mutations VALUES (?,?,?,?,?,?,?,?,?,?)",
                (
                    receipt,
                    "open" if after is None else "synchronized",
                    "unknown",
                    "not_reported",
                    "{}",
                    "{}",
                    before,
                    after,
                    None,
                    0,
                ),
            )
    queries = GraphQueries(store)
    large = first_page_steps()
    print(f"saved snapshot page VM instructions before/after 5000 receipts: {small}/{large}")
    assert large <= small * 2
    page = queries.snapshots(limit=1, after=saved[0])
    assert [item["id"] for item in page["snapshots"]] == saved[1:]
    assert page["next_after"] is None
    assert not queries.delete_snapshot("000-0-before")
    assert not queries.delete_snapshot("000-1-after")
    assert receipts.release("000-1")
    assert queries.delete_snapshot(saved[1])
    assert [item["id"] for item in queries.snapshots()["snapshots"]] == saved[:1]


class Native:
    def __init__(self):
        self.revision = 0
        self.stamp = "original"
        self.present = True
        self.failed = False
        self.events = []

    def edit(self, *, imported=True, present=True):
        self.stamp = "changed"
        self.present = present
        if imported:
            self.revision += 1
            self.events.append(
                {
                    "path": PATH,
                    "revision": self.revision,
                    "deleted": not present,
                    "file_stamp": self.stamp if present else None,
                }
            )

    def asset(self):
        return {
            "guid": GUID,
            "path": PATH,
            "kind": "asset",
            "source_format": "none",
            "present": self.present,
        }

    async def __call__(self, instance, params):
        response = {
            "instance_id": instance,
            "project_id": "project",
            "epoch": getattr(self, "epoch", "epoch"),
            "revision": self.revision,
            "compilation_failed": self.failed,
            "ignore_state": "available",
            "ignore_revision": getattr(self, "ignore_revision", 0),
        }
        action = params["action"]
        if action == "ignore_rules":
            response.update(snapshot="ignore", files=[], next_offset=None)
        elif action == "inventory":
            response.update(
                snapshot="snapshot", assets=[self.asset()] if self.present else [], next_offset=None
            )
        elif action == "changes":
            response.update(
                requires_census=False,
                changes=[row for row in self.events if row["revision"] > params["after"]],
                next_after=self.revision,
                has_more=False,
            )
        elif action == "asset":
            response.update(self.asset())
        elif action == "dependencies":
            response.update(
                self.asset(),
                fingerprint="dependency",
                file_stamp=self.stamp,
                targets=[],
                snapshot="dependencies",
                next_offset=None,
            )
        elif action == "probe":
            response["targets"] = [
                {**probe(self.stamp, self.present), "path": path} for path in params["paths"]
            ]
        return response


class Context:
    def __init__(self, service):
        self.instance = "editor"
        self.fastmcp = SimpleNamespace(_reference_graph_service=service)

    async def get_state(self, name):
        return self.instance if name == "unity_instance" else None


def install_native_target(monkeypatch):
    from services.registry import operation_invocation as invocation
    from services.registry.operation_scheduler import OperationScope
    from services.registry.operation_target import OperationTarget

    async def target(*args, **kwargs):
        return OperationTarget(
            OperationScope("local", "receipt-editor", "generation"), lambda: True, True
        )

    monkeypatch.setattr(invocation, "capture_target", target)


@pytest_asyncio.fixture
async def service_graph(tmp_path, monkeypatch):
    install_native_target(monkeypatch)
    monkeypatch.setattr(config, "http_remote_hosted", False)
    native = Native()
    service = ReferenceGraphService(tmp_path, send=native)
    monkeypatch.setattr(service, "start", lambda *_, **__: None)
    ctx = Context(service)
    entry, _ = await service.resolve(ctx, "status")
    assert await entry.engine.reconcile()
    yield service, native, ctx, entry
    await service.aclose()


async def call(service, ctx, action, **options):
    return (await service.execute(ctx, action, options))["data"]


@pytest.mark.asyncio
async def test_delayed_import_failed_compilation_and_noop(service_graph):
    service, native, ctx, entry = service_graph
    receipt = (await call(service, ctx, "begin_mutation", paths=[PATH]))["receipt"]
    await call(service, ctx, "finish_mutation", id=receipt["id"], outcome="accepted")
    native.edit(imported=False)
    result = await call(service, ctx, "await_mutation", id=receipt["id"])
    assert result["pending_reason"] == "awaiting_import"
    native.edit()
    native.failed = True
    assert (await call(service, ctx, "await_mutation", id=receipt["id"]))[
        "pending_reason"
    ] == "editor_not_ready"
    native.failed = False
    assert await entry.engine.reconcile()
    result = await call(service, ctx, "await_mutation", id=receipt["id"])
    assert result["receipt"]["state"] == "synchronized"
    assert result["receipt"]["mutation_confirmed"] is False  # caller assertion
    noop = (await call(service, ctx, "begin_mutation", paths=[PATH]))["receipt"]
    await call(service, ctx, "finish_mutation", id=noop["id"], outcome="accepted")
    assert (await call(service, ctx, "await_mutation", id=noop["id"]))["receipt"][
        "state"
    ] == "synchronized"


@pytest.mark.asyncio
async def test_cancelled_wait_preserves_receipt_and_scope_isolation(service_graph):
    service, native, ctx, entry = service_graph
    identity = (await call(service, ctx, "begin_mutation", paths=[PATH]))["receipt"]["id"]
    await call(service, ctx, "finish_mutation", id=identity, outcome="unknown")
    native.edit(imported=False)
    task = asyncio.create_task(call(service, ctx, "await_mutation", id=identity, wait_seconds=3600))
    await asyncio.sleep(0.03)
    task.cancel()
    with pytest.raises(asyncio.CancelledError):
        await task
    assert entry.workspace.mutations().read(identity)["state"] == "pending"
    ctx.instance = "other-editor"
    with pytest.raises(ValueError, match="scope"):
        await call(service, ctx, "await_mutation", id=identity)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "response,expected",
    [
        ({"success": True}, "accepted"),
        ({"success": False, "message": "connection closed"}, "unknown"),
        ({"success": False, "message": "invalid property"}, "failed"),
    ],
)
async def test_write_boundary_records_once_and_preserves_native_outcome(
    service_graph, response, expected
):
    service, native, ctx, entry = service_graph
    calls = []

    async def invoke():
        calls.append("write")
        native.edit()
        return response

    result = await tracked_mutation(
        ctx, ctx.instance, "manage_asset", {"action": "modify", "path": PATH}, invoke
    )
    assert calls == ["write"]
    assert result["success"] == response["success"]
    receipt = result["data"]["reference_graph"]
    assert receipt["outcome"] == expected
    assert await entry.engine.reconcile()
    observed = await call(service, ctx, "await_mutation", id=receipt["id"])
    assert observed["receipt"]["state"] == "synchronized"
    assert observed["receipt"]["mutation_confirmed"] == (expected == "accepted")


@pytest.mark.asyncio
async def test_inactive_graph_and_preview_make_no_extra_requests(service_graph):
    service, native, ctx, entry = service_graph
    entry.watching = False
    native.__call__ = lambda *_: pytest.fail("unexpected native query")

    async def invoke():
        return {"success": True}

    assert await tracked_mutation(
        ctx, ctx.instance, "manage_asset", {"action": "modify", "path": PATH}, invoke
    ) == {"success": True}
    assert (
        target_paths(
            "manage_script",
            {
                "action": "apply_text_edits",
                "path": "Assets",
                "name": "X",
                "options": {"preview": True},
            },
        )
        is None
    )


@pytest.mark.asyncio
async def test_preparation_reprobes_a_moving_import_checkpoint_without_replaying_write(
    service_graph, monkeypatch
):
    # Given: an import lands after resolution but before the target probe.
    _, native, ctx, entry = service_graph
    collect = entry.collect
    probes = []
    writes = []

    async def moving(action, **options):
        if action == "probe":
            probes.append(action)
            if len(probes) == 1:
                native.edit()
        return await collect(action, **options)

    monkeypatch.setattr(entry, "collect", moving)

    async def invoke():
        writes.append("write")
        native.edit()
        return {"success": True}

    # When: the automatic boundary prepares and dispatches one mutation.
    result = await tracked_mutation(
        ctx, ctx.instance, "manage_asset", {"action": "modify", "path": PATH}, invoke
    )

    # Then: a fresh baseline is captured before the sole write.
    assert len(probes) == 2
    assert writes == ["write"]
    assert result["data"]["reference_graph"]["state"] == "pending"
    receipt = entry.workspace.mutations().read(result["data"]["reference_graph"]["id"])
    assert receipt["baseline"]["revision"] == 1


@pytest.mark.asyncio
async def test_receipt_metadata_survives_unrelated_graph_progress(service_graph, monkeypatch):
    # Given: a background worker publishes between source-list reads.
    service, _, ctx, entry = service_graph
    store = entry.workspace.store
    sources = store.sources

    def progressing_sources(*, bounded=False):
        if getattr(store._read_local, "snapshot", None) is None:
            with store._connect(write=True) as connection:
                store._bump(connection)
        return sources(bounded=bounded)

    monkeypatch.setattr(store, "sources", progressing_sources)

    # When: a receipt captures its own durable before snapshot.
    result = await call(service, ctx, "begin_mutation", paths=[PATH])

    # Then: unrelated publication cannot lose the newly prepared receipt ID.
    receipt = result["receipt"]
    assert receipt["state"] == "open"
    assert receipt["targets"] == 1
    assert entry.workspace.mutations().read(receipt["id"])["id"] == receipt["id"]


@pytest.mark.asyncio
async def test_continuously_moving_preparation_stays_unavailable_and_dispatches_once(
    service_graph, monkeypatch
):
    # Given: every probe observes another import revision.
    _, native, ctx, entry = service_graph
    collect = entry.collect
    probes = []
    writes = []

    async def moving(action, **options):
        if action == "probe":
            probes.append(action)
            native.edit()
        return await collect(action, **options)

    monkeypatch.setattr(entry, "collect", moving)

    async def invoke():
        writes.append("write")
        return {"success": True}

    # When: preparation cannot reach a stable checkpoint within its read budget.
    result = await tracked_mutation(
        ctx, ctx.instance, "manage_asset", {"action": "modify", "path": PATH}, invoke
    )

    # Then: the native result is preserved and tracking failure stays explicit.
    assert len(probes) == 3
    assert writes == ["write"]
    assert result["success"] is True
    assert result["data"]["reference_graph"] == {
        "state": "unavailable",
        "reason": "RevisionConflict",
    }


@pytest.mark.asyncio
async def test_receipt_metadata_still_refuses_a_changed_external_source_grant(
    service_graph, monkeypatch, tmp_path
):
    # Given: a valid source participates in the before snapshot.
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_LOCAL_ROOTS", json.dumps([str(tmp_path)]))
    service, _, ctx, entry = service_graph
    store = entry.workspace.store
    store.set_source(
        "external:fixture", {"root": str(tmp_path), "include": ["*.json"]}, expected_version=0
    )
    collect = entry.collect

    async def revoked(action, **options):
        result = await collect(action, **options)
        if action == "probe":
            store.set_source("external:fixture", {}, expected_version=1, enabled=False)
        return result

    monkeypatch.setattr(entry, "collect", revoked)

    # When: the source grant changes during preparation.
    # Then: the new metadata fence still fails closed.
    with pytest.raises(RevisionConflict, match="source grants"):
        await call(service, ctx, "begin_mutation", paths=[PATH])


def test_append_target_pages_has_no_total_target_cap(graph):
    _, receipts = graph
    identity = begin(receipts)
    for page in range(3):
        targets = [{**probe(), "path": f"Assets/Page{page}/{index}.asset"} for index in range(1000)]
        receipts.add(identity, targets, {"epoch": "epoch", "revision": 3})
    assert receipts.read(identity)["targets"] == 3001
    assert receipts.release(identity)


def test_append_decodes_each_incident_edge_once_across_pages(graph, monkeypatch):
    from services.reference_graph.queries import GraphQueries
    from tests.test_reference_graph_sql_work import measure

    workspace, receipts = graph
    targets = [{**probe(), "path": f"Assets/{i}.asset", "guid": f"{i:032x}"} for i in range(16)]
    for target in targets:
        workspace.store.put_declaration(
            target["guid"],
            "asset:" + target["guid"],
            Edge("outside", "declared"),
            expected_version=0,
        )
    decoded = []
    evidence = GraphQueries._evidence

    def record(row):
        decoded.append(row["id"])
        return evidence(row)

    monkeypatch.setattr(GraphQueries, "_evidence", staticmethod(record))
    capture = receipts._capture
    steps = []

    def measured_capture(connection, *args):
        result, vm_steps, _ = measure(connection, lambda: capture(connection, *args))
        steps.append(vm_steps)
        return result

    monkeypatch.setattr(receipts, "_capture", measured_capture)
    baseline = {"epoch": "epoch", "revision": 3}
    receipt = receipts.begin(targets[:1], baseline)["id"]
    for target in targets[1:]:
        receipts.add(receipt, [target], baseline)
    assert len(decoded) == 16
    assert len(set(decoded)) == 16
    print(f"incremental incident capture VM instructions per page: {steps[1:]}")
    assert max(steps[1:]) <= min(steps[1:]) * 2
    receipts.add(receipt, targets, baseline)
    assert len(decoded) == 16
    with workspace.store._connect() as db:
        assert (
            db.execute(
                "SELECT captured FROM graph_snapshots JOIN graph_mutations ON before_snapshot=graph_snapshots.id "
                "WHERE graph_mutations.id=?",
                (receipt,),
            ).fetchone()[0]
            == 16
        )


def test_append_shared_edge_rollback_and_after_capture(graph, monkeypatch):
    from services.reference_graph.queries import GraphQueries

    workspace, receipts = graph
    store = workspace.store
    second = {**probe(), "path": "Assets/Sub/Second.asset", "guid": "b" * 32}
    workspace.record_page(
        "worker", [{**second, "kind": "asset", "source_format": "none"}], {}, "seen"
    )
    owner, other = "asset:" + GUID, "asset:" + second["guid"]
    store.put_declaration("shared", owner, Edge(other, "declared"), expected_version=0)
    store.put_declaration("self", other, Edge(other, "declared"), expected_version=0)
    identity = begin(receipts)
    baseline = {"epoch": "epoch", "revision": 3}
    page = [second, {"path": "Assets/Sub", "folder": True}]
    evidence = GraphQueries._evidence
    decoded = []

    def verify_row(row):
        assert row["owner"] == other
        decoded.append(row["id"])
        return evidence(row)

    with monkeypatch.context() as patch:

        def interrupted(row):
            verify_row(row)
            raise InterruptedError("capture interrupted")

        patch.setattr(GraphQueries, "_evidence", staticmethod(interrupted))
        with pytest.raises(InterruptedError):
            receipts.add(identity, page, baseline)
        assert receipts.read(identity)["targets"] == 1
        patch.setattr(GraphQueries, "_evidence", staticmethod(verify_row))
        assert receipts.add(identity, page, baseline)["targets"] == 3
        assert decoded == ["declared:self"] * 2
    store.remove_declaration("shared", expected_version=1)
    with pytest.raises(RevisionConflict, match="Graph changed"):
        receipts.add(identity, [second], baseline)
    receipts.finish(identity, "accepted", "tool_response")
    receipts.complete(identity, baseline, store.status()["revision"])
    assert [(item["id"], item["change"]) for item in receipts.diff(identity)["changes"]] == [
        ("declared:shared", "removed")
    ]


def test_previous_import_of_same_path_cannot_certify_later_unimported_bytes(graph):
    workspace, receipts = graph
    identity = begin(receipts)
    receipts.finish(identity, "accepted", "tool_response")
    receipts.events(identity, [{"path": PATH, "file_stamp": "imported", "revision": 4}], "epoch", 4)
    workspace.clean_asset("worker", GUID, version=probe("unimported"))
    assert (
        receipts.check_targets(identity, [probe("unimported")], replacement_epoch=False)
        == "awaiting_import"
    )


def test_validation_cursor_survives_restart_but_resets_on_changed_revision(graph):
    workspace, receipts = graph
    identity = begin(receipts)
    native = {"epoch": "epoch", "revision": 3}
    revision = workspace.store.status()["revision"]
    receipts.validation(identity, native, revision, PATH)
    restored = MutationReceipts(GraphWorkspace(workspace.store))
    assert restored.validation(identity, native, revision) == PATH
    assert restored.validation(identity, {**native, "revision": 4}, revision) == ""


def test_legacy_upgrade_backfills_only_receipt_targets(graph):
    workspace, _ = graph
    other = "b" * 32
    workspace.record_page(
        "worker",
        [{"guid": other, "path": "Assets/Other.asset", "kind": "asset", "source_format": "none"}],
        {},
        "seen",
    )
    for guid in (GUID, other):
        workspace.clean_asset("worker", guid)
    with workspace.store._connect(write=True) as connection:
        connection.execute("DROP TABLE graph_collected_versions")
        connection.execute("UPDATE graph_workspace SET version=5")
    restored = GraphWorkspace(workspace.store)
    assert restored.dirty_assets() == []
    begin(MutationReceipts(restored))
    assert [asset["guid"] for asset in restored.dirty_assets()] == [GUID]


def test_native_receipt_and_compiler_metadata_use_read_permission():
    from services.operation_permissions import Permission, required_permissions

    for action in ("probe", "compilation", "begin_mutation", "await_mutation"):
        assert required_permissions("manage_reference_graph", {"action": action}, native=True) == {
            Permission.READ
        }


@pytest.mark.asyncio
async def test_guid_targets_are_native_verified_and_lost_response_stays_unknown(service_graph):
    from services.reference_graph.mutation_tracking import mark_uncertain_dispatch

    service, _, ctx, _ = service_graph
    result = await call(service, ctx, "begin_mutation", guids=[GUID])
    assert result["receipt"]["targets"] == 1

    async def recovered():
        mark_uncertain_dispatch()
        return {"success": True, "message": "State observed after reconnect"}

    response = await tracked_mutation(
        ctx, ctx.instance, "manage_asset", {"action": "modify", "path": PATH}, recovered
    )
    assert response["success"]
    assert response["data"]["reference_graph"]["outcome"] == "unknown"


@pytest.mark.asyncio
async def test_actual_reload_recovery_boundary_does_not_confirm_dispatch(
    service_graph, monkeypatch
):
    from services.tools import refresh_unity

    _, _, ctx, _ = service_graph
    calls = []

    async def send(*_, **__):
        calls.append("write")
        return {"success": False, "error": "connection closed"}

    async def verified():
        return {"success": True, "data": {"read_back": True}}

    monkeypatch.setattr(refresh_unity.unity_transport, "send_with_unity_instance", send)
    response = await refresh_unity.send_mutation(
        ctx,
        ctx.instance,
        "manage_asset",
        {"action": "modify", "path": PATH},
        verify_after_disconnect=verified,
    )
    assert calls == ["write"] and response["success"]
    assert response["data"]["read_back"]
    assert response["data"]["reference_graph"]["outcome"] == "unknown"


@pytest.mark.asyncio
async def test_release_is_not_blocked_by_another_requests_long_wait(service_graph):
    service, native, ctx, _ = service_graph
    identity = (await call(service, ctx, "begin_mutation", paths=[PATH]))["receipt"]["id"]
    await call(service, ctx, "finish_mutation", id=identity, outcome="unknown")
    native.edit(imported=False)
    task = asyncio.create_task(call(service, ctx, "await_mutation", id=identity, wait_seconds=3600))
    try:
        await asyncio.sleep(0.03)
        released = await asyncio.wait_for(
            call(service, ctx, "release_mutation", id=identity), timeout=watchdog_timeout()
        )
        assert released["released"]
        with pytest.raises(ValueError, match="released"):
            await task
    finally:
        if not task.done():
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)


@pytest.mark.asyncio
async def test_sqlite_prepare_failure_preserves_write(service_graph, monkeypatch):
    service, _, ctx, _ = service_graph
    writes = []

    async def unavailable(*args, **kwargs):
        raise sqlite3.OperationalError("database is locked")

    async def invoke():
        writes.append(1)
        return {"success": True, "data": {"native": "kept"}}

    monkeypatch.setattr(service, "execute", unavailable)
    response = await tracked_mutation(
        ctx, ctx.instance, "manage_asset", {"action": "modify", "path": PATH}, invoke
    )
    assert writes == [1]
    assert response["success"] is True
    assert response["data"]["reference_graph"]["state"] == "unavailable"


@pytest.mark.asyncio
async def test_sqlite_finish_failure_preserves_native_response(service_graph, monkeypatch):
    _, _, ctx, entry = service_graph
    writes = []

    def unavailable(*args, **kwargs):
        raise sqlite3.OperationalError("database or disk is full")

    async def invoke():
        writes.append(1)
        monkeypatch.setattr(entry.workspace.mutations(), "finish", unavailable)
        return {"success": True, "data": {"native": "kept"}}

    try:
        response = await tracked_mutation(
            ctx, ctx.instance, "manage_asset", {"action": "modify", "path": PATH}, invoke
        )
    finally:
        assert writes == [1]
    assert response["success"] is True
    assert response["data"]["native"] == "kept"
    assert response["data"]["reference_graph"]["state"] == "unconfirmed"


class DuplicateNative(Native):
    copied_guid = "b" * 32
    copied_path = "Assets/Receipt 1.asset"

    def __init__(self):
        super().__init__()
        self.copied = False

    def copy(self):
        self.copied = True
        self.revision += 1
        self.events.append(
            {
                "path": self.copied_path,
                "revision": self.revision,
                "deleted": False,
                "file_stamp": "copied",
            }
        )

    async def __call__(self, instance, params):
        if params["action"] == "copy_destination":
            return {"instance_id": instance, "project_id": "project", "path": self.copied_path}
        result = await super().__call__(instance, params)
        copied = {
            "guid": self.copied_guid,
            "path": self.copied_path,
            "kind": "asset",
            "source_format": "none",
            "present": True,
        }
        if params["action"] == "inventory" and self.copied:
            result["assets"].append(copied)
        elif params["action"] == "asset" and params["path"] == self.copied_path:
            result.update(copied)
        elif params["action"] == "dependencies":
            result["targets"] = ["c" * 32]
            if params["guid"] == self.copied_guid:
                result.update(copied, file_stamp="copied")
        elif params["action"] == "probe":
            result["targets"] = [
                {
                    **probe("copied", present=self.copied),
                    "path": path,
                    "guid": self.copied_guid if self.copied else "",
                }
                if path == self.copied_path
                else {**probe(), "path": path}
                for path in params["paths"]
            ]
        return result


@pytest.mark.asyncio
async def test_duplicate_without_destination_includes_created_asset(tmp_path, monkeypatch):
    from services.tools import manage_asset

    monkeypatch.setattr(config, "http_remote_hosted", False)
    install_native_target(monkeypatch)
    native = DuplicateNative()
    service = ReferenceGraphService(tmp_path, send=native)
    monkeypatch.setattr(service, "start", lambda *_, **__: None)
    ctx = Context(service)
    writes = []

    async def send(*args, **kwargs):
        assert kwargs["retry_on_reload"] is False
        writes.append(1)
        native.copy()
        return {"success": True, "data": {"path": native.copied_path, "guid": native.copied_guid}}

    monkeypatch.setattr(manage_asset, "send_with_unity_instance", send)
    try:
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        response = await manage_asset._send_asset(
            ctx, ctx.instance, {"action": "duplicate", "path": PATH}
        )
        assert writes == [1]
        receipt_id = response["data"]["reference_graph"]["id"]
        assert await entry.engine.reconcile()
        result = await call(service, ctx, "await_mutation", id=receipt_id)
        assert result["receipt"]["state"] == "synchronized"
        # Reopen the workspace after status, before constructing either reader.
        entry.workspace._mutations = entry.workspace._queries = None
        with entry.workspace.store._connect(write=True) as stage:
            stage.execute("INSERT INTO graph_mutation_stage VALUES ('interrupted')")
        with entry.workspace.store._connect(write=True) as writer:
            writer.execute("UPDATE graph_mutations SET created=created WHERE id=?", (receipt_id,))
            cold = ReferenceGraphService(tmp_path, send=native)
            monkeypatch.setattr(cold, "start", lambda *_, **__: None)
            try:
                delta = await call(cold, Context(cold), "mutation_diff", id=receipt_id)
            finally:
                await cold.aclose()
        entry.workspace.mutations()
        with entry.workspace.store._connect() as reader:
            assert not reader.execute("SELECT id FROM graph_mutation_stage").fetchone()
        assert any(
            change["after"] and change["after"]["owner"] == "asset:" + native.copied_guid
            for change in delta["changes"]
        ), delta
    finally:
        await service.aclose()


def test_create_folder_is_a_tracked_asset_mutation():
    assert target_paths(
        "manage_asset", {"action": "create_folder", "path": "Assets/NewFolder"}
    ) == ["Assets/NewFolder"]


@pytest.mark.asyncio
async def test_actual_structured_edit_action_creates_receipt(service_graph, monkeypatch):
    from services.tools import refresh_unity

    _, _, ctx, _ = service_graph
    writes = []

    async def send(*args, **kwargs):
        writes.append(1)
        return {"success": True}

    monkeypatch.setattr(refresh_unity.unity_transport, "send_with_unity_instance", send)
    response = await refresh_unity.send_mutation(
        ctx,
        ctx.instance,
        "manage_script",
        {"action": "edit", "path": "Assets", "name": "Receipt", "edits": []},
    )
    assert writes == [1]
    assert response.get("data", {}).get("reference_graph"), response


@pytest.mark.asyncio
async def test_changeset_lookup_failure_reports_missing_tracking(service_graph, monkeypatch):
    from services.tools import script_change_set

    _, _, ctx, _ = service_graph
    calls = []

    async def send(sender, instance, command, params, **kwargs):
        calls.append(params["action"])
        if params["action"] == "get_change_set":
            return {"success": False, "message": "Temporary read unavailable"}
        return {"success": True, "data": {"phase": "applied"}}

    monkeypatch.setattr(script_change_set, "send_with_unity_instance", send)
    response = await script_change_set.script_change_set(ctx, "apply", change_set_id="a" * 32)
    assert calls == ["get_change_set", "apply_change_set"]
    assert response["success"] is True
    assert response["data"].get("reference_graph", {}).get("state") == "unavailable", response


@pytest.mark.parametrize(
    "path",
    [
        "Packages/com.example/C:/Windows/win.ini",
        "Packages/com.example/C:Windows/win.ini",
        "Packages/com.example/file.asset:stream",
        "Assets/file.asset:stream",
        "Packages/com.example/../outside",
        "Packages/com.example//outside",
        "Packages/com.example/\\\\host\\share",
        "C:/Assets/file.asset",
        "//host/share/Assets/file.asset",
        "asset:" + GUID,
    ],
)
def test_mutation_paths_reject_filesystem_roots_and_alternate_streams(path):
    with pytest.raises(ValueError, match="relative asset paths"):
        MutationReceipts.paths([path])


def test_mutation_paths_preserve_project_relative_assets_and_registered_package_references():
    MutationReceipts.paths(["Assets/Receipt.asset", "Packages/com.example/Runtime/Receipt.asset"])


@pytest.mark.asyncio
async def test_mutation_probe_rejects_escape_before_native_collection():
    from services.reference_graph.mutation_service import probe as collect_probe

    class Entry:
        async def collect(self, *args, **kwargs):
            pytest.fail("Invalid path reached the native collector")

    with pytest.raises(ValueError, match="relative asset paths"):
        await collect_probe(Entry(), ["Packages/com.example/C:/Windows/win.ini"])


def test_receipt_snapshots_cannot_be_deleted_or_released_as_queries(graph):
    workspace, receipts = graph
    identity = begin(receipts)
    with workspace.store._connect() as connection:
        before = connection.execute(
            "SELECT before_snapshot FROM graph_mutations WHERE id=?", (identity,)
        ).fetchone()[0]
    assert not receipts.queries.delete_snapshot(before)
    assert not receipts.queries.release(before)
    receipts.finish(identity, "accepted", "tool_response")
    receipts.complete(
        identity, {"epoch": "epoch", "revision": 3}, workspace.store.status()["revision"]
    )
    result = receipts.diff(identity)
    after = result["after"]["id"]
    assert not receipts.queries.delete_snapshot(after)
    assert not receipts.queries.release(after)
    assert receipts.diff(identity) == result
    assert receipts.release(identity)
    with workspace.store._connect() as connection:
        assert (
            connection.execute(
                "SELECT count(*) FROM graph_snapshots WHERE id IN (?,?)", (before, after)
            ).fetchone()[0]
            == 0
        )


@pytest.mark.asyncio
async def test_probe_admits_one_page_before_native_without_a_live_transaction(graph, monkeypatch):
    from contextlib import contextmanager
    from services.reference_graph.mutation_service import probe as collect_probe

    workspace, _ = graph
    workspace.admission()  # Warm the same compiled policy as normal watcher traffic.
    connect = workspace.store._connect
    connections, selects = [], []
    active = 0

    @contextmanager
    def counted(**options):
        nonlocal active
        with connect(**options) as db:
            connections.append(options)
            active += 1
            db.set_trace_callback(
                lambda sql: selects.append(sql) if sql.startswith("SELECT") else None
            )
            try:
                yield db
            finally:
                active -= 1

    monkeypatch.setattr(workspace.store, "_connect", counted)
    paths = [f"Assets/{i}.asset" for i in range(1000)]

    async def collect(action, **options):
        assert active == 0
        assert action == "probe"
        return {
            "epoch": "epoch",
            "revision": 1,
            "targets": [{"path": path} for path in options["paths"]],
        }

    rows, _, _ = await collect_probe(SimpleNamespace(workspace=workspace, collect=collect), paths)
    assert [row["path"] for row in rows] == paths
    assert len(connections) == 1
    assert len(selects) == 2


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "key,value", [("policy", {"version": 5, "exclude": []}), ("ignore_key", "replacement")]
)
async def test_native_probe_cannot_publish_under_changed_admission(
    service_graph, monkeypatch, key, value
):
    service, _, ctx, entry = service_graph
    collect = entry.collect

    async def changed(action, **options):
        response = await collect(action, **options)
        if action == "probe":
            with entry.workspace.store._connect(write=True) as db:
                entry.workspace._set(db, key, value)
        return response

    monkeypatch.setattr(entry, "collect", changed)
    with pytest.raises(RevisionConflict, match="policy changed"):
        await call(service, ctx, "begin_mutation", paths=[PATH])
    with entry.workspace.store._connect() as db:
        assert db.execute("SELECT count(*) FROM graph_mutations").fetchone()[0] == 0


def seed_incident(store, guid, count, *, padding=""):
    with store._connect(write=True) as db:
        owner = "asset:" + guid
        payload = json.dumps({"target": owner, "label": padding})
        db.executemany(
            "INSERT INTO edges VALUES (?,?,'manual',?,'manual',?)",
            (
                (
                    f"hub-{i:05}",
                    owner if i % 2 == 0 else f"node-{i}",
                    owner if i % 2 else f"node-{i}",
                    payload,
                )
                for i in range(count)
            ),
        )
        store._bump(db)


def test_large_before_and_after_are_atomic_and_release_the_actual_writer(graph, monkeypatch):
    from contextlib import closing, contextmanager
    from services.reference_graph import mutation_capture, snapshot_storage
    from services.reference_graph.queries import GraphQueries, _SELECT
    from services.reference_graph.storage_budget import file_lock

    workspace, receipts = graph
    store = workspace.store
    count = 8192
    second = {**probe(), "path": "Assets/Second.asset", "guid": "b" * 32}
    seed_incident(store, second["guid"], count)
    store.put_declaration(
        "original", "asset:" + GUID, Edge("outside", "declared"), expected_version=0
    )
    baseline = {"epoch": "epoch", "revision": 3}
    identity = begin(receipts)
    with store._connect() as db:
        before = receipts._row(db, identity)["before_snapshot"]
        expected = {r["id"]: GraphQueries._evidence(r) for r in db.execute(_SELECT + "1")}
    connect = store._connect
    trace_page = mutation_capture.write_page
    page_count, observed = [], set()
    written = False
    mode = "add"

    def measured(db, member, backing, page):
        nonlocal written
        page_count.append(len(page))
        trace_page(db, member, backing, page)
        written = True

    @contextmanager
    def observing(**options):
        nonlocal written
        with connect(**options) as db:
            yield db
        if options.get("write") and written:
            written = False
            if mode not in observed:
                with connect() as other:
                    stage = other.execute("SELECT id FROM graph_mutation_stage").fetchone()
                    if stage:
                        # Both the cooperative budget lock and SQLite write lock
                        # are available to an independent writer between chunks.
                        with file_lock(type(store.path)(str(store.path) + ".lock"), wait=False):
                            with closing(sqlite3.connect(store.path, timeout=0)) as peer, peer:
                                peer.execute("BEGIN IMMEDIATE")
                                peer.execute("UPDATE graph_meta SET revision=revision")
                        observed.add(mode)
                        assert (
                            other.execute(
                                "SELECT 1 FROM graph_snapshots WHERE id=?", (stage[0],)
                            ).fetchone()
                            is None
                        )
                        row = receipts._row(other, identity)
                        if mode == "add":
                            assert (
                                row["state"] == "open" and receipts.read(identity)["targets"] == 1
                            )
                            assert receipts.queries._snapshot(other, before)["captured"] == 1
                            assert snapshot_storage.backing(other, before) == before
                        else:
                            assert row["state"] == "pending" and row["after_snapshot"] is None

    monkeypatch.setattr(mutation_capture, "write_page", measured)
    monkeypatch.setattr(store, "_connect", observing)
    assert receipts.add(identity, [second], baseline)["targets"] == 2
    with connect() as db:
        assert receipts._row(db, identity)["before_snapshot"] == before
        assert {
            key: json.loads(value)
            for key, value in db.execute(
                "SELECT id,payload FROM graph_snapshot_edges WHERE snapshot=?",
                (snapshot_storage.backing(db, before),),
            )
        } == expected
    assert receipts.add(identity, [second], baseline)["targets"] == 2
    receipts.finish(identity, "unknown")
    mode = "complete"
    receipts.complete(identity, baseline, store.status()["revision"])
    assert {"add", "complete"} == observed
    assert len(page_count) > count // mutation_capture.ROWS
    assert max(page_count) <= mutation_capture.ROWS
    with connect() as db:
        after = receipts._row(db, identity)["after_snapshot"]
        assert {
            key: json.loads(value)
            for key, value in db.execute(
                "SELECT id,payload FROM graph_snapshot_edges WHERE snapshot=?", (after,)
            )
        } == expected
    assert receipts.diff(identity)["changes"] == []
    assert receipts.release(identity)


@pytest.mark.parametrize("failure", ["revision", "admission", "interrupted"])
def test_staged_failure_retries_without_partial_evidence(graph, monkeypatch, failure):
    from services.reference_graph import mutation_capture

    workspace, receipts = graph
    store = workspace.store
    seed_incident(store, GUID, 40, padding="a" * 2048)
    # The byte ceiling, not the row cap, forces several small committed pages.
    monkeypatch.setattr(mutation_capture, "MAX_PAGE_BYTES", 12 * 1024)
    pages = mutation_capture.write_page
    calls = []
    with monkeypatch.context() as patch:

        def disrupt(db, member, backing, page):
            calls.append(len(page))
            pages(db, member, backing, page)
            if len(calls) == 2:
                if failure == "revision":
                    store._bump(db)
                elif failure == "admission":
                    workspace._set(db, "ignore_key", "changed")
                else:
                    raise InterruptedError("cancelled")

        patch.setattr(mutation_capture, "write_page", disrupt)
        with pytest.raises((RevisionConflict, InterruptedError)):
            begin(receipts)
    assert max(calls) < mutation_capture.ROWS
    with store._connect() as db:
        assert db.execute("SELECT count(*) FROM graph_mutations").fetchone()[0] == 0
        assert db.execute("SELECT count(*) FROM graph_snapshots").fetchone()[0] == 0
        assert db.execute("SELECT count(*) FROM graph_mutation_stage").fetchone()[0] == 0
    for attempt in range(2):
        # Abrupt exit after a committed private page, before metadata publication.
        stage = "abandoned-" + str(attempt)
        with store._connect(write=True) as db:
            db.execute("INSERT INTO graph_mutation_stage VALUES (?)", (stage,))
            db.execute("INSERT INTO graph_snapshot_edges VALUES (?,'orphan','{}')", (stage,))
            db.execute("INSERT INTO graph_mutation_owners VALUES (?,'temporary')", (stage,))
        receipts = MutationReceipts(GraphWorkspace(store))
        with store._connect() as db:
            assert db.execute("SELECT count(*) FROM graph_snapshot_edges").fetchone()[0] == 0
            assert db.execute("SELECT count(*) FROM graph_mutation_owners").fetchone()[0] == 0
    assert receipts.read(begin(receipts))["targets"] == 1


def test_append_storage_is_linear_and_incomplete_pages_stay_private(graph, monkeypatch):
    from services.reference_graph import mutation_capture

    workspace, receipts = graph
    store = workspace.store
    baseline = {"epoch": "epoch", "revision": 3}
    targets = [{**probe(), "path": f"Assets/{i}.asset", "guid": f"{i:032x}"} for i in range(4 * 43)]
    for t in targets:
        store.put_declaration(
            t["guid"], "asset:" + t["guid"], Edge("outside", "declared"), expected_version=0
        )
    large = {**probe(), "path": "Assets/Large.asset", "guid": "d" * 32}
    seed_incident(store, large["guid"], 400)
    identity = receipts.begin(targets[:43], baseline)["id"]
    for start in range(43, len(targets), 43):
        receipts.add(identity, targets[start : start + 43], baseline)
    with store._connect() as db:
        before = receipts._row(db, identity)["before_snapshot"]
        assert db.execute("SELECT count(*) FROM graph_snapshot_edges").fetchone()[0] == len(targets)
        assert not db.execute("SELECT 1 FROM graph_reclamation WHERE kind='snapshot'").fetchone()
    write = mutation_capture.write_page
    observed = []

    def interrupt(db, member, backing, page):
        if observed:
            with pytest.raises(RevisionConflict, match="appended"):
                receipts.queries.diff(before, before)
            raise InterruptedError("cut between append packets")
        write(db, member, backing, page)
        if any(kind == "edges" for kind, _, _ in page):
            observed.append(member)

    with monkeypatch.context() as patch:
        patch.setattr(mutation_capture, "write_page", interrupt)
        with pytest.raises(InterruptedError):
            receipts.add(identity, [large], baseline)
    receipts = MutationReceipts(GraphWorkspace(GraphStore(store.path, store.scope)))
    assert receipts.read(identity)["targets"] == len(targets)
    with store._connect() as db:
        assert db.execute("SELECT count(*) FROM graph_snapshot_edges").fetchone()[0] == len(targets)
        assert not db.execute("SELECT 1 FROM graph_mutation_append").fetchone()
    cursor = receipts.queries.diff(before, before, limit=1)["next_cursor"]
    assert cursor is not None
    assert receipts.add(identity, [large], baseline)["targets"] == len(targets) + 1
    receipts = MutationReceipts(GraphWorkspace(GraphStore(store.path, store.scope)))
    with pytest.raises(RevisionConflict, match="membership changed"):
        receipts.queries.diff(before, before, limit=1, cursor=cursor)
    receipts.finish(identity, "unknown")
    receipts.complete(identity, baseline, store.status()["revision"])
    cursor = None
    compared = 0
    while True:
        page = receipts.diff(identity, cursor=cursor)
        compared += page["compared"]
        assert not page["changes"]
        cursor = page["next_cursor"]
        if not cursor:
            break
    assert compared == len(targets) + 400
    assert receipts.release(identity)


def test_append_recovery_bounds_long_keys_across_restarts(graph, monkeypatch):
    from services.reference_graph import mutation_capture

    workspace, receipts = graph
    store = workspace.store
    identity = begin(receipts)
    monkeypatch.setattr(mutation_capture, "MAX_PAGE_BYTES", 8192)
    with store._connect(write=True) as db:
        before = receipts._row(db, identity)["before_snapshot"]
        db.execute("INSERT INTO graph_mutation_stage VALUES ('interrupted')")
        for i in range(16):
            key = f"{i:02}" + "x" * 2048
            db.execute("INSERT INTO graph_snapshot_edges VALUES (?,?,'{}')", (before, key))
            db.execute(
                "INSERT INTO graph_mutation_append VALUES ('interrupted',?,?)", (before, key)
            )
        assert mutation_capture.discard_page(db, "interrupted", 128) == (6, True)
    reopened = MutationReceipts(GraphWorkspace(GraphStore(store.path, store.scope)))
    assert reopened.read(identity)["targets"] == 1
    with store._connect() as db:
        assert not db.execute("SELECT 1 FROM graph_mutation_stage").fetchone()
        assert not db.execute("SELECT 1 FROM graph_mutation_append").fetchone()
        assert not db.execute(
            "SELECT 1 FROM graph_snapshot_edges WHERE snapshot=?", (before,)
        ).fetchone()


def test_large_concurrent_append_and_reopened_completion_share_one_publication(graph):
    from concurrent.futures import ThreadPoolExecutor
    from threading import Barrier
    from services.reference_graph import snapshot_storage

    workspace, receipts = graph
    store = workspace.store
    second = {**probe(), "path": "Assets/Concurrent.asset", "guid": "b" * 32}
    seed_incident(store, second["guid"], 540)
    identity = begin(receipts)
    baseline = {"epoch": "epoch", "revision": 3}
    reopened = MutationReceipts(GraphWorkspace(store))
    barrier = Barrier(2)

    def append(handle):
        barrier.wait(timeout=watchdog_timeout())
        return handle.add(identity, [second], baseline)["targets"]

    def complete(handle):
        barrier.wait(timeout=watchdog_timeout())
        handle.complete(identity, baseline, store.status()["revision"])
        return handle.diff(identity)["after"]["id"]

    with ThreadPoolExecutor(2) as workers:
        assert list(workers.map(append, (receipts, reopened))) == [2, 2]
        receipts.finish(identity, "unknown")
        assert len(set(workers.map(complete, (receipts, reopened)))) == 1
    with store._connect() as db:
        assert db.execute("SELECT count(*) FROM graph_snapshots").fetchone()[0] == 2
        before = receipts._row(db, identity)["before_snapshot"]
        assert (
            db.execute(
                "SELECT count(*) FROM graph_snapshot_edges WHERE snapshot=?",
                (snapshot_storage.backing(db, before),),
            ).fetchone()[0]
            == 540
        )


def test_large_legacy_folder_repairs_resume_without_adopting_foreign_revision(graph, monkeypatch):
    from services.reference_graph import mutation_capture

    workspace, receipts = graph
    store = workspace.store
    count = 500
    with store._connect(write=True) as db:
        db.executemany(
            "INSERT INTO graph_assets VALUES (?,?,?,'seen',0)",
            ((f"{i:032x}", f"Assets/Old/{i}.asset", "{}") for i in range(count)),
        )
    # A failing late repair must never turn a committed begin into a lost ID.
    with monkeypatch.context() as patch:
        patch.setattr(
            mutation_capture, "mark_legacy", lambda *args: pytest.fail("repair after publication")
        )
        receipt = receipts.begin(
            [{"path": "Assets/Old", "folder": True}], {"epoch": "epoch", "revision": 0}
        )
    with store._connect(write=True) as db:
        before = receipts._row(db, receipt["id"])["before_snapshot"]
        published = receipts.queries._snapshot(db, before)["revision"]
    workspace.block_admission()
    workspace.finish_admission("worker")
    calls = []
    mark = mutation_capture.mark_legacy

    def measured(db, guids):
        guids = list(guids)
        calls.append(len(guids))
        return mark(db, guids)

    monkeypatch.setattr(mutation_capture, "mark_legacy", measured)
    from services.reference_graph.operations import cleanup

    reopened = GraphWorkspace(store)
    while cleanup(reopened, before=0, limit=41)["more"]:
        pass
    assert sum(calls) == count and max(calls) <= mutation_capture.ROWS
    with store._connect() as db:
        assert db.execute("SELECT count(*) FROM graph_assets WHERE dirty=0").fetchone()[0] == 0
        assert (
            db.execute("SELECT count(*) FROM graph_mutation_repairs WHERE scheduled=0").fetchone()[
                0
            ]
            == 0
        )
        assert receipts.queries._snapshot(db, before)["revision"] == published

    receipts.finish(receipt["id"], "accepted")
    with pytest.raises(RevisionConflict, match="collection is pending"):
        receipts.complete(
            receipt["id"], {"epoch": "epoch", "revision": 0}, store.status()["revision"]
        )
    assert receipts.for_validation(receipt["id"])[1]
    with store._connect(write=True) as db:
        db.execute("UPDATE graph_assets SET dirty=0")
    assert receipts.for_validation(receipt["id"])[1]  # A missing recorded version is still pending.
    with store._connect(write=True) as db:
        db.execute("INSERT INTO graph_collected_versions SELECT guid,'{}' FROM graph_assets")
    assert not receipts.for_validation(receipt["id"])[1]
    receipts.complete(receipt["id"], {"epoch": "epoch", "revision": 0}, store.status()["revision"])
    assert receipts.read(receipt["id"])["state"] == "synchronized"


@pytest.mark.asyncio
async def test_cancelled_capture_does_not_publish_or_keep_the_writer(graph, monkeypatch):
    import threading
    from services.reference_graph import mutation_capture
    from services.reference_graph.reconcile import cancellable_thread

    workspace, receipts = graph
    seed_incident(workspace.store, GUID, 768)
    ready, resume = threading.Event(), threading.Event()
    write = mutation_capture.write_page
    calls = []

    def pause(db, member, backing, page):
        calls.append(len(page))
        if len(calls) == 2:
            ready.set()
            assert resume.wait(watchdog_timeout())
        write(db, member, backing, page)

    monkeypatch.setattr(mutation_capture, "write_page", pause)
    task = asyncio.create_task(cancellable_thread(begin, receipts))
    try:
        assert await asyncio.to_thread(ready.wait, watchdog_timeout())
        task.cancel()
        await asyncio.sleep(0)
    finally:
        resume.set()
    with pytest.raises(asyncio.CancelledError):
        await task
    with workspace.store._connect(write=True) as db:
        assert db.execute("SELECT count(*) FROM graph_mutations").fetchone()[0] == 0
        assert db.execute("SELECT count(*) FROM graph_mutation_stage").fetchone()[0] == 0


def _exit_during_append(root, scope, identity, target, published):
    import os

    receipts = MutationReceipts(GraphWorkspace(GraphStore.open(root, scope)))
    if not published:
        # The promotion transaction has run all SQL but has not committed yet.
        receipts._read = lambda *args: os._exit(82)
    receipts.add(identity, [target], {"epoch": "epoch", "revision": 3})
    os._exit(83)


@pytest.fixture
def mutation_spawn(monkeypatch):
    """The child imports this module afresh, including the server's tests.timing."""
    import multiprocessing
    from pathlib import Path

    # Other suites may have placed tools/tests ahead of Server/tests since collection.
    monkeypatch.syspath_prepend(str(Path(__file__).resolve().parents[1]))
    return multiprocessing.get_context("spawn")


@pytest.mark.parametrize("published", [False, True])
def test_exit_on_either_side_of_append_publication_preserves_pinned_reader(
    graph, capfd, published, mutation_spawn
):
    from services.reference_graph.operations import cleanup

    workspace, receipts = graph
    store = workspace.store
    target = {**probe(), "guid": "e" * 32, "path": "Assets/Many.asset"}
    seed_incident(store, target["guid"], 270)
    store.put_declaration(
        "prefix", "asset:" + GUID, Edge("outside", "declared"), expected_version=0
    )
    identity = begin(receipts)
    child = mutation_spawn.Process(
        target=_exit_during_append,
        args=(store.path.parent, store.scope, identity, target, published),
    )
    with store.read_snapshot():
        assert receipts.read(identity)["targets"] == 1
        child.start()
        child.join(watchdog_timeout(30))
        try:
            assert child.exitcode == (83 if published else 82), capfd.readouterr().err
        finally:
            if child.is_alive():
                child.terminate()
                child.join(watchdog_timeout())
            child.close()
        assert receipts.read(identity)["targets"] == 1
        with store._connect() as db:
            assert db.execute("SELECT count(*) FROM graph_snapshot_edges").fetchone()[0] == 1
    reopened = GraphWorkspace(GraphStore.open(store.path.parent, store.scope))
    for attempt in range(200):
        limit = 1 if attempt < 2 else 7
        result = cleanup(reopened, before=0, limit=limit)
        assert result["abandoned_staging_removed"] <= limit
        if not result["more"]:
            break
    assert not result["more"]
    recovered = MutationReceipts(reopened)
    assert recovered.read(identity)["targets"] == (2 if published else 1)
    with reopened.store._connect() as db:
        assert not db.execute("SELECT 1 FROM graph_mutation_stage").fetchone()
        assert not db.execute("SELECT 1 FROM graph_mutation_append").fetchone()
        assert db.execute("SELECT count(*) FROM graph_snapshot_edges").fetchone()[0] == (
            271 if published else 1
        )
    assert recovered.add(identity, [target], {"epoch": "epoch", "revision": 3})["targets"] == 2


def crash_during_capture(root, scope):
    """Terminate a separate process after one private page has committed."""
    import os
    from services.reference_graph import mutation_capture

    workspace = GraphWorkspace(GraphStore.open(root, scope))
    receipts = MutationReceipts(workspace)
    original = mutation_capture.write_page
    calls = 0

    def crash(db, member, backing, page):
        nonlocal calls
        calls += 1
        if calls == 2:
            os._exit(83)
        original(db, member, backing, page)

    mutation_capture.write_page = crash
    begin(receipts)


def test_cleanup_after_process_exit_does_not_require_another_mutation(graph, capfd, mutation_spawn):
    from services.reference_graph.operations import cleanup

    workspace, _ = graph
    store = workspace.store
    seed_incident(store, GUID, 512)
    child = mutation_spawn.Process(
        target=crash_during_capture, args=(store.path.parent, store.scope)
    )
    child.start()
    child.join(watchdog_timeout(30))
    try:
        assert child.exitcode == 83, capfd.readouterr().err
    finally:
        if child.is_alive():
            child.terminate()
            child.join(watchdog_timeout())
        child.close()
    reopened = GraphWorkspace(GraphStore.open(store.path.parent, store.scope))
    with reopened.store._connect() as db:
        assert db.execute("SELECT 1 FROM graph_mutation_stage").fetchone()
    removed = 0
    while True:
        result = cleanup(reopened, before=0, limit=7)
        assert result["abandoned_staging_removed"] <= 7
        removed += result["abandoned_staging_removed"]
        if not result["more"]:
            break
    assert removed == 128
    with reopened.store._connect() as db:
        for table in (
            "graph_mutation_stage",
            "graph_snapshot_edges",
            "graph_mutation_targets",
            "graph_mutation_owners",
            "graph_mutations",
        ):
            assert not db.execute(f"SELECT 1 FROM {table}").fetchone()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "change", ["set_policy", "ignore", "block", "invalidate", "block_then_restore"]
)
async def test_revoke_while_waiting_for_editor_prevents_native_probe(
    service_graph, monkeypatch, change
):
    from services.registry import operation_invocation as invocation
    from services.registry.operation_scheduler import OperationAdmission, OperationScope

    service, sender, ctx, entry = service_graph
    workspace = entry.workspace
    assert workspace.acquire(entry.engine.worker)
    received = []
    native = service.send

    async def observe(instance, params):
        if params["action"] == "probe":
            received.append(params["paths"])
        return await native(instance, params)

    monkeypatch.setattr(service, "send", observe)
    queued = asyncio.Event()
    target = invocation.capture_target

    async def queuing(*args, **kwargs):
        queued.set()
        return await target(*args, **kwargs)

    monkeypatch.setattr(invocation, "capture_target", queuing)
    scope = OperationScope("local", "receipt-editor", "generation")
    from contextvars import Context as FreshContext

    async with invocation.operation_session(OperationAdmission(scope, "exclusive", lambda: True)):
        pending = asyncio.create_task(
            call(service, ctx, "begin_mutation", paths=[PATH]), context=FreshContext()
        )
        await asyncio.wait_for(queued.wait(), watchdog_timeout())
        if change == "set_policy":
            workspace.set_policy({"exclude": [PATH]}, expected_version=0)
        elif change == "ignore":
            workspace.set_ignore_rules(entry.engine.worker, [(".gitignore", PATH)], {})
        elif change == "invalidate":
            workspace.invalidate_ignore()
        else:
            workspace.block_admission()
            if change == "block_then_restore":
                workspace.finish_admission(entry.engine.worker)
    with pytest.raises(RevisionConflict):
        await asyncio.wait_for(pending, watchdog_timeout())
    assert received == []


def test_small_packet_cancellation_at_publication_rolls_back(graph, monkeypatch):
    from services.reference_graph.store import guard_graph_work

    workspace, receipts = graph
    latch = False
    read = receipts._read

    def cancel(*args):
        nonlocal latch
        result = read(*args)
        latch = True
        return result

    def check():
        if latch:
            raise InterruptedError("publication cancelled")

    monkeypatch.setattr(receipts, "_read", cancel)
    with guard_graph_work(check), pytest.raises(InterruptedError):
        begin(receipts)
    with workspace.store._connect() as db:
        assert db.execute("SELECT count(*) FROM graph_mutations").fetchone()[0] == 0
        assert db.execute("SELECT count(*) FROM graph_snapshots").fetchone()[0] == 0


@pytest.mark.parametrize("batch_size", [128, 129])
def test_validation_work_scales_with_requested_paths(tmp_path, monkeypatch, batch_size):
    from contextlib import contextmanager

    def cost(groups):
        w, r = graph.__wrapped__(tmp_path / str(groups))
        baseline = {"epoch": "epoch", "revision": 3}
        size = groups * batch_size
        probes = [{**probe(present=False), "path": f"Assets/{i}.asset"} for i in range(size)]
        receipt = r.begin(probes[:batch_size], baseline)["id"]
        for start in range(batch_size, size, batch_size):
            r.add(receipt, probes[start : start + batch_size], baseline)
        r.finish(receipt, "accepted")
        r.events(receipt, [{"path": f"Assets/other/{i}"} for i in range(size)], "epoch", size + 3)
        connect = w.store._connect
        steps = 0

        def progress():
            nonlocal steps
            steps += 100
            return 0

        @contextmanager
        def counted(*args, **kwargs):
            with connect(*args, **kwargs) as db:
                db.set_progress_handler(progress, 100)
                yield db

        with monkeypatch.context() as mp:
            mp.setattr(w.store, "_connect", counted)
            for start in range(0, size, 128):
                assert (
                    r.check_targets(receipt, probes[start : start + 128], replacement_epoch=False)
                    is None
                )
        return steps

    assert cost(16) < 3 * cost(8)


@pytest.mark.parametrize("mode", ["folder", "delete", "file"])
def test_descendant_event_eligibility_and_status_precedence(graph, mode):
    w, r = graph
    base = {"epoch": "epoch", "revision": 3}
    path = "Assets/Candidate"
    old = {**probe(), "path": path, "folder": mode == "folder"}
    current = {
        **probe("changed", present=mode != "delete"),
        "path": path,
        "folder": mode == "folder",
    }
    identity = r.begin([old], base)["id"]
    r.finish(identity, "accepted")
    r.events(identity, [{"path": path + "Other/child"}], "epoch", 4)
    unknown = {**current, "path": "Assets/Unknown"}
    assert (
        r.check_targets(identity, [current, unknown], replacement_epoch=False) == "awaiting_import"
    )
    r.events(identity, [{"path": path + "/child"}], "epoch", 5)
    if mode == "file":
        assert r.check_targets(identity, [current], replacement_epoch=False) == "awaiting_import"
        assert r.check_targets(identity, [current], replacement_epoch=True) == "awaiting_collection"
    else:
        assert r.check_targets(identity, [current], replacement_epoch=False) is None
        with pytest.raises(RevisionConflict):
            r.check_targets(identity, [current, unknown], replacement_epoch=False)


def test_target_validation_ignores_unrelated_receipts_at_same_path(graph):
    w, r = graph
    receipt = begin(r)
    with w.store._connect(write=True) as db:
        db.executemany(
            "INSERT INTO graph_mutation_targets VALUES (?,?,?)",
            ((f"older{i}", PATH, "{}") for i in range(1024)),
        )
    from contextlib import contextmanager

    connect = w.store._connect

    @contextmanager
    def bounded(*args, **kw):
        with connect(*args, **kw) as db:
            db.set_progress_handler(lambda: 1, 3000)
            yield db

    with pytest.MonkeyPatch.context() as mp:
        mp.setattr(w.store, "_connect", bounded)
        assert r.check_targets(receipt, [probe()], replacement_epoch=True) == "awaiting_collection"


def test_delayed_import_page_cannot_change_newer_checkpoint_or_finished_receipt(graph):
    workspace, receipts = graph
    identity = begin(receipts)
    receipts.finish(identity, "accepted", "tool_response")
    old = receipts.read(identity)["checkpoint"]
    receipts.events(identity, [{"path": PATH, "revision": 4}], "epoch", 4, expected=old)
    with pytest.raises(RevisionConflict):
        receipts.events(identity, [{"path": PATH, "revision": 3}], "epoch", 5, expected=old)
    latest = receipts.read(identity)["checkpoint"]
    receipts.complete(
        identity, {"epoch": "epoch", "revision": 4}, workspace.store.status()["revision"]
    )
    with pytest.raises(RevisionConflict):
        receipts.events(identity, [], "epoch", 6, expected=latest)
    assert receipts.read(identity)["checkpoint"] == latest


@pytest.mark.asyncio
@pytest.mark.parametrize("wait", [None, 5])
async def test_warm_reload_renews_admission_before_the_first_write(
    service_graph, monkeypatch, wait
):
    service, native, ctx, entry = service_graph
    if wait:
        from tests.test_reference_graph_runtime import RuntimeObservations, event, page

        runtime = RuntimeObservations(entry.workspace)
        identity = runtime.begin()["id"]
        runtime.ingest(identity, 0, page([event()]))
    native.ignore_revision = 2
    calls = []
    if wait:
        await entry.engine._gate.acquire()
        asyncio.get_running_loop().call_later(0.1, entry.engine._gate.release)

    async def record(instance, params):
        calls.append(params["action"])
        if wait and params["action"] == "ignore_rules" and "snapshot" not in params:
            calls.append("delayed_rules")
            await asyncio.sleep(2.1)
        return await native(instance, params)

    monkeypatch.setattr(service, "send", record)

    async def write():
        calls.append("write")
        assert "probe" in calls and "inventory" not in calls
        return {"success": True}

    from services.registry import operation_invocation as invocation
    from services.registry.operation_scheduler import OperationScope, OperationAdmission

    scope = OperationScope("local", "receipt-editor", "generation")
    async with invocation.operation_session(OperationAdmission(scope, "exclusive", lambda: True)):
        response = await tracked_mutation(
            ctx,
            ctx.instance,
            "manage_asset",
            {"action": "modify", "path": PATH},
            write,
            await_graph_seconds=wait,
        )
    if wait:
        assert "delayed_rules" in calls
    assert response["data"]["reference_graph"]["id"]
    assert calls.count("write") == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("phase", ["first_collection", "admission_pending"])
async def test_automatic_receipt_wakes_worker_without_collecting_inline(
    service_graph, monkeypatch, phase
):
    service, _, ctx, entry = service_graph
    calls = []
    if phase == "first_collection":
        monkeypatch.setattr(entry.workspace, "progress", lambda **_: {})
    else:
        monkeypatch.setattr(entry.workspace, "ignore_current", lambda *_, **__: False)
    monkeypatch.setattr(service, "start", lambda *_, **__: calls.append("wake"))

    async def unexpected(**_):
        pytest.fail("tracked write attempted inline reconciliation")

    monkeypatch.setattr(entry.engine, "reconcile", unexpected)

    async def invoke():
        calls.append("write")
        return {"success": True}

    response = await tracked_mutation(
        ctx, ctx.instance, "manage_asset", {"action": "modify", "path": PATH}, invoke
    )
    assert calls == ["wake", "write"]
    assert response["data"]["reference_graph"]["state"] == "unavailable"


@pytest.mark.asyncio
@pytest.mark.parametrize("failure", [RevisionConflict, asyncio.CancelledError])
async def test_undelivered_receipt_released_after_commit_and_retry(
    service_graph, monkeypatch, failure
):
    import services.reference_graph.service as api

    service, _, ctx, entry = service_graph

    def lost(_):
        raise failure()

    with monkeypatch.context() as m:
        m.setattr(api, "require_response", lost)
        with pytest.raises(failure):
            await call(service, ctx, "begin_mutation", paths=[PATH])
    with entry.workspace.store._connect() as db:
        assert db.execute("SELECT count(*) FROM graph_mutations").fetchone()[0] == 0
    assert (await call(service, ctx, "begin_mutation", paths=[PATH]))["receipt"]["state"] == "open"


@pytest.mark.asyncio
async def test_receipt_delivery_ignores_only_watcher_revision(service_graph, monkeypatch):
    service, _, ctx, entry = service_graph
    workspace = entry.workspace
    fence = workspace.delivery_fence

    def progressing():
        if getattr(workspace.store._read_local, "snapshot", None) is None:
            with workspace.store._connect(write=True) as db:
                workspace.store._bump(db)
        return fence()

    monkeypatch.setattr(workspace, "delivery_fence", progressing)
    assert (await call(service, ctx, "begin_mutation", paths=[PATH]))["receipt"]["state"] == "open"


@pytest.mark.asyncio
async def test_cleanup_only_unclaimed_automatic_receipts_and_page_ids(service_graph):
    import time

    service, _, ctx, entry = service_graph

    async def write(success):
        return {"success": success, "error": "" if success else "connection closed"}

    async def track(success=True):
        result = await tracked_mutation(
            ctx,
            ctx.instance,
            "manage_asset",
            {"action": "modify", "path": PATH},
            lambda: write(success),
        )
        return result["data"]["reference_graph"]["id"]

    explicit = (await call(service, ctx, "begin_mutation", paths=[PATH]))["receipt"]["id"]
    await call(service, ctx, "finish_mutation", id=explicit, outcome="accepted")
    first, second, waiting, unknown = (
        await track(),
        await track(),
        await track(),
        await track(False),
    )
    await call(service, ctx, "await_mutation", id=waiting, wait_seconds=0)
    listed = {}
    after = ""
    while True:
        page = await call(service, ctx, "list_mutations", limit=2, after=after)
        listed.update((item["id"], item) for item in page["receipts"])
        after = page["next_after"]
        if after is None:
            break
    assert listed[waiting]["claimed"] and listed[unknown]["automatic"]
    assert not listed[explicit]["automatic"]
    assert {k for k, v in listed.items() if v["cleanup_after"]} == {first, second}
    assert (await call(service, ctx, "cleanup", before=0))["automatic_receipts_removed"] == 0
    orphan = "0" * 32
    with entry.workspace.store._connect(write=True) as db:
        db.execute("INSERT INTO graph_automatic_receipts(id,settled) VALUES (?,1)", (orphan,))
    cutoff = time.time() + 1
    for _ in range(100):
        result = await call(service, ctx, "cleanup", before=cutoff, limit=1)
        assert result["automatic_receipts_removed"] <= 1
        if not result["more"]:
            break
    else:
        pytest.fail("cleanup did not converge")
    with entry.workspace.store._connect() as db:
        assert not db.execute(
            "SELECT id FROM graph_automatic_receipts WHERE id=?", (orphan,)
        ).fetchone()
    reopened = MutationReceipts(entry.workspace)
    assert {r["id"] for r in reopened.page()["receipts"]} == {waiting, unknown, explicit}


@pytest.mark.asyncio
@pytest.mark.parametrize("cancelled", [False, True])
async def test_secondary_cleanup_failure_preserves_native_dispatch_decision(
    service_graph, monkeypatch, cancelled
):
    import services.reference_graph.service as api

    service, _, ctx, _ = service_graph

    def broken(*args):
        raise sqlite3.OperationalError("cleanup failed")

    monkeypatch.setattr(MutationReceipts, "release", broken)
    service_graph[1].present = False
    original = service.execute

    async def dispatch(ctx, action, options):
        if action == "add_mutation_targets":
            raise RevisionConflict("second page failed")
        return await original(ctx, action, options)

    monkeypatch.setattr(service, "execute", dispatch)
    calls = []

    async def invoke():
        calls.append(1)
        return {"success": True}

    async def track():
        return await tracked_mutation(
            ctx,
            ctx.instance,
            "manage_asset",
            {},
            invoke,
            paths=[f"Assets/Target-{index}.asset" for index in range(1001)],
        )

    if cancelled:

        def cancel(*args):
            raise asyncio.CancelledError()

        monkeypatch.setattr(api, "require_response", cancel)
        with pytest.raises(asyncio.CancelledError):
            await track()
        assert not calls
    else:
        reply = await track()
        assert calls == [1]
        assert reply["data"]["reference_graph"]["cleanup_error"] == "OperationalError"


@pytest.mark.asyncio
async def test_wait_claims_automatic_receipt_before_reconciliation(service_graph, monkeypatch):
    from services.reference_graph.operations import cleanup

    service, _, ctx, entry = service_graph

    async def invoke():
        return {"success": True}

    result = await tracked_mutation(ctx, ctx.instance, "manage_asset", {}, invoke, paths=[PATH])
    receipt = result["data"]["reference_graph"]["id"]
    monkeypatch.setattr(entry.workspace, "ignore_current", lambda *args, **kwargs: False)

    async def collect(**kwargs):
        assert cleanup(entry.workspace, before=1e12)["automatic_receipts_removed"] == 0
        raise RevisionConflict("collection interrupted")

    monkeypatch.setattr(entry.engine, "reconcile", collect)
    with pytest.raises(RevisionConflict, match="collection interrupted"):
        await call(service, ctx, "await_mutation", id=receipt)
    assert entry.workspace.mutations().read(receipt)["id"] == receipt
